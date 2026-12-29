package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"strings"
	"sync"
	"testing"
	"time"
)

// Use an actual short-lived process so the last unterminated stderr line,
// os/exec's pipe drain, and exit status have to agree even after PID teardown.
func TestImmediateCoreExit(t *testing.T) {
	if os.Getenv("MURGE_TEST_EXIT_CHILD") == "1" {
		fmt.Fprintln(os.Stdout, "level=warning provider download failed https://example.invalid/private?token=never-print")
		fmt.Fprint(os.Stderr, "level=fatal parse config error: yaml: line 42: secret: never-print")
		os.Exit(23)
	}
	run := exitedCore(t)
	message := run.exit.Error()
	for _, field := range []string{"stdout: provider download failed", "stderr:", "line 42", fmt.Sprintf("pid=%d", run.pid), "exit code 23 (0x00000017)"} {
		if !strings.Contains(message, field) {
			t.Fatalf("missing %q: %s", field, message)
		}
	}
	if strings.Contains(message, "never-print") || strings.Contains(message, "example.invalid") {
		t.Fatalf("raw profile value in diagnostic: %s", message)
	}
}

func exitedCore(t *testing.T) *coreRun {
	t.Helper()
	cmd := exec.Command(os.Args[0], "-test.run=^TestImmediateCoreExit$")
	cmd.Env = append(os.Environ(), "MURGE_TEST_EXIT_CHILD=1")
	run := captureCore(cmd)
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	run.pid = cmd.Process.Pid
	go run.wait(cmd)
	select {
	case <-run.done:
	case <-time.After(10 * time.Second):
		_ = cmd.Process.Kill()
		t.Fatal("process wait did not finish")
	}
	if !run.finished() || !errors.Is(run.exitReason(), errOwnedProcessExited) {
		t.Fatalf("lost process exit: %v", run.exit)
	}
	return run
}

func TestCoreOutputBoundedUnderBusyStartup(t *testing.T) {
	run := captureCore(&exec.Cmd{})
	fmt.Fprint(&run.stdout, "level=error listen tcp 127.0.0.1:")
	fmt.Fprintln(&run.stdout, "9090: bind: forbidden")
	var writers sync.WaitGroup
	for _, stream := range []*coreStream{&run.stdout, &run.stderr} {
		writers.Go(func() {
			fmt.Fprintln(stream, "level=warning "+strings.Repeat("secret", 200000))
			for i := 0; i < 100; i++ {
				fmt.Fprintln(stream, "level=error provider timeout user:password@example.invalid")
				_ = run.output()
			}
		})
	}
	writers.Wait()
	summary := run.output()
	if len(summary) > 3500 || len(run.lines) > coreLogLines || cap(run.stdout.line) > coreLineBytes ||
		strings.Contains(summary, "password") || strings.Contains(summary, "secret") ||
		!strings.Contains(summary, "listen tcp :9090: bind: access denied") || !strings.Contains(summary, "provider timeout") {
		t.Fatalf("unexpected startup diagnostics: %s", summary)
	}
}

func TestCoreOutputRequiresMatchingSessionAndUser(t *testing.T) {
	start, _ := decodeRequest(encodedStart(safeProfile))
	req := serviceRequest{ProtocolVersion: protocolVersion, RequestID: "2", Operation: "core-output"}
	for _, id := range []string{"", "not-a-uuid"} {
		req.SessionID = id
		data, _ := json.Marshal(req)
		if _, err := decodeRequest(data); err == nil {
			t.Fatalf("accepted session %q", id)
		}
	}
	manager := newSessionManager(&fakeRuntime{nextPID: 90}, &memoryStore{})
	manager.Handle(start)
	for _, id := range []string{"", "08a80534-6d99-48de-bbdc-f350f4f90d34", start.SessionID} {
		req.SessionID = id
		req.hideDiagnostics = id == start.SessionID
		if got := manager.Handle(req); got.Outcome != "failed" || got.Content != nil {
			t.Fatalf("allowed unrelated caller: %+v", got)
		}
	}
	req.hideDiagnostics = false
	manager.conflict = true
	if got := manager.Handle(req); got.Content != nil {
		t.Fatal("unverified process returned diagnostics")
	}
}

func TestCoreExitIsPrivateAndReplacementDoesNotInheritIt(t *testing.T) {
	for _, foreign := range []bool{true, false} {
		start, _ := decodeRequest(encodedStart(safeProfile))
		start.hideDiagnostics = foreign
		runtime := &fakeRuntime{nextPID: 42, inspectErr: fmt.Errorf("%w: pid=42 exit code 23", errOwnedProcessExited)}
		manager := newSessionManager(runtime, &memoryStore{})
		manager.Handle(start)
		for _, op := range []string{"reconcile", "status"} {
			got := manager.Handle(serviceRequest{Operation: op, hideDiagnostics: true})
			if got.Outcome != "failed" || got.ValidationMessage != nil || got.ErrorCode == nil || *got.ErrorCode != "CHILD_EXITED" {
				t.Fatalf("%s leaked diagnostic or lost machine-readable code: %+v", op, got)
			}
		}
		got := manager.Handle(serviceRequest{Operation: "status"})
		if (got.ValidationMessage == nil) != foreign {
			t.Fatalf("wrong exit visibility for owner=%t: %+v", !foreign, got)
		}
		start.hideDiagnostics = false
		start.SessionID = "08a80534-6d99-48de-bbdc-f350f4f90d34"
		if manager.Handle(start).Outcome != "running" || manager.lastExit != nil {
			t.Fatal("stale exit diagnostic survived replacement")
		}
	}
}
