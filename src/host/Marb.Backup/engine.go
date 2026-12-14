package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"
)

const resticVersion = "0.18.1"
const backupTag = "marb-v1"

type Config struct {
	ServerID        string   `json:"serverId"`
	Restic          string   `json:"restic"`
	Repository      string   `json:"repository"`
	RepositoryID    string   `json:"repositoryId"`
	PasswordFile    string   `json:"passwordFile"`
	Workspace       string   `json:"workspace"`
	Bundle          string   `json:"bundle"`
	SourceRoots     []string `json:"sourceRoots"`
	MinFreeBytes    uint64   `json:"minFreeBytes"`
	IntervalMinutes int      `json:"intervalMinutes"`
	TimeoutMinutes  int      `json:"timeoutMinutes"`
	StatusDirectory string   `json:"statusDirectory,omitempty"`
}
type Runner interface {
	Run(context.Context, string, ...string) ([]byte, error)
}
type Process struct {
	Executable                 string
	RestUsername, RestPassword string
}
type cappedOutput struct {
	buf      bytes.Buffer
	overflow bool
}

func (w *cappedOutput) Write(p []byte) (int, error) {
	if w.buf.Len()+len(p) > 16<<20 {
		w.overflow = true
		return len(p), nil
	}
	if !w.overflow {
		w.buf.Write(p)
	}
	return len(p), nil
}
func (p Process) Run(ctx context.Context, dir string, args ...string) ([]byte, error) {
	cmd := exec.CommandContext(ctx, p.Executable, args...)
	cmd.Dir = dir
	cmd.WaitDelay = 5 * time.Second
	// No ambient RESTIC_* overrides, cloud credentials, shell, or secret-bearing diagnostic output.
	for _, s := range os.Environ() {
		k, _, _ := strings.Cut(s, "=")
		switch strings.ToUpper(k) {
		case "PATH", "SYSTEMROOT", "WINDIR", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "LANG", "LC_ALL":
			cmd.Env = append(cmd.Env, s)
		}
	}
	if cmd.Env == nil {
		cmd.Env = []string{}
	}
	if p.RestUsername != "" {
		cmd.Env = append(cmd.Env, "RESTIC_REST_USERNAME="+p.RestUsername, "RESTIC_REST_PASSWORD="+p.RestPassword)
	}
	out := new(cappedOutput)
	cmd.Stdout = out
	cmd.Stderr = io.Discard
	e := cmd.Run()
	if ctx.Err() != nil {
		return nil, ctx.Err()
	}
	if e != nil {
		var exit *exec.ExitError
		if errors.As(e, &exit) {
			return nil, fmt.Errorf("restic_exit_%d", exit.ExitCode())
		}
		return nil, errors.New("restic_launch_failed")
	}
	if out.overflow {
		return nil, errors.New("restic_output_limit")
	}
	return out.buf.Bytes(), nil
}

type Engine struct {
	C    Config
	R    Runner
	Disk func(string) (string, error)
	Free func(string) (uint64, error)
	Lock func(string) (func(), error)
}

