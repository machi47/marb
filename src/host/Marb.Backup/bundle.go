package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"io/fs"
	"os"
	"path/filepath"
	"reflect"
	"regexp"
	"strings"
	"time"
)

const maxManifest = 64 << 20
const manifestName = "manifest.json"

var idPattern = regexp.MustCompile(`^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$`)
var hashPattern = regexp.MustCompile(`^[a-f0-9]{64}$`)
var safeComponent = regexp.MustCompile(`^[^\\/:*?"<>|\x00-\x1f]+$`)

type Provider struct {
	Name          string `json:"name"`
	Version       string `json:"version"`
	Schema        string `json:"schema"`
	Payload       string `json:"payload"`
	Metadata      string `json:"metadata"`
	Configuration string `json:"configuration"`
	Ownership     string `json:"ownership"`
}
type Capture struct {
	Format      int        `json:"format"`
	CaptureID   string     `json:"captureId"`
	ServerID    string     `json:"serverId"`
	CapturedAt  time.Time  `json:"capturedAt"`
	Consistency string     `json:"consistency"`
	Providers   []Provider `json:"providers"`
}
type Entry struct {
	Path      string `json:"path"`
	Directory bool   `json:"directory"`
	Bytes     int64  `json:"bytes"`
	SHA256    string `json:"sha256,omitempty"`
}
type Manifest struct {
	Capture Capture `json:"capture"`
	Entries []Entry `json:"entries"`
}

