package main

import (
	"errors"
	"fmt"
	"sync"
	"time"
)

var (
	errOwnedProcessExited = errors.New("owned mihomo process exited")
	// errOwnedPIDReused: the recorded PID now belongs to an unrelated program,
	// so the recorded core is gone (power loss or a crash, then PID reuse).
	errOwnedPIDReused = errors.New("owned PID was reused by another program")
	// errOwnershipCorrupt: the record exists but cannot be parsed.
	errOwnershipCorrupt = errors.New("ownership record is corrupt")
)

type ownedProcess struct {
	SessionID string `json:"sessionId"`
	PID       int    `json:"pid"`
}

type processRuntime interface {
	Start(profile string, sessionID string, version string) (int, error)
	Validate(profile string, version string) error
	Install(version string, proxyPort int) error
	Stop(pid int) error
	Inspect(pid int) (bool, error)
	ReadProvider(kind string, name string) (providerContent, error)
	// CoreOutput is the captured stdout/stderr tail of a live owned core.
	CoreOutput(pid int) string
}

type ownershipStore interface {
	Read() (*ownedProcess, error)
	Write(ownedProcess) error
	Clear() error
}

type sessionManager struct {
	mu              sync.Mutex
	installMu       sync.Mutex
	validateMu      sync.Mutex
	runtime         processRuntime
	store           ownershipStore
	owned           *ownedProcess
	conflict        bool
	blocked         bool
	lastExit        string
	hideDiagnostics bool
	// forwarding keeps 网关模式 IPv4 forwarding; nil where the host has none.
	forwarding *forwardingKeeper
}

func newSessionManager(runtime processRuntime, store ownershipStore) *sessionManager {
	return &sessionManager{runtime: runtime, store: store}
}

func (manager *sessionManager) Handle(request serviceRequest) serviceResponse {
	// Version downloads can legitimately take minutes. They do not read or
	// mutate process ownership, so never hold the lifecycle mutex while waiting
	// on the network; status/stop/provider calls must remain responsive.
	if request.Operation == "install" {
		manager.installMu.Lock()
		defer manager.installMu.Unlock()
		response := serviceResponse{ProtocolVersion: protocolVersion, RequestID: request.RequestID}
		err := manager.install(request, &response)
		manager.applyError(request, err, &response)
		return response
	}
	if request.Operation == "forwarding" {
		response := serviceResponse{ProtocolVersion: protocolVersion, RequestID: request.RequestID}
		err := manager.applyForwarding(request, &response)
		manager.applyError(request, err, &response)
		return response
	}
	if request.Operation == "validate" {
		manager.validateMu.Lock()
		defer manager.validateMu.Unlock()
		response := serviceResponse{ProtocolVersion: protocolVersion, RequestID: request.RequestID}
		err := manager.validate(request, &response)
		manager.applyError(request, err, &response)
		return response
	}
	manager.mu.Lock()
	defer manager.mu.Unlock()
	response := serviceResponse{ProtocolVersion: protocolVersion, RequestID: request.RequestID}
	var err error
	switch request.Operation {
	case "start":
		err = manager.start(request, &response)
	case "stop":
		err = manager.stop(request, &response)
	case "status":
		// A completed Wait is definitive even if no liveness poll ran yet.
		// A live child still takes the ordinary in-memory status path.
		if monitor, ok := manager.runtime.(interface{ exited(int) bool }); ok &&
			manager.owned != nil && monitor.exited(manager.owned.PID) {
			err = manager.reconcile(&response)
		} else {
			manager.status(&response)
		}
	case "reconcile":
		err = manager.reconcile(&response)
	case "provider-content":
		err = manager.providerContent(request, &response)
	case "core-output":
		err = manager.coreOutput(request, &response)
	default:
		err = errors.New("operation is not allowlisted")
	}
	manager.applyError(request, err, &response)
	if (request.hideDiagnostics || manager.hideDiagnostics) && (request.Operation == "reconcile" ||
		request.Operation == "status" || errors.Is(err, errOwnedProcessExited)) {
		response.ValidationMessage = nil
	}
	return response
}

func (manager *sessionManager) applyError(request serviceRequest, err error, response *serviceResponse) {
	if err != nil {
		code := providerErrorCode(err)
		response.ErrorCode = &code
		if response.Outcome == "" {
			response.Outcome = "failed"
		}
		if response.Outcome == "failed" {
			message := err.Error()
			if len(message) > 4096 {
				message = message[len(message)-4096:]
			}
			response.ValidationMessage = &message
		}
	}
}