func within(base, p string) bool {
	r, e := filepath.Rel(base, p)
	return e == nil && (r == "." || (!filepath.IsAbs(r) && r != ".." && !strings.HasPrefix(r, ".."+string(filepath.Separator))))
}
func overlap(a, b string) bool { return within(a, b) || within(b, a) }
func canonical(p string, dir bool) error {
	if !filepath.IsAbs(p) || filepath.Clean(p) != p {
		return errors.New("absolute_clean_path_required")
	}
	real, e := filepath.EvalSymlinks(p)
	if e != nil {
		return e
	}
	if real != p {
		return errors.New("symlink_path_rejected")
	}
	s, e := os.Stat(p)
	if e != nil {
		return e
	}
	if dir && !s.IsDir() || !dir && !s.Mode().IsRegular() {
		return errors.New("invalid_path_type")
	}
	return nil
}
func private(p string) error {
	s, x := os.Stat(p)
	if x != nil {
		return x
	}
	if s.Mode().Perm()&0077 != 0 {
		return errors.New("private_permissions_required")
	}
	return nil
}
func (e Engine) validateWorkspace() error {
	c := e.C
	if !idPattern.MatchString(c.ServerID) || c.TimeoutMinutes < 1 || c.TimeoutMinutes > 1440 || c.IntervalMinutes < 15 || c.IntervalMinutes > 10080 || c.MinFreeBytes == 0 {
		return errors.New("invalid_config")
	}
	for _, p := range []string{c.Workspace} {
		if x := canonical(p, true); x != nil {
			return x
		}
	}
	for _, p := range []string{c.Restic} {
		if x := canonical(p, false); x != nil {
			return x
		}
	}
	for _, p := range []string{c.Workspace} {
		if x := private(p); x != nil {
			return x
		}
	}
	if c.StatusDirectory != "" {
		if x := validateProjection(c); x != nil {
			return x
		}
	}
	return nil
}
func (e Engine) validate() error {
	if x := e.validateWorkspace(); x != nil {
		return x
	}
	c := e.C
	if x := canonical(c.Repository, true); x != nil {
		return x
	}
	if x := private(c.Repository); x != nil {
		return x
	}
	if _, x := secretFile(c.PasswordFile); x != nil {
		return x
	}
	if overlap(c.Repository, c.Workspace) || within(c.Repository, c.PasswordFile) || within(c.Workspace, c.PasswordFile) || (c.StatusDirectory != "" && within(c.StatusDirectory, c.PasswordFile)) {
		return errors.New("unsafe_repository_layout")
	}
	return nil
}
func (e Engine) version(ctx context.Context) error {
	b, x := e.R.Run(ctx, e.C.Workspace, "version")
	if x != nil {
		return x
	}
	v := strings.Fields(string(b))
	if len(v) < 2 || v[0] != "restic" || v[1] != resticVersion {
		return errors.New("unsupported_restic_version")
	}
	return nil
}
func (e Engine) restic(ctx context.Context, dir string, args ...string) ([]byte, error) {
	c := e.C
	return e.R.Run(ctx, dir, append([]string{"--repo", c.Repository, "--password-file", c.PasswordFile, "--no-cache"}, args...)...)
}
func (e Engine) repoID(ctx context.Context) (string, error) {
	b, x := e.restic(ctx, e.C.Workspace, "cat", "config")
	if x != nil {
		return "", x
	}
	var r struct {
		ID      string `json:"id"`
		Version int    `json:"version"`
	}
	if json.Unmarshal(b, &r) != nil || !hashPattern.MatchString(r.ID) || r.Version != 2 {
		return "", errors.New("invalid_repository_config")
	}
	return r.ID, nil
}
func (e Engine) open(ctx context.Context) error {
	if x := e.version(ctx); x != nil {
		return x
	}
	if !hashPattern.MatchString(e.C.RepositoryID) {
		return errors.New("repository_id_required")
	}
	id, x := e.repoID(ctx)
	if x != nil {
		return x
	}
	if id != e.C.RepositoryID {
		return errors.New("repository_identity_mismatch")
	}
	return nil
}
func (e Engine) independent() error {
	c := e.C
	if len(c.SourceRoots) == 0 || len(c.SourceRoots) > 128 || filepath.Base(c.Bundle) != "bundle" {
		return errors.New("source_inventory_required")
	}
	if x := canonical(c.Bundle, true); x != nil {
		return x
	}
	if x := private(c.Bundle); x != nil {
		return x
	}
	if overlap(c.Bundle, c.Repository) || overlap(c.Bundle, c.Workspace) || within(c.Bundle, c.PasswordFile) || within(c.Bundle, c.Restic) {
		return errors.New("unsafe_capture_layout")
	}
	dest, x := e.Disk(c.Repository)
	if x != nil || dest == "" {
		return errors.New("repository_disk_unproven")
	}
	for _, p := range append(append([]string{}, c.SourceRoots...), c.Bundle) {
		if x := canonical(p, true); x != nil {
			return x
		}
		if overlap(p, c.Repository) {
			return errors.New("repository_overlaps_source")
		}
		id, x := e.Disk(p)
		if x != nil || id == "" {
			return errors.New("source_disk_unproven")
		}
		if id == dest {
			return errors.New("same_physical_disk")
		}
	}
	return nil
}
func (e Engine) capacity(m Manifest) error {
	var total uint64
	for _, x := range m.Entries {
		if x.Bytes < 0 || uint64(x.Bytes) > ^uint64(0)-total {
			return errors.New("invalid_size")
		}
		total += uint64(x.Bytes)
	}
	for _, p := range []string{e.C.Repository, e.C.Workspace} {
		f, x := e.Free(p)
		if x != nil {
			return errors.New("capacity_unavailable")
		}
		if f < e.C.MinFreeBytes || f-e.C.MinFreeBytes < total {
			return errors.New("insufficient_capacity")
		}
	}
	return nil
}
func (e Engine) init(ctx context.Context) (string, error) {
	if e.C.RepositoryID != "" {
		return "", errors.New("repository_already_pinned")
	}
	if x := e.independent(); x != nil {
		return "", x
	}
	if x := e.version(ctx); x != nil {
		return "", x
	}
	ds, x := os.ReadDir(e.C.Repository)
	if x != nil {
		return "", x
	}
	if len(ds) != 0 {
		return "", errors.New("repository_not_empty")
	}
	if _, x = e.restic(ctx, e.C.Workspace, "init", "--repository-version", "2"); x != nil {
		return "", x
	}
	return e.repoID(ctx)
}
func (e Engine) snapshots(ctx context.Context, capture string) ([]string, error) {
	b, x := e.restic(ctx, e.C.Workspace, "snapshots", "--json", "--host", e.C.ServerID, "--tag", backupTag+",capture-"+capture)
	if x != nil {
		return nil, x
	}
	var s []struct {
		ID   string   `json:"id"`
		Host string   `json:"hostname"`
		Tags []string `json:"tags"`
	}
	if json.Unmarshal(b, &s) != nil {
		return nil, errors.New("invalid_snapshot_list")
	}
	ids := []string{}
	for _, v := range s {
		if !hashPattern.MatchString(v.ID) || v.Host != e.C.ServerID || !contains(v.Tags, backupTag) || !contains(v.Tags, "capture-"+capture) {
			return nil, errors.New("unexpected_snapshot")
		}
		ids = append(ids, v.ID)
	}
	return ids, nil
}
func contains(v []string, s string) bool {
	for _, x := range v {
		if x == s {
			return true
		}
	}
	return false
}
func summaryID(b []byte) (string, error) {
	id := ""
	for _, line := range bytes.Split(b, []byte("\n")) {
		if len(bytes.TrimSpace(line)) == 0 {
			continue
		}
		var x struct {
			Type string `json:"message_type"`
			ID   string `json:"snapshot_id"`
		}
		if json.Unmarshal(line, &x) != nil {
			return "", errors.New("invalid_backup_output")
		}
		if x.Type == "summary" {
			if id != "" || !hashPattern.MatchString(x.ID) {
				return "", errors.New("invalid_snapshot_id")
			}
			id = x.ID
		}
	}
	if id == "" {
		return "", errors.New("missing_snapshot_id")
	}
	return id, nil
}
func (e Engine) restore(ctx context.Context, id string, dry bool) (Manifest, string, string, error) {
	var m Manifest
	if !hashPattern.MatchString(id) {
		return m, "", "", errors.New("full_snapshot_id_required")
	}
	target, x := os.MkdirTemp(e.C.Workspace, "restore-")
	if x != nil {
		return m, "", "", x
	}
	keep := false
	defer func() {
		if !keep {
			os.RemoveAll(target)
		}
	}()
	args := []string{"restore", id, "--target", target, "--overwrite", "never"}
	if dry {
		args = append(args, "--dry-run")
	} else {
		args = append(args, "--verify")
	}
	if _, x = e.restic(ctx, e.C.Workspace, args...); x != nil {
		return m, "", "", x
	}
	if dry {
		return m, "", "", nil
	}
	children, x := os.ReadDir(target)
	if x != nil || len(children) != 1 || children[0].Name() != "bundle" || !children[0].IsDir() {
		return m, "", "", errors.New("unexpected_restore_layout")
	}
	m, h, x := verify(ctx, filepath.Join(target, "bundle"))
	if x != nil {
		return m, "", "", x
	}
	if m.Capture.ServerID != e.C.ServerID {
		return m, "", "", errors.New("restore_server_mismatch")
	}
	keep = true
	return m, h, target, nil
}
func (e Engine) checkSnapshot(ctx context.Context, id, want string) error {
	_, h, target, x := e.restore(ctx, id, false)
	if x != nil {
		return x
	}
	defer os.RemoveAll(target)
	if h != want {
		return errors.New("restored_manifest_mismatch")
	}
	return nil
}
func (e Engine) backup(ctx context.Context) (string, Capture, error) {
	if x := e.independent(); x != nil {
		return "", Capture{}, x
	}
	if x := e.open(ctx); x != nil {
		return "", Capture{}, x
	}
	m, h, x := verify(ctx, e.C.Bundle)
	if x != nil {
		return "", Capture{}, x
	}
	if m.Capture.ServerID != e.C.ServerID {
		return "", Capture{}, errors.New("capture_server_mismatch")
	}
	if x = e.capacity(m); x != nil {
		return "", Capture{}, x
	}
	ids, x := e.snapshots(ctx, m.Capture.CaptureID)
	if x != nil {
		return "", Capture{}, x
	}
	if len(ids) > 1 {
		return "", Capture{}, errors.New("ambiguous_capture_snapshots")
	}
	var id string
	if len(ids) == 1 {
		id = ids[0]
	} else {
		b, x := e.restic(ctx, filepath.Dir(e.C.Bundle), "backup", "--json", "--quiet", "--force", "--host", e.C.ServerID, "--tag", backupTag, "--tag", "capture-"+m.Capture.CaptureID, "bundle")
		if x != nil {
			return "", Capture{}, x
		}
		id, x = summaryID(b)
		if x != nil {
			return "", Capture{}, x
		}
	}
	if x = e.checkSnapshot(ctx, id, h); x != nil {
		return "", Capture{}, x
	}
	_, after, x := verify(ctx, e.C.Bundle)
	if x != nil || after != h {
		return "", Capture{}, errors.New("capture_changed_during_backup")
	}
	if x = e.independent(); x != nil {
		return "", Capture{}, x
	}
	if x = e.open(ctx); x != nil {
		return "", Capture{}, x
	}
	return id, m.Capture, nil
}
func (e Engine) retention(ctx context.Context) (json.RawMessage, error) {
	b, x := e.restic(ctx, e.C.Workspace, "forget", "--json", "--dry-run", "--keep-within", "30d", "--keep-last", "3", "--host", e.C.ServerID, "--tag", backupTag, "--group-by", "host,paths")
	if x != nil {
		return nil, x
	}
	if !json.Valid(b) {
		return nil, errors.New("invalid_retention_plan")
	}
	return json.RawMessage(b), nil
}
