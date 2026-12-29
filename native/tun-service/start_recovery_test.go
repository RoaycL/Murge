package main

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

const staleSession = "8a86eb80-621f-4a73-8249-1e4455df80de"

func startAfterReconcile(t *testing.T, manager *sessionManager) serviceResponse {
	t.Helper()
	manager.Handle(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "1", Operation: "reconcile"})
	start, err := decodeRequest(encodedStart(safeProfile))
	if err != nil {
		t.Fatal(err)
	}
	return manager.Handle(start)
}

type reusedPIDRuntime struct {
	fakeRuntime
	stops int
}

func (runtime *reusedPIDRuntime) Inspect(pid int) (bool, error) {
	if pid == 42 {
		return false, errOwnedPIDReused
	}
	return true, nil
}
func (runtime *reusedPIDRuntime) Stop(int) error { runtime.stops++; return nil }

func TestReusedPIDDoesNotBlockTheNextStart(t *testing.T) {
	runtime := &reusedPIDRuntime{fakeRuntime: fakeRuntime{nextPID: 99}}
	store := &memoryStore{owned: &ownedProcess{SessionID: staleSession, PID: 42}}
	if response := startAfterReconcile(t, newSessionManager(runtime, store)); response.Outcome != "running" || *response.PID != 99 {
		t.Fatalf("start after PID reuse: %+v", response)
	}
	if runtime.stops != 0 {
		t.Fatal("the unrelated process was touched")
	}
}

func TestCorruptOwnershipRecordDoesNotBlockStarts(t *testing.T) {
	for name, content := range map[string][]byte{
		"zero filled": make([]byte, 80), "empty": nil, "truncated": []byte(`{"sessionId":"8a`),
		"invalid": []byte(`{"sessionId":"x","pid":1}`),
	} {
		store := ownershipStoreFor(t.TempDir())
		if err := os.WriteFile(store.path, content, 0600); err != nil {
			t.Fatal(err)
		}
		if response := startAfterReconcile(t, newSessionManager(&fakeRuntime{nextPID: 7}, store)); response.Outcome != "running" {
			t.Fatalf("%s: %+v", name, response)
		}
	}
}

func TestCorruptRecordOfALiveCoreStaysFailClosed(t *testing.T) {
	store := ownershipStoreFor(t.TempDir())
	manager := newSessionManager(&fakeRuntime{nextPID: 7}, store)
	if response := startAfterReconcile(t, manager); response.Outcome != "running" {
		t.Fatalf("start: %+v", response)
	}
	if err := os.WriteFile(store.path, []byte("{"), 0600); err != nil {
		t.Fatal(err)
	}
	if response := startAfterReconcile(t, manager); response.Outcome != "conflict" {
		t.Fatalf("a second core must not start: %+v", response)
	}
}

func TestFailedProfileCleanupRetainsRetryMarker(t *testing.T) {
	dir := t.TempDir()
	store := ownershipStoreFor(dir)
	if err := store.Write(ownedProcess{SessionID: staleSession, PID: 42}); err != nil {
		t.Fatal(err)
	}
	// A non-empty directory makes deletion fail without OS-specific sharing locks.
	profile := filepath.Join(dir, "session.yaml")
	if err := os.Mkdir(profile, 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(profile, "locked"), nil, 0600); err != nil {
		t.Fatal(err)
	}
	if store.Clear() == nil {
		t.Fatal("profile deletion should fail")
	}
	if record, err := store.Read(); err != nil || record == nil || record.PID != 42 {
		t.Fatalf("lost cleanup marker: %+v %v", record, err)
	}
}

func TestStaleOwnership(t *testing.T) {
	record := &ownedProcess{SessionID: staleSession, PID: 42}
	is := func(ours bool, err error) func(int) (bool, error) {
		return func(int) (bool, error) { return ours, err }
	}
	for name, test := range map[string]struct {
		record  *ownedProcess
		readErr error
		check   func(int) (bool, error)
		stale   bool
	}{
		"core gone":        {record, nil, is(false, nil), true},
		"core still alive": {record, nil, is(true, nil), false},
		"cannot tell":      {record, nil, is(false, errors.New("denied")), false},
		"corrupt":          {nil, errOwnershipCorrupt, is(true, nil), true},
		"unreadable":       {nil, errors.New("sharing violation"), is(false, nil), false},
	} {
		if got := staleOwnership(test.record, test.readErr, test.check); got != test.stale {
			t.Errorf("%s: stale=%v", name, got)
		}
	}
}

type respawningOwner struct{ pid int }

func (owner *respawningOwner) Inspect([]int) ([]listenerOwner, error) {
	return []listenerOwner{{PID: owner.pid, Ports: []int{7890}}}, nil
}
func (owner *respawningOwner) Terminate(int) error { owner.pid++; return nil }

func TestRespawningPortOwnerReportsItsPorts(t *testing.T) {
	err := reclaimListenerPorts([]int{7890, 9090}, 1, &respawningOwner{pid: 5000})
	var blocked *listenerPortsBlockedError
	if !errors.As(err, &blocked) || len(blocked.Ports) != 1 || blocked.Ports[0] != 7890 {
		t.Fatalf("blocked ports: %v", err)
	}
	// The client parses this exact prefix (privileged_kernel.rs blocked_ports).
	if providerErrorCode(err) != "LISTENER_PORTS_IN_USE" || !strings.HasPrefix(err.Error(), "listener ports 7890 remain") {
		t.Fatalf("%s: %v", providerErrorCode(err), err)
	}
}

func TestRejectedRequestIsAnswered(t *testing.T) {
	data := encodedStart(strings.Replace(safeProfile, "allow-lan: false", "allow-lan: maybe", 1))
	_, err := decodeRequest(data)
	if err == nil {
		t.Fatal("the profile must be rejected")
	}
	response := rejectionResponse(data, "REQUEST_REJECTED", err)
	if response == nil || response.Outcome != "failed" || !strings.Contains(*response.ValidationMessage, "allow-lan") {
		t.Fatalf("rejection: %+v", response)
	}
	if rejectionResponse([]byte("garbage"), "REQUEST_REJECTED", err) != nil {
		t.Fatal("a request without an id cannot be answered")
	}
}

func TestFailedMRSSeedDoesNotStopTheStart(t *testing.T) {
	profile := "rule-providers:\n  a:\n    type: http\n    format: mrs\n    behavior: classical\n    path: ./rules/a.mrs\n"
	seeded, err := seedMissingProviderCaches(profile, t.TempDir(), func(string, string) error { return errors.New("conversion failed") })
	if err != nil || len(seeded) != 0 {
		t.Fatalf("seeded=%v err=%v", seeded, err)
	}
}
