package main

import (
	"context"
	"encoding/json"
	"errors"
	"io/fs"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func must(t *testing.T, e error) {
	t.Helper()
	if e != nil {
		t.Fatal(e)
	}
}
func write(t *testing.T, p string, b []byte) {
	t.Helper()
	must(t, os.MkdirAll(filepath.Dir(p), 0700))
	must(t, os.WriteFile(p, b, 0600))
}
func fixture(t *testing.T) string {
	t.Helper()
	root := filepath.Join(t.TempDir(), "bundle")
	must(t, os.Mkdir(root, 0700))
	c := Capture{Format: 1, CaptureID: "capture-1", ServerID: "server-1", CapturedAt: time.Now().UTC(), Consistency: "quiesced-export"}
	for _, name := range []string{"core", "photos", "files", "media"} {
		p := "providers/" + name + "/"
		c.Providers = append(c.Providers, Provider{name, "1.0", "1", p + "payload", p + "db.dump", p + "config.json", p + "owners.json"})
		for _, file := range []string{"payload/sample.bin", "db.dump", "config.json", "owners.json"} {
			write(t, filepath.Join(root, p, file), []byte(name+":"+file))
		}
	}
	b, e := json.Marshal(c)
	must(t, e)
	write(t, filepath.Join(root, "capture.json"), b)
	must(t, seal(context.Background(), root))
	return root
}
func TestManifestTampering(t *testing.T) {
	for _, mode := range []string{"change", "missing", "extra", "symlink", "collision", "descriptor"} {
		t.Run(mode, func(t *testing.T) {
			r := fixture(t)
			_, _, e := verify(context.Background(), r)
			must(t, e)
			p := filepath.Join(r, "providers/photos/payload/sample.bin")
			switch mode {
			case "change":
				write(t, p, []byte("tampered"))
			case "missing":
				must(t, os.Remove(p))
			case "extra":
				write(t, filepath.Join(r, "extra"), []byte("x"))
			case "symlink":
				must(t, os.Symlink(p, filepath.Join(r, "link")))
			case "collision":
				write(t, filepath.Join(r, "Providers"), []byte("x"))
			case "descriptor":
				write(t, filepath.Join(r, "capture.json"), []byte("{}"))
			}
			if _, _, e = verify(context.Background(), r); e == nil {
				t.Fatal("accepted corrupt bundle")
			}
		})
	}
}
func TestPortablePath(t *testing.T) {
	for _, p := range []string{"../x", "/root", "a\\b", "a:stream", "CON.txt", "aux", "x/..", "x. ", "."} {
		if portable(p) {
			t.Fatalf("accepted %q", p)
		}
	}
	if !portable("providers/photos/你好.jpg") {
		t.Fatal("valid name rejected")
	}
}
func TestCancelAndNoOverwrite(t *testing.T) {
	r := fixture(t)
	if seal(context.Background(), r) == nil {
		t.Fatal("overwrote manifest")
	}
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if _, _, e := verify(ctx, r); !errors.Is(e, context.Canceled) {
		t.Fatal(e)
	}
}

type fakeRestic struct {
	t           *testing.T
	root        string
	id          string
	snapshot    bool
	backupCalls int
	fail        string
	corrupt     bool
	calls       [][]string
	listOutput  []byte
}

func (f *fakeRestic) Run(_ context.Context, _ string, a ...string) ([]byte, error) {
	f.calls = append(f.calls, append([]string{}, a...))
	if len(a) == 1 {
		return []byte("restic 0.18.1 compiled"), nil
	}
	cmd := a[5]
	if cmd == f.fail {
		return nil, errors.New("restic_exit_1")
	}
	switch cmd {
	case "cat":
		return []byte(`{"id":"` + f.id + `","version":2}`), nil
	case "snapshots":
		if f.listOutput != nil {
			return f.listOutput, nil
		}
		if !f.snapshot {
			return []byte("[]"), nil
		}
		return []byte(`[{"id":"` + strings.Repeat("a", 64) + `","hostname":"server-1","time":"2026-01-01T00:00:00Z","tags":["marb-v1","capture-capture-1"]}]`), nil
	case "backup":
		f.backupCalls++
		f.snapshot = true
		return []byte(`{"message_type":"summary","snapshot_id":"` + strings.Repeat("a", 64) + `"}`), nil
	case "restore":
		if contains(a, "--dry-run") {
			return nil, nil
		}
		target := a[8]
		e := filepath.WalkDir(f.root, func(p string, d fs.DirEntry, e error) error {
			if e != nil {
				return e
			}
			rel, e := filepath.Rel(f.root, p)
			if e != nil {
				return e
			}
			dest := filepath.Join(target, "bundle", rel)
			if d.IsDir() {
				return os.MkdirAll(dest, 0700)
			}
			b, e := os.ReadFile(p)
			if e != nil {
				return e
			}
			return os.WriteFile(dest, b, 0600)
		})
		if e != nil {
			return nil, e
		}
		if f.corrupt {
			write(f.t, filepath.Join(target, "bundle", "extra"), []byte("bad"))
		}
		return nil, nil
	case "forget":
		if !contains(a, "--dry-run") || contains(a, "--prune") {
			f.t.Fatal("destructive retention")
		}
		return []byte("[]"), nil
	default:
		f.t.Fatalf("unexpected command %v", a)
	}
	return nil, nil
}
func setup(t *testing.T) (Engine, *fakeRestic) {
	t.Helper()
	r := fixture(t)
	tmp := t.TempDir()
	repo := filepath.Join(tmp, "repo")
	work := filepath.Join(tmp, "work")
	must(t, os.Mkdir(repo, 0700))
	must(t, os.Mkdir(work, 0700))
	secret := filepath.Join(tmp, "secret")
	exe := filepath.Join(tmp, "restic")
	write(t, secret, []byte("test-password-not-for-production"))
	write(t, exe, []byte("test only"))
	id := strings.Repeat("b", 64)
	c := Config{ServerID: "server-1", Restic: exe, Repository: repo, RepositoryID: id, PasswordFile: secret, Workspace: work, Bundle: r, SourceRoots: []string{filepath.Dir(r)}, MinFreeBytes: 1024, IntervalMinutes: 60, TimeoutMinutes: 60}
	f := &fakeRestic{t: t, root: r, id: id}
	e := Engine{c, f, func(p string) (string, error) {
		if p == repo {
			return "destination", nil
		}
		return "source", nil
	}, func(string) (uint64, error) { return 1 << 30, nil }, nil}
	must(t, e.validate())
	return e, f
}
func TestBackupRetryAndVerifiedRestore(t *testing.T) {
	e, f := setup(t)
	ctx := context.Background()
	f.fail = "restore"
	if _, x := e.runBackup(ctx, false); x == nil {
		t.Fatal("false success")
	}
	var s Status
	must(t, readJSON(filepath.Join(e.C.Workspace, "status.json"), 1<<20, &s))
	if s.State != "failed" || s.LastVerifiedAt != nil {
		t.Fatal(s)
	}
	f.fail = ""
	s, x := e.runBackup(ctx, false)
	must(t, x)
	if s.State != "verified-export" || s.CapturedAt == nil || f.backupCalls != 1 {
		t.Fatalf("bad retry %v %d", s, f.backupCalls)
	}
	f.corrupt = true
	s, x = e.runBackup(ctx, false)
	if x == nil || s.State != "failed" || s.LastVerifiedAt == nil {
		t.Fatal("lost verified history or accepted corruption")
	}
	f.corrupt = false
	_, _, target, x := e.restore(ctx, strings.Repeat("a", 64), false)
	must(t, x)
	if _, x = os.Stat(filepath.Join(target, "bundle", "capture.json")); x != nil {
		t.Fatal(x)
	}
	if _, x = e.retention(ctx); x != nil {
		t.Fatal(x)
	}
}
func TestRefusesSameDiskWrongKeyAndFullDisk(t *testing.T) {
	for _, name := range []string{"same_disk", "wrong_key", "full_disk", "wrong_repository"} {
		t.Run(name, func(t *testing.T) {
			e, f := setup(t)
			switch name {
			case "same_disk":
				e.Disk = func(string) (string, error) { return "same", nil }
			case "wrong_key":
				f.fail = "cat"
			case "full_disk":
				e.Free = func(string) (uint64, error) { return 0, nil }
			case "wrong_repository":
				e.C.RepositoryID = strings.Repeat("c", 64)
			}
			if _, _, x := e.backup(context.Background()); x == nil || f.backupCalls != 0 {
				t.Fatal("unsafe backup")
			}
		})
	}
}
func TestSnapshotSummary(t *testing.T) {
	for _, s := range []string{"", `{"message_type":"summary","snapshot_id":"latest"}`, `{"message_type":"status"}`, "garbage"} {
		if _, e := summaryID([]byte(s)); e == nil {
			t.Fatal("accepted invalid summary")
		}
	}
}

func TestPeerConfigAndDistinctSecrets(t *testing.T) {
	e, _ := setup(t)
	tmp := t.TempDir()
	p := Peer{ID: "family-1", Repository: "rest:https://backup.example.invalid/family-1/", RepositoryID: strings.Repeat("c", 64), PasswordFile: filepath.Join(tmp, "password"), CredentialsFile: filepath.Join(tmp, "credentials")}
	write(t, p.PasswordFile, []byte("different-test-password"))
	write(t, p.CredentialsFile, []byte(`{"username":"synthetic","password":"synthetic-password"}`))
	path := filepath.Join(tmp, "peer.json")
	save := func() { b, x := json.Marshal(p); must(t, x); write(t, path, b) }
	save()
	q, x := loadPeer(e.C, path)
	must(t, x)
	_, x = q.engine(e, false)
	must(t, x)
	write(t, p.PasswordFile, []byte("test-password-not-for-production"))
	if _, x = q.engine(e, false); x == nil {
		t.Fatal("accepted reused password")
	}
	if _, x = q.engine(e, true); x != nil {
		t.Fatal("recovery requires original password", x)
	}
	for _, u := range []string{"rest:http://backup.example.invalid/family/", "rest:https://u:p@backup.example.invalid/family/", "rest:https://backup.example.invalid/family/?token=secret", "rest:https://backup.example.invalid/", "rest:https://backup.example.invalid/family/../other/"} {
		p.Repository = u
		save()
		if _, x = loadPeer(e.C, path); x == nil {
			t.Fatal("accepted unsafe URL")
		}
	}
}
func TestStaleCaptureIsNotNewBackup(t *testing.T) {
	e, _ := setup(t)
	s, x := e.runBackup(context.Background(), false)
	must(t, x)
	s.UpdatedAt = time.Now().Add(-2 * time.Hour)
	must(t, saveJSON(filepath.Join(e.C.Workspace, "status.json"), s))
	next, x := e.runBackup(context.Background(), true)
	if x == nil || next.ErrorCode != "fresh_capture_required" || next.LastVerifiedAt == nil || !next.LastVerifiedAt.Equal(*s.LastVerifiedAt) {
		t.Fatal(next, x)
	}
}

func TestStatusProjectionExcludesInternalIDs(t *testing.T) {
	e, _ := setup(t)
	dir := filepath.Join(t.TempDir(), "projection")
	must(t, os.Mkdir(dir, 0750))
	e.C.StatusDirectory = dir
	must(t, e.validate())
	s, x := e.runBackup(context.Background(), false)
	must(t, x)
	raw, x := os.ReadFile(filepath.Join(dir, "status.json"))
	must(t, x)
	for _, secret := range []string{s.SnapshotID, s.CaptureID, e.C.Repository, e.C.PasswordFile, "snapshotId", "captureId"} {
		if strings.Contains(string(raw), secret) {
			t.Fatal("private value exposed")
		}
	}
	var p Projection
	must(t, json.Unmarshal(raw, &p))
	if p.State != "verified-export" || p.CapturedAt == nil || p.LastVerifiedAt == nil {
		t.Fatal(p)
	}
	must(t, e.publishStatus())
	must(t, os.Chmod(dir, 0777))
	if e.validate() == nil {
		t.Fatal("accepted writable status projection")
	}
}

func TestUnavailableRepositoryReportsFailure(t *testing.T) {
	e, _ := setup(t)
	first, err := e.runBackup(context.Background(), false)
	must(t, err)
	must(t, os.Remove(e.C.Repository))
	next, err := e.runBackup(context.Background(), false)
	if err == nil || next.State != "failed" || next.LastVerifiedAt == nil || !next.LastVerifiedAt.Equal(*first.LastVerifiedAt) {
		t.Fatalf("expected failed attempt retaining verified capture: %+v %v", next, err)
	}
	var saved Status
	must(t, readJSON(filepath.Join(e.C.Workspace, "status.json"), 1<<20, &saved))
	if saved.State != "failed" {
		t.Fatal("failed state not persisted")
	}
}