// applyForwarding does not take the lifecycle mutex: the keeper has its own,
// and switching forwarding never touches process ownership.
func (manager *sessionManager) applyForwarding(request serviceRequest, response *serviceResponse) error {
	if manager.forwarding == nil {
		response.Outcome = "failed"
		return errors.New("forwarding is unsupported on this host")
	}
	var status forwardingStatus
	switch request.Forwarding {
	case "enable":
		status = manager.forwarding.SetDesired(true)
	case "disable":
		status = manager.forwarding.SetDesired(false)
	case "lan-proxy-on":
		status = manager.forwarding.SetLANProxy(true)
	case "lan-proxy-off":
		status = manager.forwarding.SetLANProxy(false)
	default:
		status = manager.forwarding.Status()
	}
	content := encodeForwardingStatus(status)
	format := "json"
	response.Outcome = "forwarding"
	response.Content = &content
	response.ContentFormat = &format
	return nil
}

func (manager *sessionManager) validate(request serviceRequest, response *serviceResponse) error {
	if err := manager.runtime.Validate(request.Profile, request.Version); err != nil {
		response.Outcome = "failed"
		return err
	}
	response.Outcome = "valid"
	return nil
}

func (manager *sessionManager) providerContent(request serviceRequest, response *serviceResponse) error {
	content, err := manager.runtime.ReadProvider(request.ProviderKind, request.ProviderName)
	if err != nil {
		response.Outcome = "failed"
		return err
	}
	response.Outcome = "content"
	response.Content = &content.Text
	response.ContentFormat = &content.Format
	response.ContentSource = &content.Source
	return nil
}

func (manager *sessionManager) start(request serviceRequest, response *serviceResponse) error {
	if manager.blocked {
		// One recovery attempt before refusing: a reconcile that can read the
		// store (and finds no record or a live match) clears the latch, so a
		// transient store error never wedges enable until service restart.
		probe := serviceResponse{}
		if err := manager.reconcile(&probe); err != nil {
			response.Outcome = "conflict"
			return errors.New("service recovery is blocked")
		}
		if manager.blocked {
			response.Outcome = "conflict"
			return errors.New("service recovery is blocked")
		}
	}
	if manager.owned != nil {
		response.Outcome = "conflict"
		response.SessionID = &manager.owned.SessionID
		response.PID = &manager.owned.PID
		return errors.New("a child is already owned")
	}
	manager.lastExit = ""
	manager.hideDiagnostics = request.hideDiagnostics
	pid, err := manager.runtime.Start(request.Profile, request.SessionID, request.Version)
	if err != nil {
		if errors.Is(err, errOwnedProcessExited) {
			manager.lastExit = err.Error()
		}
		response.Outcome = "failed"
		return err
	}
	owned := ownedProcess{SessionID: request.SessionID, PID: pid}
	if err := manager.store.Write(owned); err != nil {
		if stopErr := manager.runtime.Stop(pid); stopErr != nil {
			manager.owned = &owned
			response.Outcome = "stopping"
			response.SessionID = &owned.SessionID
			response.PID = &owned.PID
			return fmt.Errorf("persist ownership: %v; emergency stop: %w", err, stopErr)
		}
		response.Outcome = "failed"
		return fmt.Errorf("persist ownership: %w", err)
	}
	manager.owned = &owned
	program := ""
	if core, ok := manager.runtime.(interface{ CorePath() string }); ok {
		program = core.CorePath()
	}
	manager.forwarding.SetDevice(tunDeviceFromProfile(request.Profile), program)
	response.Outcome = "running"
	response.SessionID = &owned.SessionID
	response.PID = &owned.PID
	return nil
}

func (manager *sessionManager) install(request serviceRequest, response *serviceResponse) error {
	if err := manager.runtime.Install(request.Version, request.ProxyPort); err != nil {
		response.Outcome = "failed"
		return err
	}
	response.Outcome = "installed"
	return nil
}

func (manager *sessionManager) stop(request serviceRequest, response *serviceResponse) error {
	if manager.blocked || manager.conflict {
		response.Outcome = "conflict"
		if manager.owned != nil {
			response.SessionID = &manager.owned.SessionID
			response.PID = &manager.owned.PID
		}
		return errors.New("refusing to stop an unverified process")
	}
	if manager.owned == nil {
		response.Outcome = "stopped"
		return nil
	}
	if request.SessionID != manager.owned.SessionID {
		response.Outcome = "conflict"
		response.SessionID = &manager.owned.SessionID
		response.PID = &manager.owned.PID
		return errors.New("session ownership mismatch")
	}
	if err := manager.runtime.Stop(manager.owned.PID); err != nil {
		response.Outcome = "stopping"
		response.SessionID = &manager.owned.SessionID
		response.PID = &manager.owned.PID
		return err
	}
	if err := manager.store.Clear(); err != nil {
		response.Outcome = "failed"
		return err
	}
	manager.owned = nil
	manager.forwarding.ClearDevice()
	response.Outcome = "stopped"
	return nil
}

