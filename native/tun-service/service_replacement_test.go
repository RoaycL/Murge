package main

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// fakeInstall records the executable that each start saw.
type fakeInstall struct {
	executable string
	existed    bool
	stopErr    error
	prepareErr error
	installErr error
	// brokenNew makes the new executable fail to start.
	brokenNew bool
	started   []string
}

func (fake *fakeInstall) run() error {
	return replaceService(serviceReplacement{
		Executable: fake.executable,
		Stop:       func() (bool, error) { return fake.existed, fake.stopErr },
		Prepare:    func() error { return fake.prepareErr },
		Install: func() error {
			if fake.installErr != nil {
				return fake.installErr
			}
			temporary := fake.executable + ".tmp"
			if err := os.WriteFile(temporary, []byte("new"), 0600); err != nil {
				return err
			}
			return os.Rename(temporary, fake.executable)
		},
		Start: func() error {
			data, err := os.ReadFile(fake.executable)
			if err != nil {
				return err
			}
			if fake.brokenNew && string(data) == "new" {
				return errors.New("new service crashed")
			}
			fake.started = append(fake.started, string(data))
			return nil
		},
	})
}

func newFakeInstall(t *testing.T, existed bool) *fakeInstall {
	t.Helper()
	fake := &fakeInstall{executable: filepath.Join(t.TempDir(), "service.exe"), existed: existed}
	if existed {
		if err := os.WriteFile(fake.executable, []byte("old"), 0600); err != nil {
			t.Fatal(err)
		}
	}
	return fake
}

func TestReplaceServiceStartsTheNewExecutable(t *testing.T) {
	for _, existed := range []bool{false, true} {
		fake := newFakeInstall(t, existed)
		if err := fake.run(); err != nil {
			t.Fatal(err)
		}
		if strings.Join(fake.started, ",") != "new" {
			t.Fatalf("existed=%v started %v", existed, fake.started)
		}
		if _, err := os.Lstat(fake.executable + ".previous"); !errors.Is(err, os.ErrNotExist) {
			t.Fatalf("previous executable was left behind: %v", err)
		}
	}
}

func TestFailedUpgradeKeepsThePreviousServiceRunning(t *testing.T) {
	failure := errors.New("step failed")
	cases := map[string]func(*fakeInstall){
		"stop":    func(fake *fakeInstall) { fake.stopErr = failure },
		"prepare": func(fake *fakeInstall) { fake.prepareErr = failure },
		"install": func(fake *fakeInstall) { fake.installErr = failure },
		"start":   func(fake *fakeInstall) { fake.brokenNew = true },
	}
	for name, arrange := range cases {
		t.Run(name, func(t *testing.T) {
			fake := newFakeInstall(t, true)
			arrange(fake)
			err := fake.run()
			if err == nil {
				t.Fatal("a failed upgrade must be reported")
			}
			if name != "start" && !errors.Is(err, failure) {
				t.Fatalf("cause was lost: %v", err)
			}
			if strings.Join(fake.started, ",") != "old" {
				t.Fatalf("started %v, want the previous service", fake.started)
			}
		})
	}
}

func TestFailedFirstInstallHasNothingToRestore(t *testing.T) {
	fake := newFakeInstall(t, false)
	fake.brokenNew = true
	if err := fake.run(); err == nil || strings.Contains(err.Error(), "previous") {
		t.Fatalf("unexpected result: %v", err)
	}
	if len(fake.started) != 0 {
		t.Fatalf("started %v", fake.started)
	}
}

func TestInstallResultIsRecordedForTheClient(t *testing.T) {
	directory := t.TempDir()
	path := filepath.Join(directory, installFailureFile)
	failure := errors.New("start service: access denied")
	if err := recordInstallResult(directory, failure); err != failure {
		t.Fatalf("error changed: %v", err)
	}
	if data, err := os.ReadFile(path); err != nil || string(data) != failure.Error() {
		t.Fatalf("record %q, %v", data, err)
	}
	if err := recordInstallResult(directory, nil); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Lstat(path); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("a repaired install kept its failure record: %v", err)
	}
}
