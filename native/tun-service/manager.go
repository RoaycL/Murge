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
	shuttingDown    bool
	lastExit        error
	hideDiagnostics bool
	// forwarding keeps 网关模式 IPv4 forwarding; nil where the host has none.
	forwarding *forwardingKeeper
}

func newSessionManager(runtime processRuntime, store ownershipStore) *sessionManager {
	return &sessionManager{runtime: runtime, store: store}
}

func (manager *sessionManager) Handle(request serviceRequest) serviceResponse {
	response := serviceResponse{ProtocolVersion: protocolVersion, RequestID: request.RequestID}
	var err error
	hide := false
	// Downloads and validation can take minutes; neither owns the running child.
	switch request.Operation {
	case "install":
		manager.installMu.Lock()
		defer manager.installMu.Unlock()
		err = manager.runtime.Install(request.Version, request.ProxyPort)
		response.Outcome = "installed"
	case "validate":
		manager.validateMu.Lock()
		defer manager.validateMu.Unlock()
		err = manager.runtime.Validate(request.Profile, request.Version)
		response.Outcome = "valid"
	case "forwarding":
		err = manager.applyForwarding(request, &response)
	default:
		manager.mu.Lock()
		defer manager.mu.Unlock()
		err = manager.handleOwned(request, &response)
		hide = (request.hideDiagnostics || manager.hideDiagnostics) &&
			(request.Operation == "reconcile" || request.Operation == "status" || errors.Is(err, errOwnedProcessExited))
	}
	if err != nil {
		code := providerErrorCode(err)
		response.ErrorCode = &code
		// Only failed responses can carry a message. Conflicts and unconfirmed
		// stops retain the original owner for a later recovery request.
		if response.Outcome != "conflict" && response.Outcome != "stopping" {
			response.Outcome = "failed"
			if !hide {
				message := err.Error()
				if len(message) > 4096 {
					message = message[len(message)-4096:]
				}
				response.ValidationMessage = &message
			}
		}
	}
	return response
}

func (manager *sessionManager) handleOwned(request serviceRequest, response *serviceResponse) error {
	switch request.Operation {
	case "start":
		return manager.start(request, response)
	case "stop":
		return manager.stop(request, response)
	case "status":
		if monitor, ok := manager.runtime.(interface{ exited(int) bool }); ok &&
			manager.owned != nil && monitor.exited(manager.owned.PID) {
			return manager.reconcile(response)
		}
		return manager.status(response)
	case "reconcile":
		return manager.reconcile(response)
	case "provider-content":
		return manager.providerContent(request, response)
	case "core-output":
		return manager.coreOutput(request, response)
	default:
		return errors.New("operation is not allowlisted")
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
	if manager.shuttingDown {
		return errors.New("service is shutting down")
	}
	if manager.blocked {
		// One recovery attempt before refusing: a reconcile that can read the
		// store (and finds no record or a live match) clears the latch, so a
		// transient store error never wedges enable until service restart.
		probe := serviceResponse{}
		if err := manager.reconcile(&probe); err != nil || manager.blocked {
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
	manager.lastExit = nil
	manager.hideDiagnostics = request.hideDiagnostics
	pid, err := manager.runtime.Start(request.Profile, request.SessionID, request.Version)
	if err != nil {
		if errors.Is(err, errOwnedProcessExited) {
			manager.lastExit = err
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

// Accepted pipe requests can outlive the listener. Seal starts and stop the
// current child under one lock so a late start cannot survive shutdown.
func (manager *sessionManager) shutdown() error {
	manager.mu.Lock()
	defer manager.mu.Unlock()
	manager.shuttingDown = true
	defer manager.forwarding.ClearDevice()
	if manager.owned == nil {
		return nil
	}
	return manager.stop(serviceRequest{SessionID: manager.owned.SessionID}, &serviceResponse{})
}

func (manager *sessionManager) stop(request serviceRequest, response *serviceResponse) error {
	if manager.blocked || manager.conflict {
		manager.status(response)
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
	return manager.finishStop(response)
}

// A confirmed exit ends forwarding immediately. A locked record blocks the
// next start until reconcile retries cleanup; it cannot make a child live.
func (manager *sessionManager) finishStop(response *serviceResponse) error {
	manager.owned = nil
	manager.conflict = false
	manager.forwarding.ClearDevice()
	err := manager.store.Clear()
	manager.blocked = err != nil
	if err != nil {
		response.Outcome = "failed"
		return fmt.Errorf("clear stopped core ownership: %w", err)
	}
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

func (manager *sessionManager) status(response *serviceResponse) error {
	if manager.owned != nil {
		response.SessionID = &manager.owned.SessionID
		response.PID = &manager.owned.PID
	}
	switch {
	case manager.blocked || manager.conflict:
		response.Outcome = "conflict"
	case manager.owned == nil:
		response.Outcome = "stopped"
		// Keep the typed failure until replacement so later polls cannot
		// consume the only actionable child diagnostic.
		return manager.lastExit
	default:
		response.Outcome = "running"
	}
	return nil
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
		// A failed write followed by a failed emergency stop leaves only the
		// in-memory owner. The runtime still has to confirm that PID is gone.
		recorded = manager.owned
	}
	if recorded == nil {
		manager.blocked = false
		manager.conflict = false
		return manager.status(response)
	}
	if manager.owned != nil && *manager.owned != *recorded {
		// A different record cannot replace a possibly live owner.
		manager.conflict = true
		manager.status(response)
		return errOwnershipConflict
	}
	live, err := manager.runtime.Inspect(recorded.PID)
	if errors.Is(err, errOwnedPIDReused) {
		live, err = false, nil
	}
	if errors.Is(err, errOwnedProcessExited) {
		manager.lastExit = err
		clearErr := manager.finishStop(response)
		response.Outcome = "failed"
		return errors.Join(err, clearErr)
	}
	if err != nil {
		manager.owned = recorded
		manager.conflict = true
		manager.status(response)
		return fmt.Errorf("%w: %v", errOwnershipConflict, err)
	}
	if !live {
		return manager.finishStop(response)
	}
	manager.owned = recorded
	manager.blocked = false
	manager.conflict = false
	return manager.status(response)
}

// readStoreResilient reads the ownership store with a short bounded retry so a
// TRANSIENT filesystem error (antivirus scan, backup reader, page fault storm)
// does not latch the fail-closed `blocked` state and wedge the service until
// restart. A persistent failure still returns the error and latches exactly as
// before — fail-closed is preserved, only single-shot blips are absorbed.
func (manager *sessionManager) readStoreResilient() (*ownedProcess, error) {
	for attempt := 1; ; attempt++ {
		recorded, err := manager.store.Read()
		if err == nil || attempt == 3 {
			return recorded, err
		}
		time.Sleep(50 * time.Millisecond)
	}
}
