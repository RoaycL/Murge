package main

import (
	"errors"
	"fmt"
	"strings"
	"testing"
	"time"
)

// flakyStore fails its first N reads, then behaves. It models the transient
// filesystem errors (antivirus scan, backup reader) that must NOT latch the
// fail-closed `blocked` state permanently.
type flakyStore struct {
	failReads int
	record    *ownedProcess
	writes    int
	clears    int
	clearErr  error
}

func (store *flakyStore) Read() (*ownedProcess, error) {
	if store.failReads > 0 {
		store.failReads--
		return nil, errors.New("transient store read failure")
	}
	if store.record == nil {
		return nil, nil
	}
	copy := *store.record
	return &copy, nil
}

func (store *flakyStore) Write(owned ownedProcess) error {
	store.writes++
	store.record = &owned
	return nil
}

func (store *flakyStore) Clear() error {
	store.clears++
	if store.clearErr != nil {
		return store.clearErr
	}
	store.record = nil
	return nil
}

type flakyRuntime struct {
	started      int
	stopped      []int
	startErr     error
	stopErr      error
	inspectFn    func(pid int) (bool, error)
	installed    []string
	installGate  <-chan struct{}
	validateGate <-chan struct{}
}

func (runtime *flakyRuntime) Start(_ string, _ string, _ string) (int, error) {
	if runtime.startErr != nil {
		return 0, runtime.startErr
	}
	runtime.started++
	return 4200 + runtime.started, nil
}

func (runtime *flakyRuntime) Validate(_ string, _ string) error {
	if runtime.validateGate != nil {
		<-runtime.validateGate
	}
	return nil
}

func (runtime *flakyRuntime) Install(version string, _ int) error {
	if runtime.installGate != nil {
		<-runtime.installGate
	}
	runtime.installed = append(runtime.installed, version)
	return nil
}

func TestSlowInstallDoesNotBlockLifecycleStatus(t *testing.T) {
	gate := make(chan struct{})
	runtime := &flakyRuntime{installGate: gate}
	manager := newSessionManager(runtime, &flakyStore{})
	done := make(chan serviceResponse, 1)
	go func() {
		done <- manager.Handle(serviceRequest{Operation: "install", Version: "v1.19.29"})
	}()
	time.Sleep(10 * time.Millisecond)
	statusDone := make(chan serviceResponse, 1)
	go func() { statusDone <- manager.Handle(serviceRequest{Operation: "status"}) }()
	select {
	case response := <-statusDone:
		if response.Outcome != "stopped" {
			t.Fatalf("unexpected status during install: %+v", response)
		}
	case <-time.After(200 * time.Millisecond):
		t.Fatal("status was blocked behind version download")
	}
	close(gate)
	if response := <-done; response.Outcome != "installed" {
		t.Fatalf("install did not finish: %+v", response)
	}
}

func TestSlowValidationDoesNotBlockLifecycleStatus(t *testing.T) {
	gate := make(chan struct{})
	manager := newSessionManager(&flakyRuntime{validateGate: gate}, &flakyStore{})
	done := make(chan serviceResponse, 1)
	go func() { done <- manager.Handle(serviceRequest{Operation: "validate", Profile: safeProfile}) }()
	time.Sleep(10 * time.Millisecond)
	status := manager.Handle(serviceRequest{Operation: "status"})
	if status.Outcome != "stopped" {
		t.Fatalf("unexpected status during validation: %+v", status)
	}
	close(gate)
	if response := <-done; response.Outcome != "valid" {
		t.Fatalf("validation did not finish: %+v", response)
	}
}

func (runtime *flakyRuntime) ReadProvider(kind string, name string) (providerContent, error) {
	return providerContent{Text: kind + ": " + name, Format: "yaml", Source: "cache"}, nil
}

func (runtime *flakyRuntime) CoreOutput(int) string { return "" }

