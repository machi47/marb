package main

import (
	"context"
	"os"
	"path/filepath"
	"testing"
	"time"
)

// Opt-in integration bridge. The lane12 fixture owns the private temporary root,
// creates a real PostgreSQL dump and verifies it in a fresh DB after this test.
// Only physical disk independence is substituted; all Restic and manifest I/O is real.
func TestRealResticAssemblyProjection(t *testing.T) {
	root := os.Getenv("MARB_TEST_ASSEMBLY_ROOT")
	if root == "" {
		t.Skip("requires disposable assembly fixture")
	}
	if os.Getenv("MARB_CI_EPHEMERAL_DB") != "1" || filepath.Base(root) == "." {
		t.Fatal("explicit disposable qualification required")
	}
	must(t, canonical(root, true))
	must(t, private(root))
	marker, err := os.ReadFile(filepath.Join(root, "fixture-marker"))
	must(t, err)
	if string(marker) != "marb-disposable-backup-fixture-v1\n" {
		t.Fatal("wrong fixture marker")
	}
	restic := os.Getenv("MARB_TEST_RESTIC")
	must(t, canonical(restic, false))
	bundle := filepath.Join(root, "bundle")
	var capture Capture
	must(t, readJSON(filepath.Join(bundle, "capture.json"), 1<<20, &capture))
	repo, work := filepath.Join(root, "repository"), filepath.Join(root, "work")
	fresh, projection := filepath.Join(root, "fresh-work"), filepath.Join(root, "projection")
	for _, p := range []string{repo, work, fresh, projection} {
		must(t, os.Mkdir(p, 0700))
	}
	eng := Engine{C: Config{ServerID: capture.ServerID, Restic: restic,
		Repository: repo, PasswordFile: filepath.Join(root, "repository-password"),
		Workspace: work, Bundle: bundle, SourceRoots: []string{bundle},
		MinFreeBytes: 1 << 20, IntervalMinutes: 60, TimeoutMinutes: 10, StatusDirectory: projection},
		R: Process{Executable: restic}, Free: freeBytes, Lock: lockFile,
		Disk: func(p string) (string, error) {
			if p == repo {
				return "fixture-backup-device", nil
			}
			return "fixture-source-device", nil
		}}
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Minute)
	defer cancel()
	must(t, seal(ctx, bundle))
	id, err := eng.init(ctx)
	must(t, err)
	eng.C.RepositoryID = id
	status, err := eng.runBackup(ctx, false)
	must(t, err)
	if status.State != "verified-export" {
		t.Fatal("actual backup failed verification")
	}
	// Original bundle is unavailable to the recovery configuration.
	must(t, os.Rename(bundle, filepath.Join(root, "offline-original")))
	eng.C.Workspace, eng.C.Bundle, eng.C.SourceRoots = fresh, "", nil
	points, err := eng.recoveryPoints(ctx)
	must(t, err)
	if len(points) != 1 || points[0].SnapshotID != status.SnapshotID {
		t.Fatal("recovery inventory did not find verified capture")
	}
	m, h, target, err := eng.restoreRecoveryPoint(ctx, status.SnapshotID, false)
	must(t, err)
	if m.Capture.CaptureID != capture.CaptureID || !within(fresh, target) || !hashPattern.MatchString(h) {
		t.Fatal("wrong restored capture")
	}
	must(t, saveJSON(filepath.Join(root, "receipt.json"), map[string]string{
		"target": target, "captureId": capture.CaptureID, "manifestSha256": h,
	}))
}
