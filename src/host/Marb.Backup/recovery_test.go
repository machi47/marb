package main

import (
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func recoveryJSON(t *testing.T, ids, captures []string) []byte {
	t.Helper()
	records := make([]map[string]any, 0, len(ids))
	for i, id := range ids {
		records = append(records, map[string]any{"id": id, "hostname": "server-1", "time": "2026-01-01T00:00:00Z", "tags": []string{backupTag, "capture-" + captures[i]}, "paths": []string{"/private/original/bundle"}})
	}
	b, err := json.Marshal(records)
	must(t, err)
	return b
}

func TestRecoveryPointInventory(t *testing.T) {
	a, b, c := strings.Repeat("a", 64), strings.Repeat("b", 64), strings.Repeat("c", 64)
	raw := recoveryJSON(t, []string{c, b, a}, []string{"capture-2", "capture-1", "capture-1"})
	points, err := parseRecoveryPoints(raw, "server-1")
	must(t, err)
	if len(points) != 3 || points[0].SnapshotID != a || points[1].SnapshotID != b || points[2].SnapshotID != c || !points[0].AmbiguousCapture || !points[1].AmbiguousCapture || points[2].AmbiguousCapture {
		t.Fatalf("unexpected points: %+v", points)
	}
	encoded, err := json.Marshal(points)
	must(t, err)
	if strings.Contains(string(encoded), "/private/original") || strings.Contains(string(encoded), "verified") {
		t.Fatal("inventory leaked path or claimed verification")
	}
	points, err = parseRecoveryPoints([]byte("[]"), "server-1")
	must(t, err)
	if points == nil || len(points) != 0 {
		t.Fatal("expected explicit empty inventory")
	}
}

func TestRecoveryInventoryRejectsMalformedMetadata(t *testing.T) {
	a := strings.Repeat("a", 64)
	valid := string(recoveryJSON(t, []string{a}, []string{"capture-1"}))
	cases := map[string]string{
		"wrong_host":       strings.ReplaceAll(valid, "server-1", "server-2"),
		"wrong_id":         strings.ReplaceAll(valid, a, "latest"),
		"missing_capture":  strings.ReplaceAll(valid, "capture-capture-1", "unrelated"),
		"invalid_capture":  strings.ReplaceAll(valid, "capture-capture-1", "capture-../bad"),
		"multiple_capture": strings.ReplaceAll(valid, `"capture-capture-1"`, `"capture-capture-1","capture-other"`),
		"missing_marker":   strings.ReplaceAll(valid, backupTag, "unrelated"),
		"zero_time":        strings.ReplaceAll(valid, "2026-01-01T00:00:00Z", "0001-01-01T00:00:00Z"),
		"duplicate_id":     string(recoveryJSON(t, []string{a, a}, []string{"capture-1", "capture-2"})),
		"null":             "null", "invalid": "{", "trailing": valid + "[]",
	}
	for name, raw := range cases {
		t.Run(name, func(t *testing.T) {
			if _, err := parseRecoveryPoints([]byte(raw), "server-1"); err == nil {
				t.Fatal("accepted invalid inventory")
			}
		})
	}
}

func TestSelectedRecoveryPointRequiresMatchingCapture(t *testing.T) {
	e, f := setup(t)
	ctx := context.Background()
	a := strings.Repeat("a", 64)
	f.listOutput = recoveryJSON(t, []string{a}, []string{"other-capture"})
	if _, _, _, err := e.restoreRecoveryPoint(ctx, strings.Repeat("b", 64), false); err == nil || err.Error() != "recovery_point_not_found" {
		t.Fatalf("unexpected missing recovery point result: %v", err)
	}
	for _, args := range f.calls {
		if contains(args, "restore") {
			t.Fatal("restored unlisted snapshot")
		}
	}
	if _, _, _, err := e.restoreRecoveryPoint(ctx, a, false); err == nil || err.Error() != "restore_capture_tag_mismatch" {
		t.Fatalf("accepted mismatched manifest capture: %v", err)
	}
	matches, err := filepath.Glob(filepath.Join(e.C.Workspace, "restore-*"))
	must(t, err)
	if len(matches) != 0 {
		t.Fatal("invalid staged restore retained")
	}
	f.listOutput = recoveryJSON(t, []string{a}, []string{"capture-1"})
	if _, _, target, err := e.restoreRecoveryPoint(ctx, a, true); err != nil || target != "" {
		t.Fatalf("dry run unexpectedly retained output: %q %v", target, err)
	}
	m, h, target, err := e.restoreRecoveryPoint(ctx, a, false)
	must(t, err)
	if m.Capture.CaptureID != "capture-1" || !hashPattern.MatchString(h) || target == "" {
		t.Fatal("missing verified stage")
	}
	_, err = os.Stat(filepath.Join(target, "bundle", manifestName))
	must(t, err)
	if _, _, _, err = e.restoreRecoveryPoint(ctx, "latest", false); err == nil {
		t.Fatal("accepted implicit latest recovery point")
	}
}
