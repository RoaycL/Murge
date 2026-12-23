package main

import (
	"errors"
	"fmt"
	"os"
	"path/filepath"
)

// serviceReplacement is the host surface of one service install or upgrade.
type serviceReplacement struct {
	// Executable is the installed service image that Install replaces.
	Executable string
	// Stop stops an installed service and reports whether there was one.
	Stop func() (bool, error)
	// Prepare writes the service's directories, trust and data.
	Prepare func() error
	Install func() error
	// Start registers the service, starts it and waits until it runs.
	Start func() error
}

// replaceService installs or upgrades the service. When an upgrade fails, the
// previous executable goes back in place and is started again: an outdated
// service still runs the core, a stopped one does not. The error is returned
// either way, so the installer and the app can offer a repair.
func replaceService(replacement serviceReplacement) error {
	existed, err := replacement.Stop()
	if err != nil {
		if existed {
			err = restoreService(replacement, "", err)
		}
		return err
	}
	previous := ""
	if existed {
		previous = replacement.Executable + ".previous"
		if err := os.Remove(previous); err != nil && !errors.Is(err, os.ErrNotExist) {
			previous = ""
		} else if err := os.Link(replacement.Executable, previous); err != nil {
			// Without a copy only a failed replacement can be rolled back,
			// which leaves the old executable where it is.
			previous = ""
		}
	}
	err = replacement.Prepare()
	if err == nil {
		if err = replacement.Install(); err == nil {
			err = replacement.Start()
		}
	}
	if err == nil {
		if previous != "" {
			_ = os.Remove(previous)
		}
		return nil
	}
	if existed {
		return restoreService(replacement, previous, err)
	}
	return err
}

// restoreService brings the previous service back after cause.
func restoreService(replacement serviceReplacement, previous string, cause error) error {
	if previous != "" {
		if err := renameWithRetry(previous, replacement.Executable); err != nil {
			return fmt.Errorf("%w; restore previous service: %v", cause, err)
		}
	}
	if err := replacement.Start(); err != nil {
		return fmt.Errorf("%w; restart previous service: %v", cause, err)
	}
	return fmt.Errorf("%w; the previous service was kept", cause)
}

// installFailureFile, next to the packaged service, holds the reason of the
// last failed --install. The administrator-owned directory is readable by the
// GUI, which then offers a repair: a silent update shows nothing itself.
const installFailureFile = "install-failure.txt"

// recordInstallResult keeps the failure of an install for the GUI, or removes
// the record of an earlier one, and returns err unchanged.
func recordInstallResult(bootstrapDirectory string, err error) error {
	path := filepath.Join(bootstrapDirectory, installFailureFile)
	if err == nil {
		_ = os.Remove(path)
		return nil
	}
	_ = os.WriteFile(path, []byte(err.Error()), 0644)
	return err
}
