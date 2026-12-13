package main

import (
	"context"
	"encoding/json"
	"errors"
	"os"
	"sort"
	"strings"
	"time"
)

// RecoveryPoint is host-only inventory. A listed snapshot is not a verified backup;
// its actual capture timestamp and content become known only after manifest validation.
type RecoveryPoint struct {
	SnapshotID        string    `json:"snapshotId"`
	CaptureID         string    `json:"captureId"`
	SnapshotCreatedAt time.Time `json:"snapshotCreatedAt"`
	AmbiguousCapture  bool      `json:"ambiguousCapture"`
}

func parseRecoveryPoints(b []byte, serverID string) ([]RecoveryPoint, error) {
	var records []struct {
		ID   string    `json:"id"`
		Host string    `json:"hostname"`
		Time time.Time `json:"time"`
		Tags []string  `json:"tags"`
	}
	if len(b) > 16<<20 || json.Unmarshal(b, &records) != nil || records == nil || len(records) > 32768 {
		return nil, errors.New("invalid_snapshot_list")
	}
	points := make([]RecoveryPoint, 0, len(records))
	seen := make(map[string]bool, len(records))
	counts := make(map[string]int, len(records))
	for _, r := range records {
		if !hashPattern.MatchString(r.ID) || seen[r.ID] || r.Host != serverID || r.Time.IsZero() || !contains(r.Tags, backupTag) {
			return nil, errors.New("unexpected_snapshot")
		}
		capture := ""
		for _, tag := range r.Tags {
			if strings.HasPrefix(tag, "capture-") {
				v := strings.TrimPrefix(tag, "capture-")
				if capture != "" || !idPattern.MatchString(v) {
					return nil, errors.New("invalid_capture_tag")
				}
				capture = v
			}
		}
		if capture == "" {
			return nil, errors.New("invalid_capture_tag")
		}
		seen[r.ID] = true
		counts[capture]++
		points = append(points, RecoveryPoint{SnapshotID: r.ID, CaptureID: capture, SnapshotCreatedAt: r.Time.UTC()})
	}
	for i := range points {
		points[i].AmbiguousCapture = counts[points[i].CaptureID] > 1
	}
	sort.Slice(points, func(i, j int) bool {
		if points[i].SnapshotCreatedAt.Equal(points[j].SnapshotCreatedAt) {
			return points[i].SnapshotID < points[j].SnapshotID
		}
		return points[i].SnapshotCreatedAt.After(points[j].SnapshotCreatedAt)
	})
	return points, nil
}

func (e Engine) recoveryPoints(ctx context.Context) ([]RecoveryPoint, error) {
	if err := e.open(ctx); err != nil {
		return nil, err
	}
	b, err := e.restic(ctx, e.C.Workspace, "snapshots", "--json", "--host", e.C.ServerID, "--tag", backupTag)
	if err != nil {
		return nil, err
	}
	points, err := parseRecoveryPoints(b, e.C.ServerID)
	if err != nil {
		return nil, err
	}
	if err = e.open(ctx); err != nil {
		return nil, err
	}
	return points, nil
}

// Restore only an explicitly selected, server-scoped recovery point. Do not infer
// the latest snapshot, even when multiple snapshots share a capture tag.
func (e Engine) restoreRecoveryPoint(ctx context.Context, id string, dry bool) (Manifest, string, string, error) {
	if !hashPattern.MatchString(id) {
		return Manifest{}, "", "", errors.New("full_snapshot_id_required")
	}
	points, err := e.recoveryPoints(ctx)
	if err != nil {
		return Manifest{}, "", "", err
	}
	var selected *RecoveryPoint
	for i := range points {
		if points[i].SnapshotID == id {
			selected = &points[i]
			break
		}
	}
	if selected == nil {
		return Manifest{}, "", "", errors.New("recovery_point_not_found")
	}
	m, h, target, err := e.restore(ctx, id, dry)
	if err != nil {
		return Manifest{}, "", "", err
	}
	// restore() owns the newly created private target. On a later failure, only
	// that target may be removed; never a source, repository, or prior restore.
	keep := false
	defer func() {
		if !keep && target != "" {
			_ = os.RemoveAll(target)
		}
	}()
	if !dry && m.Capture.CaptureID != selected.CaptureID {
		return Manifest{}, "", "", errors.New("restore_capture_tag_mismatch")
	}
	if err = e.open(ctx); err != nil {
		return Manifest{}, "", "", err
	}
	keep = true
	return m, h, target, nil
}
