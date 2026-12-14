//go:build !linux

package main

import "errors"

func diskID(string) (string, error)    { return "", errors.New("physical_disk_attestation_unsupported") }
func freeBytes(string) (uint64, error) { return 0, errors.New("capacity_attestation_unsupported") }
func lockFile(string) (func(), error)  { return nil, errors.New("host_lock_unsupported") }

type DriveCandidate struct{}

func discover([]string) ([]DriveCandidate, error) {
	return nil, errors.New("physical_disk_attestation_unsupported")
}
