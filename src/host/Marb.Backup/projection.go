package main

import (
	"errors"
	"os"
	"path/filepath"
	"time"
)

// Separate host-owned status directory; read-only gateway, no keys or internal IDs.
type Projection struct {
	Format         int        `json:"format"`
	ServerID       string     `json:"serverId"`
	State          string     `json:"state"`
	UpdatedAt      time.Time  `json:"updatedAt"`
	LastVerifiedAt *time.Time `json:"lastVerifiedAt,omitempty"`
	CapturedAt     *time.Time `json:"capturedAt,omitempty"`
	ErrorCode      string     `json:"errorCode,omitempty"`
}

func validateProjection(c Config) error {
	p := c.StatusDirectory
	if x := canonical(p, true); x != nil {
		return x
	}
	info, x := os.Stat(p)
	if x != nil {
		return x
	}
	if info.Mode().Perm()&0022 != 0 {
		return errors.New("status_directory_not_protected")
	}
	for _, d := range append(append([]string{}, c.SourceRoots...), c.Repository, c.Workspace, c.Bundle) {
		if d != "" && overlap(d, p) {
			return errors.New("status_directory_overlaps_data")
		}
	}
	for _, f := range []string{c.Restic, c.PasswordFile} {
		if f != "" && within(p, f) {
			return errors.New("secret_inside_status_directory")
		}
	}
	return nil
}
func (e Engine) project(name string, s Projection) error {
	if e.C.StatusDirectory == "" {
		return nil
	}
	if x := validateProjection(e.C); x != nil {
		return x
	}
	if s.Format != 1 || s.ServerID != e.C.ServerID {
		return errors.New("invalid_status")
	}
	if x := saveJSONMode(filepath.Join(e.C.StatusDirectory, name), s, 0640); x != nil {
		return errors.New("status_publish_failed")
	}
	return nil
}
func (e Engine) persistBackup(p string, s Status) error {
	if x := saveJSON(p, s); x != nil {
		return x
	}
	return e.project("status.json", Projection{s.Format, s.ServerID, s.State, s.UpdatedAt, s.LastVerifiedAt, s.CapturedAt, s.ErrorCode})
}
func (e Engine) persistReplication(p string, s ReplicationStatus) error {
	if x := saveJSON(p, s); x != nil {
		return x
	}
	return e.project("replication-status.json", Projection{s.Format, s.ServerID, s.State, s.UpdatedAt, s.LastVerifiedAt, s.CapturedAt, s.ErrorCode})
}
func (e Engine) publishStatus() error {
	if e.C.StatusDirectory == "" {
		return errors.New("status_directory_not_configured")
	}
	var s Status
	var r ReplicationStatus
	if x := readJSON(filepath.Join(e.C.Workspace, "status.json"), 1<<20, &s); x == nil {
		if x = e.project("status.json", Projection{s.Format, s.ServerID, s.State, s.UpdatedAt, s.LastVerifiedAt, s.CapturedAt, s.ErrorCode}); x != nil {
			return x
		}
	} else if os.IsNotExist(x) {
		if x = e.project("status.json", Projection{Format: 1, ServerID: e.C.ServerID, State: "failed", UpdatedAt: time.Now().UTC(), ErrorCode: "host_status_not_reported"}); x != nil {
			return x
		}
	} else {
		return x
	}
	if x := readJSON(filepath.Join(e.C.Workspace, "replication-status.json"), 1<<20, &r); x == nil {
		return e.project("replication-status.json", Projection{r.Format, r.ServerID, r.State, r.UpdatedAt, r.LastVerifiedAt, r.CapturedAt, r.ErrorCode})
	} else if os.IsNotExist(x) {
		return e.project("replication-status.json", Projection{Format: 1, ServerID: e.C.ServerID, State: "failed", UpdatedAt: time.Now().UTC(), ErrorCode: "host_status_not_reported"})
	} else {
		return x
	}
}
