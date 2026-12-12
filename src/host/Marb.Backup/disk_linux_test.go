//go:build linux

package main

import (
	"path/filepath"
	"testing"
)

func TestExclusiveLock(t *testing.T) {
	p := filepath.Join(t.TempDir(), "lock")
	release, e := lockFile(p)
	must(t, e)
	if second, x := lockFile(p); x == nil {
		second()
		t.Fatal("concurrent lock granted")
	}
	release()
	again, e := lockFile(p)
	must(t, e)
	again()
}