func readJSON(path string, max int64, v any) error {
	f, err := os.Open(path)
	if err != nil {
		return err
	}
	defer f.Close()
	b, err := io.ReadAll(io.LimitReader(f, max+1))
	if err != nil {
		return err
	}
	if int64(len(b)) > max {
		return errors.New("json_too_large")
	}
	d := json.NewDecoder(strings.NewReader(string(b)))
	d.DisallowUnknownFields()
	if err = d.Decode(v); err != nil {
		return err
	}
	if d.Decode(new(any)) != io.EOF {
		return errors.New("invalid_json_tail")
	}
	return nil
}
func portable(p string) bool {
	if p == "." || !fs.ValidPath(p) || strings.ContainsRune(p, '\\') {
		return false
	}
	for _, c := range strings.Split(p, "/") {
		if !safeComponent.MatchString(c) || strings.TrimRight(c, " .") != c {
			return false
		}
		n := strings.ToUpper(strings.SplitN(c, ".", 2)[0])
		if n == "CON" || n == "PRN" || n == "AUX" || n == "NUL" || (len(n) == 4 && (strings.HasPrefix(n, "COM") || strings.HasPrefix(n, "LPT")) && n[3] >= '1' && n[3] <= '9') {
			return false
		}
	}
	return true
}
func fileHash(ctx context.Context, p string) (string, int64, error) {
	f, e := os.Open(p)
	if e != nil {
		return "", 0, e
	}
	defer f.Close()
	h := sha256.New()
	buf := make([]byte, 128<<10)
	var n int64
	for {
		if e = ctx.Err(); e != nil {
			return "", 0, e
		}
		r, e := f.Read(buf)
		if r > 0 {
			n += int64(r)
			h.Write(buf[:r])
		}
		if e == io.EOF {
			break
		}
		if e != nil {
			return "", 0, e
		}
	}
	return hex.EncodeToString(h.Sum(nil)), n, nil
}
func inventory(ctx context.Context, root string) ([]Entry, error) {
	var entries []Entry
	seen := map[string]bool{}
	err := filepath.WalkDir(root, func(p string, d fs.DirEntry, e error) error {
		if e != nil {
			return e
		}
		if e = ctx.Err(); e != nil {
			return e
		}
		if p == root {
			if !d.IsDir() {
				return errors.New("invalid_bundle_root")
			}
			return nil
		}
		rel, e := filepath.Rel(root, p)
		if e != nil {
			return e
		}
		rel = filepath.ToSlash(rel)
		if !portable(rel) || seen[strings.ToLower(rel)] {
			return errors.New("nonportable_or_colliding_path")
		}
		seen[strings.ToLower(rel)] = true
		info, e := d.Info()
		if e != nil {
			return e
		}
		if !info.IsDir() && !info.Mode().IsRegular() {
			return errors.New("unsupported_file_type")
		}
		if rel == manifestName {
			if !info.Mode().IsRegular() {
				return errors.New("invalid_manifest")
			}
			return nil
		}
		if len(entries) >= 200000 {
			return errors.New("manifest_entry_limit")
		}
		x := Entry{Path: rel, Directory: info.IsDir()}
		if !x.Directory {
			x.SHA256, x.Bytes, e = fileHash(ctx, p)
			if e != nil {
				return e
			}
			if x.Bytes != info.Size() {
				return errors.New("capture_changed")
			}
		}
		entries = append(entries, x)
		return nil
	})
	return entries, err
}
func validateCapture(c Capture, entries []Entry) error {
	if c.Format != 1 || !idPattern.MatchString(c.CaptureID) || !idPattern.MatchString(c.ServerID) || c.CapturedAt.IsZero() || c.CapturedAt.After(time.Now().Add(5*time.Minute)) || c.Consistency != "quiesced-export" {
		return errors.New("invalid_capture_descriptor")
	}
	index := map[string]Entry{}
	for _, e := range entries {
		index[e.Path] = e
	}
	names := map[string]bool{}
	paths := map[string]bool{}
	if len(c.Providers) < 4 || len(c.Providers) > 32 {
		return errors.New("invalid_provider_count")
	}
	for _, p := range c.Providers {
		if !idPattern.MatchString(p.Name) || names[p.Name] || strings.TrimSpace(p.Version) == "" || strings.TrimSpace(p.Schema) == "" || len(p.Version) > 128 || len(p.Schema) > 128 {
			return errors.New("invalid_provider")
		}
		names[p.Name] = true
		for i, path := range []string{p.Payload, p.Metadata, p.Configuration, p.Ownership} {
			e, ok := index[path]
			if !ok || !portable(path) || !strings.HasPrefix(path, "providers/"+p.Name+"/") || paths[path] || e.Directory != (i == 0) || (!e.Directory && e.Bytes == 0) {
				return errors.New("missing_provider_artifact")
			}
			paths[path] = true
		}
		for _, p2 := range []string{p.Metadata, p.Configuration, p.Ownership} {
			if strings.HasPrefix(p2, p.Payload+"/") {
				return errors.New("overlapping_provider_artifact")
			}
		}
	}
	for _, required := range []string{"core", "photos", "files", "media"} {
		if !names[required] {
			return errors.New("missing_required_provider")
		}
	}
	return nil
}
func seal(ctx context.Context, root string) error {
	var c Capture
	if e := readJSON(filepath.Join(root, "capture.json"), 1<<20, &c); e != nil {
		return e
	}
	c.CapturedAt = c.CapturedAt.UTC()
	entries, e := inventory(ctx, root)
	if e != nil {
		return e
	}
	if e = validateCapture(c, entries); e != nil {
		return e
	}
	b, e := json.Marshal(Manifest{c, entries})
	if e != nil {
		return e
	}
	if len(b) > maxManifest {
		return errors.New("manifest_too_large")
	}
	f, e := os.OpenFile(filepath.Join(root, manifestName), os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if e != nil {
		return e
	}
	ok := false
	defer func() {
		f.Close()
		if !ok {
			os.Remove(filepath.Join(root, manifestName))
		}
	}()
	if _, e = f.Write(b); e != nil {
		return e
	}
	if e = f.Sync(); e != nil {
		return e
	}
	if e = f.Close(); e != nil {
		return e
	}
	ok = true
	return nil
}
func verify(ctx context.Context, root string) (Manifest, string, error) {
	var m Manifest
	var c Capture
	p := filepath.Join(root, manifestName)
	if e := readJSON(p, maxManifest, &m); e != nil {
		return m, "", e
	}
	if e := readJSON(filepath.Join(root, "capture.json"), 1<<20, &c); e != nil {
		return m, "", e
	}
	c.CapturedAt = c.CapturedAt.UTC()
	m.Capture.CapturedAt = m.Capture.CapturedAt.UTC()
	if !reflect.DeepEqual(c, m.Capture) {
		return m, "", errors.New("descriptor_mismatch")
	}
	es, e := inventory(ctx, root)
	if e != nil {
		return m, "", e
	}
	if !reflect.DeepEqual(es, m.Entries) {
		return m, "", errors.New("manifest_mismatch")
	}
	if e = validateCapture(c, es); e != nil {
		return m, "", e
	}
	h, _, e := fileHash(ctx, p)
	return m, h, e
}
