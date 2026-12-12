//go:build linux

package main

import (
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"syscall"
)

// Intentionally fail closed for overlay, network, loop, RAID, LVM, Btrfs and unknown storage.
// Only a direct ext4/xfs filesystem on a simple physical block disk is admitted.
func diskID(path string) (string, error) {
	var st syscall.Stat_t
	if e := syscall.Stat(path, &st); e != nil {
		return "", e
	}
	d := uint64(st.Dev)
	major := ((d >> 8) & 0xfff) | ((d >> 32) & 0xfffff000)
	minor := (d & 0xff) | ((d >> 12) & 0xffffff00)
	b, e := os.ReadFile("/proc/self/mountinfo")
	if e != nil {
		return "", e
	}
	dev := fmt.Sprintf("%d:%d", major, minor)
	valid := false
	for _, line := range strings.Split(string(b), "\n") {
		s := strings.SplitN(line, " - ", 2)
		if len(s) != 2 {
			continue
		}
		a, z := strings.Fields(s[0]), strings.Fields(s[1])
		if len(a) > 4 && len(z) > 0 {
			mount := strings.NewReplacer("\\040", " ", "\\011", "\t", "\\012", "\n", "\\134", "\\").Replace(a[4])
			if mount != path && within(path, mount) {
				return "", errors.New("nested_mount")
			}
			if a[2] == dev && within(mount, path) && (z[0] == "ext4" || z[0] == "xfs") {
				valid = true
			}
		}
	}
	if !valid {
		return "", errors.New("unsupported_filesystem")
	}
	p, e := filepath.EvalSymlinks("/sys/dev/block/" + dev)
	if e != nil {
		return "", e
	}
	if _, e = os.Stat(filepath.Join(p, "partition")); e == nil {
		p = filepath.Dir(p)
	} else if !os.IsNotExist(e) {
		return "", e
	}
	if strings.Contains(p, "/virtual/") {
		return "", errors.New("virtual_or_composite_disk")
	}
	if _, e = os.Stat(filepath.Join(p, "device")); e != nil {
		return "", errors.New("unproven_physical_disk")
	}
	return p, nil
}
func freeBytes(path string) (uint64, error) {
	var s syscall.Statfs_t
	if e := syscall.Statfs(path, &s); e != nil {
		return 0, e
	}
	return s.Bavail * uint64(s.Bsize), nil
}
func lockFile(path string) (func(), error) {
	f, e := os.OpenFile(path, os.O_CREATE|os.O_RDWR, 0600)
	if e != nil {
		return nil, e
	}
	if e = syscall.Flock(int(f.Fd()), syscall.LOCK_EX|syscall.LOCK_NB); e != nil {
		f.Close()
		return nil, errors.New("operation_in_progress")
	}
	return func() { f.Close() }, nil
}
