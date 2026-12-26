package main

import (
	"crypto/rand"
	"errors"
	"fmt"
	"os"
	"path/filepath"
)

type serviceReplacement struct {
	Executable string
	Stop       func() (existed bool, err error)
	Prepare    func() error
	Install    func() error // Atomic replacement. On error the original is still in place.
	Start      func() error
}

func replaceService(r serviceReplacement) error {
	if !filepath.IsAbs(r.Executable) || r.Stop == nil || r.Prepare == nil || r.Install == nil || r.Start == nil {
		return errors.New("service upgrade requires an absolute executable path and stop, prepare, install and start operations")
	}
	existed, err := r.Stop()
	restart := func(cause error) error {
		if !existed {
			return cause
		}
		if err := r.Start(); err != nil {
			return fmt.Errorf("%w; restart previous service: %w", cause, err)
		}
		return fmt.Errorf("%w; %w", cause, errPreviousRunning)
	}
	if err != nil {
		return restart(err)
	}
	if err := r.Prepare(); err != nil {
		return restart(err)
	}
	previous := r.Executable + ".previous"
	if existed {
		// A retry after a failed rollback must not discard the surviving image.
		if info, err := os.Lstat(previous); err == nil && info.Mode().IsRegular() {
			previous += "-" + rand.Text()
		}
		if err := replaceFile(os.Link, r.Executable, previous, imageAttempts); err != nil {
			// Repair is still possible when the registered image itself is missing.
			if _, statErr := os.Lstat(r.Executable); !errors.Is(statErr, os.ErrNotExist) {
				return restart(fmt.Errorf("backup service before replacement: %w", err))
			}
			existed = false
		}
	}
	if err := r.Install(); err != nil {
		if existed {
			removeInstallFile(previous)
		}
		return restart(err)
	}
	err = r.Start()
	if !existed {
		return err
	}
	if err == nil {
		removeInstallFile(previous)
		return nil
	}
	// A timeout does not prove the new process exited. Never switch the
	// image underneath it or claim that a still-running new service is old.
	if _, stopErr := r.Stop(); stopErr != nil {
		return fmt.Errorf("%w; cannot stop replacement, backup retained at %s: %w", err, previous, stopErr)
	}
	if restoreErr := replaceFile(os.Rename, previous, r.Executable, imageAttempts); restoreErr != nil {
		return fmt.Errorf("%w; restore service failed, backup retained at %s: %w", err, previous, restoreErr)
	}
	return restart(err)
}

// Cleanup failures must not turn a running service into a failed install.
func removeInstallFile(path string) {
	if err := os.Remove(path); err != nil && !errors.Is(err, os.ErrNotExist) {
		fmt.Fprintf(os.Stderr, "service install cleanup: %v\n", err)
	}
}

const installFailureFile = "install-failure.txt"

var (
	errInstallerBusy   = errors.New("another service install, repair or removal is in progress")
	errInstallRecorded = errors.New("service install failed")
	errPreviousRunning = errors.New("the previous service is running")
)

// Both the NSIS installer and the in-app repair consume this result.
// Only 10 and 12 have a current install-failure.txt.
func installerExitCode(err error) int {
	switch {
	case err == nil:
		return 0
	case errors.Is(err, errInstallerBusy):
		return 11
	case errors.Is(err, errPreviousRunning):
		if errors.Is(err, errInstallRecorded) {
			return 12
		}
		// A diagnostic write failure must never trigger another install.
		return 13
	case errors.Is(err, errInstallRecorded):
		return 10
	default:
		return 1
	}
}

func recordInstallResult(directory string, err error) error {
	path := filepath.Join(directory, installFailureFile)
	if err == nil {
		removeInstallFile(path)
		return nil
	}
	if writeErr := writePrivateFile(path, []byte(err.Error())); writeErr != nil {
		return fmt.Errorf("%w; record install failure: %w", err, writeErr)
	}
	return fmt.Errorf("%w: %w", errInstallRecorded, err)
}
