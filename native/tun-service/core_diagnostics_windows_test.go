//go:build windows

package main

import (
	"errors"
	"strings"
	"testing"

	"golang.org/x/sys/windows"
)

func TestInspectKeepsExitAfterProcessHandleClosed(t *testing.T) {
	run := exitedCore(t)
	runtime := windowsRuntime{child: run}
	live, err := runtime.Inspect(run.pid)
	if live || !errors.Is(err, errOwnedProcessExited) || !strings.Contains(err.Error(), "exit code 23") {
		t.Fatalf("lost reaped process: live=%t err=%v", live, err)
	}
	owned := &ownedProcess{SessionID: "session", PID: run.pid}
	manager := newSessionManager(&runtime, &memoryStore{owned: owned})
	manager.owned = owned
	got := manager.Handle(serviceRequest{Operation: "status"})
	if got.ErrorCode == nil || *got.ErrorCode != "CHILD_EXITED" || got.ValidationMessage == nil || !strings.Contains(*got.ValidationMessage, "exit code 23") {
		t.Fatalf("status still reports dead process: %+v", got)
	}
}

func TestDiagnosticOwnerMatchesProcessToken(t *testing.T) {
	user, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		t.Fatal(err)
	}
	if !isDiagnosticOwner(windows.CurrentProcess(), user.User.Sid.String()) || isDiagnosticOwner(windows.CurrentProcess(), "S-1-0-0") {
		t.Fatal("diagnostic owner must match the verified process token")
	}
}