func TestInstallDelegatesToRuntimeAndReportsInstalled(t *testing.T) {
	runtime := &flakyRuntime{}
	manager := newSessionManager(runtime, &flakyStore{})
	response := manager.Handle(serviceRequest{Operation: "install", Version: "v1.19.29", ProxyPort: 7890})
	if response.Outcome != "installed" || len(runtime.installed) != 1 || runtime.installed[0] != "v1.19.29" {
		t.Fatalf("version install did not reach runtime: response=%+v installed=%v", response, runtime.installed)
	}
}

func TestValidateDelegatesToRuntimeAndReportsValid(t *testing.T) {
	runtime := &flakyRuntime{}
	manager := newSessionManager(runtime, &flakyStore{})
	response := manager.Handle(serviceRequest{Operation: "validate", Profile: safeProfile})
	if response.Outcome != "valid" || response.ErrorCode != nil {
		t.Fatalf("validation did not succeed: %+v", response)
	}
}

func (runtime *flakyRuntime) Stop(pid int) error {
	if runtime.stopErr != nil {
		return runtime.stopErr
	}
	runtime.stopped = append(runtime.stopped, pid)
	return nil
}

func (runtime *flakyRuntime) Inspect(pid int) (bool, error) {
	if runtime.inspectFn == nil {
		return false, nil
	}
	return runtime.inspectFn(pid)
}

func TestReconcileRetriesTransientStoreReadsBeforeLatchingBlocked(t *testing.T) {
	store := &flakyStore{failReads: 2}
	manager := newSessionManager(&flakyRuntime{}, store)
	response := serviceResponse{}
	if err := manager.reconcile(&response); err != nil {
		t.Fatalf("transient store errors must be retried, got: %v", err)
	}
	if response.Outcome != "stopped" {
		t.Fatalf("expected stopped, got %q", response.Outcome)
	}
	if manager.blocked {
		t.Fatal("a transient store error must not latch blocked")
	}
}

func TestReconcileStillLatchesBlockedOnPersistentStoreFailure(t *testing.T) {
	store := &flakyStore{failReads: 1_000_000}
	manager := newSessionManager(&flakyRuntime{}, store)
	response := serviceResponse{}
	if err := manager.reconcile(&response); err == nil {
		t.Fatal("a persistent store failure must still fail closed")
	}
	if !manager.blocked {
		t.Fatal("a persistent store failure must latch blocked")
	}
}

func TestReconcileClearsExitedChildAndReturnsItsDiagnostic(t *testing.T) {
	store := &flakyStore{record: &ownedProcess{SessionID: "session-1", PID: 4242}}
	runtime := &flakyRuntime{inspectFn: func(int) (bool, error) {
		return false, fmt.Errorf("%w: configuration rejected", errOwnedProcessExited)
	}}
	manager := newSessionManager(runtime, store)
	response := manager.Handle(serviceRequest{Operation: "reconcile"})
	if response.Outcome != "failed" || response.ValidationMessage == nil || !strings.Contains(*response.ValidationMessage, "configuration rejected") {
		t.Fatalf("exited child diagnostic was not returned: %+v", response)
	}
	if store.record != nil || manager.owned != nil || manager.conflict || manager.blocked {
		t.Fatalf("exited child ownership was not cleared: store=%+v manager=%+v", store.record, manager.owned)
	}
}

func TestExitedChildDiagnosticSurvivesLaterStatusAndReconcile(t *testing.T) {
	store := &flakyStore{record: &ownedProcess{SessionID: "session-1", PID: 4242}}
	runtime := &flakyRuntime{inspectFn: func(int) (bool, error) {
		return false, fmt.Errorf("%w: provider download failed", errOwnedProcessExited)
	}}
	manager := newSessionManager(runtime, store)
	first := manager.Handle(serviceRequest{Operation: "reconcile"})
	if first.ValidationMessage == nil || !strings.Contains(*first.ValidationMessage, "provider download failed") {
		t.Fatalf("first reconcile lost diagnostic: %+v", first)
	}
	for _, operation := range []string{"status", "reconcile", "status"} {
		response := manager.Handle(serviceRequest{Operation: operation})
		if response.Outcome != "failed" {
			t.Fatalf("%s returned protocol-incompatible outcome: %+v", operation, response)
		}
		if response.ValidationMessage == nil || !strings.Contains(*response.ValidationMessage, "provider download failed") {
			t.Fatalf("%s consumed diagnostic: %+v", operation, response)
		}
	}
}