// coreOutput returns the live owned core's recent stdout/stderr. mihomo keeps
// running when its controller or a listener fails to bind and only logs the
// reason, so a client whose controller never answers needs this to tell the
// user why instead of a bare "controller unreachable".
func (manager *sessionManager) coreOutput(request serviceRequest, response *serviceResponse) error {
	if manager.owned == nil {
		response.Outcome = "failed"
		return errors.New("no owned mihomo process")
	}
	if manager.blocked || manager.conflict || manager.hideDiagnostics || request.hideDiagnostics ||
		request.SessionID == "" || request.SessionID != manager.owned.SessionID {
		return errors.New("core diagnostics require the verified owner and current session")
	}
	text := manager.runtime.CoreOutput(manager.owned.PID)
	format, source := "text", "inline"
	response.Outcome = "content"
	response.Content = &text
	response.ContentFormat = &format
	response.ContentSource = &source
	return nil
}

func (manager *sessionManager) status(response *serviceResponse) {
	if manager.blocked || manager.conflict {
		response.Outcome = "conflict"
		if manager.owned != nil {
			response.SessionID = &manager.owned.SessionID
			response.PID = &manager.owned.PID
		}
		return
	}
	if manager.owned == nil {
		response.Outcome = "stopped"
		manager.attachLastExit(response)
		return
	}
	response.Outcome = "running"
	response.SessionID = &manager.owned.SessionID
	response.PID = &manager.owned.PID
}

func (manager *sessionManager) reconcile(response *serviceResponse) error {
	recorded, err := manager.readStoreResilient()
	if errors.Is(err, errOwnershipCorrupt) && manager.owned == nil {
		// This run started no core, and a previous run's core died with that
		// service (kill-on-close job object). The record names nothing that
		// could be adopted, so it must not block every later start.
		recorded, err = nil, manager.store.Clear()
	}
	if err != nil {
		manager.blocked = true
		response.Outcome = "failed"
		return err
	}
	if recorded == nil {
		manager.owned = nil
		manager.blocked = false
		manager.conflict = false
		response.Outcome = "stopped"
		manager.attachLastExit(response)
		return nil
	}
	if manager.owned != nil && *manager.owned != *recorded {
		// A corrected or replaced record cannot inherit the previous capture,
		// even if the OS has reused the PID.
		manager.hideDiagnostics = true
	}
	live, err := manager.runtime.Inspect(recorded.PID)
	if errors.Is(err, errOwnedPIDReused) {
		live, err = false, nil
	}
	if err != nil {
		if errors.Is(err, errOwnedProcessExited) {
			if clearErr := manager.store.Clear(); clearErr != nil {
				response.Outcome = "failed"
				return fmt.Errorf("%v; clear exited process ownership: %w", err, clearErr)
			}
			manager.owned = nil
			manager.blocked = false
			manager.conflict = false
			manager.lastExit = err.Error()
			response.Outcome = "failed"
			return err
		}
		manager.owned = recorded
		manager.conflict = true
		response.Outcome = "conflict"
		response.SessionID = &recorded.SessionID
		response.PID = &recorded.PID
		return fmt.Errorf("%w: %v", errOwnershipConflict, err)
	}
	if !live {
		if err := manager.store.Clear(); err != nil {
			response.Outcome = "failed"
			return err
		}
		manager.owned = nil
		manager.blocked = false
		manager.conflict = false
		response.Outcome = "stopped"
		return nil
	}
	manager.owned = recorded
	manager.blocked = false
	manager.conflict = false
	response.Outcome = "running"
	response.SessionID = &recorded.SessionID
	response.PID = &recorded.PID
	return nil
}

func (manager *sessionManager) attachLastExit(response *serviceResponse) {
	if manager.lastExit == "" {
		return
	}
	// The wire protocol permits validationMessage only on failed responses.
	// Keep reporting the last child failure until a replacement starts so a
	// later liveness poll cannot erase the only actionable mihomo diagnostic.
	response.Outcome = "failed"
	message := manager.lastExit
	if len(message) > 4096 {
		message = message[len(message)-4096:]
	}
	response.ValidationMessage = &message
	code := "CHILD_EXITED"
	response.ErrorCode = &code
}

// readStoreResilient reads the ownership store with a short bounded retry so a
// TRANSIENT filesystem error (antivirus scan, backup reader, page fault storm)
// does not latch the fail-closed `blocked` state and wedge the service until
// restart. A persistent failure still returns the error and latches exactly as
// before — fail-closed is preserved, only single-shot blips are absorbed.
func (manager *sessionManager) readStoreResilient() (*ownedProcess, error) {
	const attempts = 3
	var lastErr error
	for attempt := 0; attempt < attempts; attempt++ {
		recorded, err := manager.store.Read()
		if err == nil {
			return recorded, nil
		}
		lastErr = err
		time.Sleep(50 * time.Millisecond)
	}
	return nil, lastErr
}
