package main

import (
	"bytes"
	"context"
	"crypto/subtle"
	"errors"
	"io"
	"net/url"
	"os"
	"path/filepath"
	"strings"
	"time"
)

type Peer struct {
	ID              string `json:"id"`
	Repository      string `json:"repository"`
	RepositoryID    string `json:"repositoryId"`
	PasswordFile    string `json:"passwordFile"`
	CredentialsFile string `json:"credentialsFile"`
}
type Credentials struct {
	Username string `json:"username"`
	Password string `json:"password"`
}

func secretFile(p string) ([]byte, error) {
	if e := canonical(p, false); e != nil {
		return nil, e
	}
	if e := private(p); e != nil {
		return nil, e
	}
	f, e := os.Open(p)
	if e != nil {
		return nil, e
	}
	defer f.Close()
	info, e := f.Stat()
	if e != nil {
		return nil, e
	}
	if info.Size() > 4097 {
		return nil, errors.New("invalid_secret_file")
	}
	b, e := io.ReadAll(io.LimitReader(f, 4097))
	if e != nil {
		return nil, e
	}
	b = bytes.TrimSpace(b)
	if len(b) < 16 || len(b) > 4096 || bytes.ContainsAny(b, "\r\n\x00") {
		return nil, errors.New("invalid_secret_file")
	}
	return b, nil
}
func loadPeer(c Config, path string) (Peer, error) {
	var p Peer
	if e := canonical(path, false); e != nil {
		return p, e
	}
	if e := private(path); e != nil {
		return p, e
	}
	if e := readJSON(path, 1<<20, &p); e != nil {
		return p, e
	}
	if !idPattern.MatchString(p.ID) || !hashPattern.MatchString(p.RepositoryID) || p.RepositoryID == c.RepositoryID {
		return p, errors.New("independent_peer_identity_required")
	}
	u, e := url.Parse(strings.TrimPrefix(p.Repository, "rest:"))
	if e != nil || !strings.HasPrefix(p.Repository, "rest:https://") || u.Scheme != "https" || u.Hostname() == "" || u.User != nil || u.RawQuery != "" || u.ForceQuery || u.Fragment != "" || u.Path == "" || u.Path == "/" || u.RawPath != "" {
		return p, errors.New("invalid_peer_repository_url")
	}
	for _, seg := range strings.Split(strings.Trim(u.Path, "/"), "/") {
		if !idPattern.MatchString(seg) {
			return p, errors.New("invalid_peer_namespace")
		}
	}
	for _, s := range []string{path, p.PasswordFile, p.CredentialsFile} {
		if e := canonical(s, false); e != nil {
			return p, e
		}
		if e := private(s); e != nil {
			return p, e
		}
		if within(c.Repository, s) || within(c.Workspace, s) || (c.Bundle != "" && within(c.Bundle, s)) || (c.StatusDirectory != "" && within(c.StatusDirectory, s)) {
			return p, errors.New("peer_secret_inside_data")
		}
	}
	return p, nil
}
func (p Peer) engine(src Engine, recovery bool) (Engine, error) {
	b, e := secretFile(p.PasswordFile)
	if e != nil {
		return Engine{}, e
	}
	if !recovery {
		a, e := secretFile(src.C.PasswordFile)
		if e != nil {
			return Engine{}, e
		}
		if subtle.ConstantTimeCompare(a, b) == 1 {
			return Engine{}, errors.New("peer_password_reused")
		}
	}
	var cr Credentials
	if e = readJSON(p.CredentialsFile, 16384, &cr); e != nil {
		return Engine{}, e
	}
	if cr.Username == "" || cr.Password == "" || len(cr.Username) > 256 || len(cr.Password) > 4096 || strings.ContainsAny(cr.Username, "\r\n\x00:") || strings.ContainsAny(cr.Password, "\r\n\x00") {
		return Engine{}, errors.New("invalid_peer_credentials")
	}
	c := src.C
	c.Repository = p.Repository
	c.RepositoryID = p.RepositoryID
	c.PasswordFile = p.PasswordFile
	return Engine{c, Process{Executable: c.Restic, RestUsername: cr.Username, RestPassword: cr.Password}, src.Disk, src.Free, src.Lock}, nil
}

type ReplicationStatus struct {
	Format           int        `json:"format"`
	ServerID         string     `json:"serverId"`
	PeerID           string     `json:"peerId"`
	State            string     `json:"state"`
	UpdatedAt        time.Time  `json:"updatedAt"`
	SourceSnapshotID string     `json:"sourceSnapshotId,omitempty"`
	PeerSnapshotID   string     `json:"peerSnapshotId,omitempty"`
	CaptureID        string     `json:"captureId,omitempty"`
	ErrorCode        string     `json:"errorCode,omitempty"`
	LastVerifiedAt   *time.Time `json:"lastVerifiedAt,omitempty"`
	CapturedAt       *time.Time `json:"capturedAt,omitempty"`
}

func (e Engine) replicate(ctx context.Context, dest Engine, peerID, id string) (ReplicationStatus, error) {
	path := filepath.Join(e.C.Workspace, "replication-status.json")
	s := ReplicationStatus{Format: 1, ServerID: e.C.ServerID, PeerID: peerID}
	var previous ReplicationStatus
	if x := readJSON(path, 1<<20, &previous); x == nil {
		if previous.Format != 1 || previous.ServerID != e.C.ServerID {
			return s, errors.New("invalid_status")
		}
		if previous.PeerID == peerID {
			s = previous
		}
	} else if !os.IsNotExist(x) {
		return s, x
	}
	s.State = "running"
	s.ErrorCode = ""
	s.UpdatedAt = time.Now().UTC()
	if x := e.persistReplication(path, s); x != nil {
		return s, x
	}
	work := func() error {
		if !hashPattern.MatchString(id) {
			return errors.New("full_snapshot_id_required")
		}
		if x := e.open(ctx); x != nil {
			return x
		}
		if x := dest.open(ctx); x != nil {
			return x
		}
		if e.C.RepositoryID == dest.C.RepositoryID {
			return errors.New("independent_peer_identity_required")
		}
		m, h, target, x := e.restore(ctx, id, false)
		if x != nil {
			return x
		}
		if x = os.RemoveAll(target); x != nil {
			return x
		}
		ids, x := dest.snapshots(ctx, m.Capture.CaptureID)
		if x != nil {
			return x
		}
		if len(ids) == 0 {
			if _, x = dest.restic(ctx, dest.C.Workspace, "copy", "--from-repo", e.C.Repository, "--from-password-file", e.C.PasswordFile, id); x != nil {
				return x
			}
			ids, x = dest.snapshots(ctx, m.Capture.CaptureID)
			if x != nil {
				return x
			}
		}
		if len(ids) != 1 {
			return errors.New("ambiguous_peer_snapshot")
		}
		if x = dest.checkSnapshot(ctx, ids[0], h); x != nil {
			return x
		}
		if x = dest.open(ctx); x != nil {
			return x
		}
		s.SourceSnapshotID = id
		s.PeerSnapshotID = ids[0]
		s.CaptureID = m.Capture.CaptureID
		captured := m.Capture.CapturedAt.UTC()
		s.CapturedAt = &captured
		return nil
	}
	x := work()
	s.UpdatedAt = time.Now().UTC()
	if x != nil {
		s.State = "failed"
		s.ErrorCode = code(x)
	} else {
		s.State = "verified-export"
		t := s.UpdatedAt
		s.LastVerifiedAt = &t
	}
	if y := e.persistReplication(path, s); y != nil {
		return s, y
	}
	return s, x
}