func TestCoreGoneAlwaysReleasesForwarding(t *testing.T) {
	for _, cause := range []error{nil, errOwnedPIDReused, errOwnedProcessExited} {
		runtime := &flakyRuntime{inspectFn: func(int) (bool, error) { return false, cause }}
		store := &flakyStore{record: &ownedProcess{SessionID: "session-1", PID: 42}}
		manager := newSessionManager(runtime, store)
		host := newFakeForwardingHost(ethernet, tunCard)
		manager.forwarding = newForwardingKeeper(host)
		manager.forwarding.SetDevice(tunCard.Name, "core.exe")
		manager.forwarding.SetDesired(true)
		manager.Handle(serviceRequest{Operation: "reconcile"})
		manager.forwarding.Tick()
		if host.rule != "" || host.forwarding[ethernet.LUID] || host.forwarding[tunCard.LUID] {
			t.Errorf("exit %v left forwarding %v or rule %q", cause, host.forwarding, host.rule)
		}
	}
}

func TestStoppedCoreWithStoreCleanupFailureDoesNotReportRunning(t *testing.T) {
	store := &flakyStore{clearErr: errors.New("record locked")}
	manager := newSessionManager(&fakeRuntime{nextPID: 42}, store)
	start, _ := decodeRequest(encodedStart(safeProfile))
	manager.Handle(start)
	if got := manager.Handle(serviceRequest{Operation: "stop", SessionID: start.SessionID}); got.Outcome != "failed" ||
		got.ValidationMessage == nil || !strings.Contains(*got.ValidationMessage, "record locked") {
		t.Fatalf("cleanup failure not reported: %+v", got)
	}
	if got := manager.Handle(serviceRequest{Operation: "status"}); got.Outcome == "running" {
		t.Fatalf("reported a stopped process as running: %+v", got)
	}
	store.clearErr = nil
	if got := manager.Handle(serviceRequest{Operation: "reconcile"}); got.Outcome != "stopped" || store.record != nil {
		t.Fatalf("cleanup was not retried: %+v", got)
	}
}

func TestShutdownRacingAcceptedStartLeavesNoChild(t *testing.T) {
	start, _ := decodeRequest(encodedStart(safeProfile))
	runtime := &fakeRuntime{nextPID: 42}
	store := &memoryStore{}
	manager := newSessionManager(runtime, store)
	gate := make(chan struct{})
	result := make(chan serviceResponse, 1)
	go func() {
		<-gate
		result <- manager.Handle(start)
	}()
	close(gate)
	if err := manager.shutdown(); err != nil {
		t.Fatal(err)
	}
	<-result
	if runtime.live || store.owned != nil {
		t.Fatal("an accepted start outlived shutdown")
	}
	if got := manager.Handle(start); got.Outcome != "failed" || runtime.live {
		t.Fatalf("late start succeeded: %+v", got)
	}
}

func TestRecordReplacementCannotDisplaceLiveChild(t *testing.T) {
	start, _ := decodeRequest(encodedStart(safeProfile))
	store := &memoryStore{}
	manager := newSessionManager(&fakeRuntime{nextPID: 42}, store)
	manager.Handle(start)
	original := store.owned
	store.owned = &ownedProcess{SessionID: "other", PID: 43}
	if got := manager.Handle(serviceRequest{Operation: "reconcile"}); got.Outcome != "conflict" ||
		got.PID == nil || *got.PID != 42 {
		t.Fatalf("lost the actual child: %+v", got)
	}
	store.owned = original
	if got := manager.Handle(serviceRequest{Operation: "reconcile"}); got.Outcome != "running" {
		t.Fatalf("corrected record stayed blocked: %+v", got)
	}
}

