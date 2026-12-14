package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"os/signal"
	"path/filepath"
	"regexp"
	"syscall"
	"time"
)

type Status struct {
	Format         int        `json:"format"`
	ServerID       string     `json:"serverId"`
	State          string     `json:"state"`
	UpdatedAt      time.Time  `json:"updatedAt"`
	LastVerifiedAt *time.Time `json:"lastVerifiedAt,omitempty"`
	SnapshotID     string     `json:"snapshotId,omitempty"`
	CaptureID      string     `json:"captureId,omitempty"`
	CapturedAt     *time.Time `json:"capturedAt,omitempty"`
	ErrorCode      string     `json:"errorCode,omitempty"`
}

var safeError = regexp.MustCompile(`^[a-z][a-z0-9_]{0,95}$`)

func code(e error) string {
	if errors.Is(e, context.Canceled) {
		return "cancelled"
	}
	if errors.Is(e, context.DeadlineExceeded) {
		return "deadline_exceeded"
	}
	if safeError.MatchString(e.Error()) {
		return e.Error()
	}
	return "operation_failed"
}
func saveJSON(path string, s any) error { return saveJSONMode(path, s, 0600) }
func saveJSONMode(path string, s any, mode os.FileMode) error {
	f, e := os.CreateTemp(filepath.Dir(path), ".status-")
	if e != nil {
		return e
	}
	defer os.Remove(f.Name())
	defer f.Close()
	if e = json.NewEncoder(f).Encode(s); e != nil {
		return e
	}
	if e = f.Chmod(mode); e != nil {
		return e
	}
	if e = f.Sync(); e != nil {
		return e
	}
	if e = f.Close(); e != nil {
		return e
	}
	if e = os.Rename(f.Name(), path); e != nil {
		return e
	}
	d, e := os.Open(filepath.Dir(path))
	if e != nil {
		return e
	}
	defer d.Close()
	return d.Sync()
}
func (e Engine) runBackup(ctx context.Context, tick bool) (Status, error) {
	p := filepath.Join(e.C.Workspace, "status.json")
	s := Status{Format: 1, ServerID: e.C.ServerID}
	if x := readJSON(p, 1<<20, &s); x != nil && !os.IsNotExist(x) {
		return s, x
	}
	if s.Format != 1 || s.ServerID != e.C.ServerID {
		return s, errors.New("invalid_status")
	}
	now := time.Now().UTC()
	if tick {
		delay := time.Duration(e.C.IntervalMinutes) * time.Minute
		if s.State == "failed" || s.State == "running" {
			delay = 5 * time.Minute
		}
		if !s.UpdatedAt.IsZero() && now.Before(s.UpdatedAt.Add(delay)) {
			return s, nil
		}
	}
	if tick && s.LastVerifiedAt != nil && s.CaptureID != "" {
		var d Capture
		if x := readJSON(filepath.Join(e.C.Bundle, "capture.json"), 1<<20, &d); x != nil || d.CaptureID == s.CaptureID || s.CapturedAt != nil && !d.CapturedAt.After(*s.CapturedAt) {
			s.State = "failed"
			s.UpdatedAt = now
			s.ErrorCode = "fresh_capture_required"
			if x := e.persistBackup(p, s); x != nil {
				return s, x
			}
			return s, errors.New("fresh_capture_required")
		}
	}
	s.State = "running"
	s.UpdatedAt = now
	s.ErrorCode = ""
	if x := e.persistBackup(p, s); x != nil {
		return s, x
	}
	var id string
	var capture Capture
	x := e.validate()
	if x == nil {
		id, capture, x = e.backup(ctx)
	}
	now = time.Now().UTC()
	s.UpdatedAt = now
	if x != nil {
		s.State = "failed"
		s.ErrorCode = code(x)
	} else {
		s.State = "verified-export"
		s.LastVerifiedAt = &now
		s.SnapshotID = id
		s.CaptureID = capture.CaptureID
		captured := capture.CapturedAt.UTC()
		s.CapturedAt = &captured
	}
	if y := e.persistBackup(p, s); y != nil {
		return s, y
	}
	return s, x
}
func run(ctx context.Context, args []string) (any, error) {
	if len(args) < 2 {
		return nil, errors.New("usage_marb_backup_config_operation")
	}
	if x := canonical(args[0], false); x != nil {
		return nil, x
	}
	if x := private(args[0]); x != nil {
		return nil, x
	}
	var c Config
	if x := readJSON(args[0], 1<<20, &c); x != nil {
		return nil, x
	}
	e := Engine{c, Process{Executable: c.Restic}, diskID, freeBytes, lockFile}
	if args[1] == "recover-peer" || args[1] == "recover-peer-dry-run" || args[1] == "list-peer" || args[1] == "discover" || args[1] == "publish-status" || args[1] == "backup" || args[1] == "tick" {
		if x := e.validateWorkspace(); x != nil {
			return nil, x
		}
	} else if x := e.validate(); x != nil {
		return nil, x
	}
	if (c.Bundle != "" && within(c.Bundle, args[0])) || (c.StatusDirectory != "" && within(c.StatusDirectory, args[0])) {
		return nil, errors.New("config_inside_capture")
	}
	unlock, x := e.Lock(filepath.Join(c.Workspace, "operation.lock"))
	if x != nil {
		return nil, x
	}
	defer unlock()
	ctx, cancel := context.WithTimeout(ctx, time.Duration(c.TimeoutMinutes)*time.Minute)
	defer cancel()
	if args[1] != "restore" && args[1] != "restore-dry-run" && args[1] != "replicate" && args[1] != "recover-peer" && args[1] != "recover-peer-dry-run" && args[1] != "list-peer" && len(args) != 2 {
		return nil, errors.New("unexpected_arguments")
	}
	switch args[1] {
	case "discover":
		return discover(e.C.SourceRoots)
	case "publish-status":
		return map[string]string{"state": "status_published"}, e.publishStatus()
	case "list":
		points, x := e.recoveryPoints(ctx)
		return map[string]any{"state": "listed_unverified", "points": points}, x
	case "replicate", "recover-peer", "recover-peer-dry-run", "list-peer":
		want := 4
		if args[1] == "list-peer" {
			want = 3
		}
		if len(args) != want {
			return nil, errors.New("peer_config_and_full_snapshot_required")
		}
		peer, x := loadPeer(e.C, args[2])
		if x != nil {
			return nil, x
		}
		dest, x := peer.engine(e, args[1] != "replicate")
		if x != nil {
			return nil, x
		}
		if args[1] == "replicate" {
			return e.replicate(ctx, dest, peer.ID, args[3])
		}
		if args[1] == "list-peer" {
			points, x := dest.recoveryPoints(ctx)
			return map[string]any{"state": "listed_unverified", "points": points}, x
		}
		m, h, target, x := dest.restoreRecoveryPoint(ctx, args[3], args[1] == "recover-peer-dry-run")
		if x != nil {
			return nil, x
		}
		if target == "" {
			return map[string]string{"state": "dry_run_only"}, nil
		}
		return map[string]string{"state": "verified_staged_restore", "target": target, "manifestSha256": h, "captureId": m.Capture.CaptureID}, nil
	case "seal":
		if x = e.independent(); x != nil {
			return nil, x
		}
		return map[string]string{"state": "sealed-export"}, seal(ctx, c.Bundle)
	case "init":
		id, x := e.init(ctx)
		return map[string]string{"repositoryId": id}, x
	case "backup", "tick":
		return e.runBackup(ctx, args[1] == "tick")
	case "check":
		if x = e.open(ctx); x != nil {
			return nil, x
		}
		_, x = e.restic(ctx, c.Workspace, "check", "--read-data")
		return map[string]string{"state": "repository_checked"}, x
	case "retention-dry-run":
		if x = e.open(ctx); x != nil {
			return nil, x
		}
		plan, x := e.retention(ctx)
		return map[string]any{"state": "dry_run_only", "plan": plan}, x
	case "restore", "restore-dry-run":
		if len(args) != 3 {
			return nil, errors.New("full_snapshot_id_required")
		}
		m, h, target, x := e.restoreRecoveryPoint(ctx, args[2], args[1] == "restore-dry-run")
		if x != nil {
			return nil, x
		}
		if target == "" {
			return map[string]string{"state": "dry_run_only"}, nil
		}
		return map[string]string{"state": "verified_staged_restore", "target": target, "manifestSha256": h, "captureId": m.Capture.CaptureID}, nil
	default:
		return nil, errors.New("unknown_operation")
	}
}
func main() {
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	v, e := run(ctx, os.Args[1:])
	if e != nil {
		fmt.Fprintln(os.Stderr, code(e))
		os.Exit(1)
	}
	if e = json.NewEncoder(os.Stdout).Encode(v); e != nil {
		os.Exit(1)
	}
}
