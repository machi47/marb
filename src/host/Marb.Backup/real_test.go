package main

import (
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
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
	// A second immutable export after an accidental deletion must not overwrite the first.
	var capture Capture
	must(t, readJSON(filepath.Join(eng.C.Bundle, "capture.json"), 1<<20, &capture))
	capture.CaptureID = "capture-2"
	capture.CapturedAt = time.Now().UTC()
	must(t, os.Remove(filepath.Join(eng.C.Bundle, manifestName)))
	must(t, os.Remove(filepath.Join(eng.C.Bundle, "providers/photos/payload/sample.bin")))
	desc, e := json.Marshal(capture)
	must(t, e)
	write(t, filepath.Join(eng.C.Bundle, "capture.json"), desc)
	must(t, seal(ctx, eng.C.Bundle))
	second, e := eng.runBackup(ctx, false)
	must(t, e)
	if second.State != "verified-export" || second.SnapshotID == s.SnapshotID {
		t.Fatal("second capture did not produce an independent recovery point")
	}
	// Recovery uses a fresh workspace, no prior status and no original source roots.
	must(t, os.RemoveAll(filepath.Dir(eng.C.Bundle)))
	eng.C.Bundle = ""
	eng.C.SourceRoots = nil
	eng.C.Workspace = filepath.Join(t.TempDir(), "fresh-recovery-workspace")
	must(t, os.Mkdir(eng.C.Workspace, 0700))
	points, e := eng.recoveryPoints(ctx)
	must(t, e)
	if len(points) != 2 || points[0].SnapshotID != second.SnapshotID || points[1].SnapshotID != s.SnapshotID {
		t.Fatalf("unexpected recovery inventory: %+v", points)
	}
	_, _, target, e := eng.restoreRecoveryPoint(ctx, s.SnapshotID, false)
	must(t, e)
	b, e := os.ReadFile(filepath.Join(target, "bundle/providers/photos/payload/sample.bin"))
	must(t, e)
	if string(b) != "photos:payload/sample.bin" {
		t.Fatal("restored wrong bytes")
	}
	_, _, newer, e := eng.restoreRecoveryPoint(ctx, second.SnapshotID, false)
	must(t, e)
	if _, e = os.Stat(filepath.Join(newer, "bundle/providers/photos/payload/sample.bin")); !os.IsNotExist(e) {
		t.Fatal("deleted file incorrectly present in newer restore", e)
	}
	if _, _, _, e = eng.restoreRecoveryPoint(ctx, s.SnapshotID, true); e != nil {
		t.Fatal(e)
	}
	wrong := filepath.Join(t.TempDir(), "wrong")
	write(t, wrong, []byte(strings.Repeat("z", 32)))
	eng.C.PasswordFile = wrong
	if eng.open(ctx) == nil {
		t.Fatal("accepted wrong repository key")
	}
}