func TestStartAttemptsRecoveryBeforeRefusingWhileBlocked(t *testing.T) {
	store := &flakyStore{failReads: 1_000_000}
	runtime := &flakyRuntime{}
	manager := newSessionManager(runtime, store)
	// Latch blocked with a failing reconcile.
	latchResponse := serviceResponse{}
	_ = manager.reconcile(&latchResponse)
	if !manager.blocked {
		t.Fatal("precondition: blocked latched")
	}
	// The store recovers (empty record): the next start clears the latch and
	// proceeds instead of wedging until service restart.
	store.failReads = 0
	startResponse := serviceResponse{}
	if err := manager.start(serviceRequest{Profile: safeProfile, SessionID: "s-1"}, &startResponse); err != nil {
		t.Fatalf("start must recover through reconcile when the store is readable again: %v", err)
	}
	if startResponse.Outcome != "running" {
		t.Fatalf("expected running, got %q", startResponse.Outcome)
	}
	if manager.blocked {
		t.Fatal("a successful reconcile must clear the blocked latch")
	}
}

func TestStartStillRefusesWhileStoreRemainsBroken(t *testing.T) {
	store := &flakyStore{failReads: 1_000_000}
	manager := newSessionManager(&flakyRuntime{}, store)
	latchResponse := serviceResponse{}
	_ = manager.reconcile(&latchResponse)
	startResponse := serviceResponse{}
	if err := manager.start(serviceRequest{Profile: safeProfile, SessionID: "s-1"}, &startResponse); err == nil {
		t.Fatal("start must refuse while the store is still unreadable")
	}
	if startResponse.Outcome != "conflict" {
		t.Fatalf("expected conflict, got %q", startResponse.Outcome)
	}
	if manager.startedOwned() {
		t.Fatal("no child may start while recovery is blocked")
	}
}

func (manager *sessionManager) startedOwned() bool {
	return manager.owned != nil
}

func TestSimultaneousStartsOwnExactlyOneChild(t *testing.T) {
	const callers = 24
	runtime := &flakyRuntime{}
	store := &flakyStore{}
	manager := newSessionManager(runtime, store)
	ready := make(chan struct{}, callers)
	start := make(chan struct{})
	results := make(chan serviceResponse, callers)
	for i := range callers {
		go func() {
			ready <- struct{}{}
			<-start
			results <- manager.Handle(serviceRequest{
				Operation: "start",
				SessionID: fmt.Sprintf("session-%d", i),
				Profile:   safeProfile,
			})
		}()
	}
	for range callers {
		<-ready
	}
	close(start)

	var running *serviceResponse
	responses := make([]serviceResponse, 0, callers)
	timeout := time.After(5 * time.Second)
	for range callers {
		select {
		case response := <-results:
			responses = append(responses, response)
			if response.Outcome == "running" {
				if running != nil {
					t.Fatalf("second start reported success: %+v", response)
				}
				running = &response
			}
		case <-timeout:
			t.Fatal("concurrent starts did not all return")
		}
	}
	if running == nil || running.PID == nil || running.SessionID == nil ||
		runtime.started != 1 || store.writes != 1 || store.record == nil ||
		store.record.PID != *running.PID || store.record.SessionID != *running.SessionID {
		t.Fatalf("expected one child and matching ownership, got response=%+v starts=%d writes=%d record=%+v",
			running, runtime.started, store.writes, store.record)
	}
	for _, response := range responses {
		if response.Outcome == "running" {
			continue
		}
		if response.Outcome != "conflict" || response.ErrorCode == nil ||
			response.PID == nil || *response.PID != *running.PID ||
			response.SessionID == nil || *response.SessionID != *running.SessionID {
			t.Fatalf("losing start must identify the owned child and report a conflict: %+v", response)
		}
	}
}
