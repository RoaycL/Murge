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
	return replaceService(fake.replacement())
}

func (fake *fakeInstall) replacement() serviceReplacement {
	return serviceReplacement{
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
	}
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

func TestUpgradeCannotOverwriteAnExistingBackup(t *testing.T) {
	for _, kind := range []string{"file", "nonempty directory"} {
		t.Run(kind, func(t *testing.T) {
			fake := newFakeInstall(t, true)
			saved := fake.executable + ".previous"
			if kind == "nonempty directory" {
				if err := os.Mkdir(saved, 0700); err != nil {
					t.Fatal(err)
				}
				saved = filepath.Join(saved, "keep")
			}
			if err := os.WriteFile(saved, []byte("earlier"), 0600); err != nil {
				t.Fatal(err)
			}
			fake.brokenNew = true
			replacement := fake.replacement()
			if kind == "nonempty directory" {
				replacement.Install = func() error {
					t.Fatal("attempted to replace the service without a backup")
					return nil
				}
			}
			if err := replaceService(replacement); err == nil {
				t.Fatal("failed upgrade was not reported")
			}
			if strings.Join(fake.started, ",") != "old" {
				t.Fatalf("started %v, want the previous service", fake.started)
			}
			if data, err := os.ReadFile(saved); err != nil || string(data) != "earlier" {
				t.Fatalf("existing backup changed: %q, %v", data, err)
			}
		})
	}
}

func TestFailedRestorePreservesTheBackup(t *testing.T) {
	fake := newFakeInstall(t, true)
	replacement := fake.replacement()
	crash := errors.New("new service crashed")
	replacement.Start = func() error {
		// Block the rollback rename on every platform, even as administrator.
		if err := os.Remove(fake.executable); err != nil {
			t.Fatal(err)
		}
		if err := os.Mkdir(fake.executable, 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(fake.executable, "keep"), nil, 0600); err != nil {
			t.Fatal(err)
		}
		return crash
	}
	if err := replaceService(replacement); !errors.Is(err, crash) || !strings.Contains(err.Error(), "restore") {
		t.Fatalf("want both startup and restore errors, got %v", err)
	}
	if data, err := os.ReadFile(fake.executable + ".previous"); err != nil || string(data) != "old" {
		t.Fatalf("lost previous service after failed restore: %q, %v", data, err)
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
	if err := recordInstallResult(directory, failure); !errors.Is(err, failure) || !errors.Is(err, errInstallRecorded) {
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

func TestConcurrentWritesPublishOnlyCompleteRecords(t *testing.T) {
	path := filepath.Join(t.TempDir(), installFailureFile)
	start, done := make(chan struct{}), make(chan error, 8)
	for i := range cap(done) {
		go func() {
			record := strings.Repeat(string(rune('A'+i)), 65536)
			<-start
			done <- writePrivateFile(path, []byte(record))
		}()
	}
	close(start)
	for range cap(done) {
		if err := <-done; err != nil {
			t.Error(err)
		}
	}
	data, err := os.ReadFile(path)
	if err != nil || len(data) != 65536 || string(data) != strings.Repeat(string(data[0]), len(data)) {
		t.Fatalf("partial record: length=%d err=%v", len(data), err)
	}
}

func TestInstallFailureNotRecordedWhenWriteFails(t *testing.T) {
	dir := t.TempDir()
	if err := os.Mkdir(filepath.Join(dir, installFailureFile), 0700); err != nil {
		t.Fatal(err)
	}
	cause := errors.New("service stopped")
	err := recordInstallResult(dir, cause)
	if !errors.Is(err, cause) || errors.Is(err, errInstallRecorded) || !strings.Contains(err.Error(), "record install failure") {
		t.Fatalf("lost cause or claimed to record an unwritten error: %v", err)
	}
	fake := newFakeInstall(t, true)
	fake.brokenNew = true
	err = recordInstallResult(dir, fake.run())
	if installerExitCode(err) != 13 || errors.Is(err, errInstallRecorded) || strings.Join(fake.started, ",") != "old" {
		t.Fatalf("lost confirmed rollback when the record could not be written: %v", err)
	}
}

func TestInstallerReportsPreviousServiceOnlyAfterConfirmedRestart(t *testing.T) {
	for _, tc := range []struct {
		name                  string
		failStop, failRestart bool
		exit                  int
	}{
		{"restored", false, false, 12},
		{"still starting", true, false, 10},
		{"old service also fails", false, true, 10},
	} {
		t.Run(tc.name, func(t *testing.T) {
			fake := newFakeInstall(t, true)
			r := fake.replacement()
			stops, starts := 0, 0
			r.Stop = func() (bool, error) {
				stops++
				if stops == 2 && tc.failStop {
					return true, errors.New("stop timed out")
				}
				return true, nil
			}
			crash := errors.New("new start timed out")
			r.Start = func() error {
				starts++
				if starts == 1 {
					return crash
				}
				if tc.failRestart {
					return errors.New("old image failed to start")
				}
				return fake.replacement().Start()
			}
			err := recordInstallResult(t.TempDir(), replaceService(r))
			if !errors.Is(err, crash) || installerExitCode(err) != tc.exit || stops != 2 {
				t.Fatalf("stops=%d, exit=%d, error=%v", stops, installerExitCode(err), err)
			}
			if tc.failStop {
				data, err := os.ReadFile(r.Executable + ".previous")
				if starts != 1 || err != nil || string(data) != "old" {
					t.Fatalf("unconfirmed stop must leave the backup intact: starts=%d, err=%v", starts, err)
				}
			} else if !tc.failRestart && strings.Join(fake.started, ",") != "old" {
				t.Fatalf("incorrect restart: %v", fake.started)
			}
		})
	}
}
