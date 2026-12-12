package main

import (
	"context"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// Explicit synthetic qualification. The physical-disk probe is substituted in this test
// because CI typically has only one filesystem; no production attestation is bypassed.
func TestRealResticRecovery(t *testing.T) {
	p := os.Getenv("MARB_TEST_RESTIC")
	if p == "" {
		t.Skip("set MARB_TEST_RESTIC to verified Restic 0.18.1 executable")
	}
	p, e := filepath.Abs(p)
	must(t, e)
	p, e = filepath.EvalSymlinks(p)
	must(t, e)
	eng, _ := setup(t)
	eng.C.Restic = p
	eng.C.RepositoryID = ""
	eng.R = Process{Executable: p}
	ctx := context.Background()
	id, e := eng.init(ctx)
	must(t, e)
	eng.C.RepositoryID = id
	s, e := eng.runBackup(ctx, false)
	must(t, e)
	if s.State != "verified-export" || !hashPattern.MatchString(s.SnapshotID) {
		t.Fatal(s)
	}
	if _, e = eng.retention(ctx); e != nil {
		t.Fatal(e)
	}
	_, e = eng.restic(ctx, eng.C.Workspace, "check", "--read-data")
	must(t, e)
	// Recovery does not depend on original bundle or original source directories.
	must(t, os.RemoveAll(filepath.Dir(eng.C.Bundle)))
	eng.C.Bundle = ""
	eng.C.SourceRoots = nil
	_, _, target, e := eng.restore(ctx, s.SnapshotID, false)
	must(t, e)
	b, e := os.ReadFile(filepath.Join(target, "bundle/providers/photos/payload/sample.bin"))
	must(t, e)
	if string(b) != "photos:payload/sample.bin" {
		t.Fatal("restored wrong bytes")
	}
	if _, _, _, e = eng.restore(ctx, s.SnapshotID, true); e != nil {
		t.Fatal(e)
	}
	wrong := filepath.Join(t.TempDir(), "wrong")
	write(t, wrong, []byte(strings.Repeat("z", 32)))
	eng.C.PasswordFile = wrong
	if eng.open(ctx) == nil {
		t.Fatal("accepted wrong repository key")
	}
}
