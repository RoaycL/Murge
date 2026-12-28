//go:build windows

package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"github.com/Microsoft/go-winio"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/eventlog"
)

type windowsService struct {
	config    serviceConfig
	manager   *sessionManager
	listener  net.Listener
	closeOnce sync.Once
	stopTicks chan struct{}
}

func main() {
	executable, err := os.Executable()
	if err != nil {
		panic(err)
	}
	bootstrapDirectory := filepath.Dir(executable)
	if len(os.Args) == 2 && isInstallerOperation(os.Args[1]) {
		if err := runInstallerCommand(os.Args[1], bootstrapDirectory); err != nil {
			// The installer captures stderr and presents this contextual error to
			// the user. A panic only produced Go's generic exit code 2 in NSIS and
			// hid the actual failing Windows operation.
			_, _ = fmt.Fprintf(os.Stderr, "%s failed: %v\n", os.Args[1], err)
			os.Exit(installerExitCode(err))
		}
		return
	}
	configPath := filepath.Join(bootstrapDirectory, "service-config.json")
	config, err := loadServiceConfig(configPath)
	if err != nil {
		panic(err)
	}
	isService, err := svc.IsWindowsService()
	if err != nil {
		panic(err)
	}
	service := &windowsService{config: config}
	if isService {
		if err := svc.Run(config.ServiceName, service); err != nil {
			panic(err)
		}
		return
	}
	if len(os.Args) != 2 || os.Args[1] != "--console" {
		panic("refusing interactive execution without --console")
	}
	if err := service.runConsole(); err != nil {
		panic(err)
	}
}

// isInstallerOperation names the elevated commands the NSIS hooks run.
func isInstallerOperation(argument string) bool {
	switch argument {
	case "--install", "--uninstall", "--session-user-sid", "--restore-client-proxy":
		return true
	}
	return false
}

func (service *windowsService) initialize() error {
	clientDigest, err := hashFile(service.config.AllowedClientPath)
	if err != nil || clientDigest != service.config.AllowedClientSHA256 {
		return errors.New("installed GUI integrity check failed")
	}
	runtime, err := newWindowsRuntime(service.config)
	if err != nil {
		return err
	}
	service.manager = newSessionManager(runtime, ownershipStoreFor(service.config.StateDirectory))
	forwardingHost := &windowsForwardingHost{ruleName: service.config.ServiceName + " LAN gateway"}
	// A crash may have left the previous run's rule behind.
	_ = forwardingHost.RemoveInbound()
	service.manager.forwarding = newForwardingKeeper(forwardingHost)
	service.stopTicks = make(chan struct{})
	go service.manager.forwarding.Run(service.stopTicks)
	service.manager.Handle(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "1", Operation: "reconcile"})
	pipePath := `\\.\pipe\` + service.config.PipeName
	listener, err := winio.ListenPipe(pipePath, &winio.PipeConfig{
		SecurityDescriptor: fmt.Sprintf("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;%s)", service.config.AllowedSID),
		MessageMode:        false,
		// The pipe is a byte stream, so its kernel buffer does not need to match
		// the bounded application-level profile limit. Keep nonpaged-pool usage
		// modest while decodeRequest enforces the complete request size.
		InputBufferSize:  64 * 1024,
		OutputBufferSize: 4096,
	})
	if err != nil {
		return err
	}
	service.listener = listener
	return nil
}

func (service *windowsService) Execute(_ []string, requests <-chan svc.ChangeRequest, status chan<- svc.Status) (bool, uint32) {
	status <- svc.Status{State: svc.StartPending}
	if err := service.initialize(); err != nil {
		// The only trace of a service that cannot start: the Windows
		// Application log, readable without administrator rights.
		if log, logErr := eventlog.Open(service.config.ServiceName); logErr == nil {
			_ = log.Error(1, "service startup failed: "+err.Error())
			_ = log.Close()
		}
		return true, 1
	}
	go service.serve()
	status <- svc.Status{State: svc.Running, Accepts: svc.AcceptStop | svc.AcceptShutdown}
	for request := range requests {
		switch request.Cmd {
		case svc.Interrogate:
			status <- request.CurrentStatus
		case svc.Stop, svc.Shutdown:
			status <- svc.Status{State: svc.StopPending}
			service.shutdown()
			status <- svc.Status{State: svc.Stopped}
			return false, 0
		}
	}
	service.shutdown()
	return false, 0
}

func (service *windowsService) runConsole() error {
	if err := service.initialize(); err != nil {
		return err
	}
	defer service.shutdown()
	service.serve()
	return nil
}

func (service *windowsService) serve() {
	for {
		connection, err := service.listener.Accept()
		if err != nil {
			return
		}
		go service.handleConnection(connection)
	}
}

func (service *windowsService) handleConnection(connection net.Conn) {
	defer connection.Close()
	// A connected client must not retain a service goroutine forever by sending
	// a partial request or by refusing the response.
	_ = connection.SetReadDeadline(time.Now().Add(15 * time.Second))
	diagnosticOwner, err := service.verifyClient(connection)
	if err != nil {
		// Only a routine-sized request is read from an unverified client, and
		// nothing in it is executed: it just learns why it was refused.
		data, readErr := bufio.NewReader(io.LimitReader(connection, maxRejectedRequestBytes)).ReadBytes('\n')
		if readErr == nil {
			respond(connection, rejectionResponse(data, "CLIENT_REJECTED", err))
		}
		return
	}
	// ReadBytes grows only for the uncommon large profile request. Routine
	// status/reconcile calls keep a small buffer instead of allocating the full
	// request limit every five seconds.
	reader := bufio.NewReaderSize(io.LimitReader(connection, maxRequestBytes+1), 64*1024)
	data, err := reader.ReadBytes('\n')
	if err != nil || len(data) == 0 || len(data) > maxRequestBytes {
		return
	}
	request, err := decodeRequest(data[:len(data)-1])
	if err != nil {
		respond(connection, rejectionResponse(data, "REQUEST_REJECTED", err))
		return
	}
	request.hideDiagnostics = !diagnosticOwner
	response := service.manager.Handle(request)
	respond(connection, &response)
}

// maxRejectedRequestBytes covers every request without a profile.
const maxRejectedRequestBytes = 4 * 1024

func respond(connection net.Conn, response *serviceResponse) {
	if response == nil {
		return
	}
	_ = connection.SetWriteDeadline(time.Now().Add(15 * time.Second))
	_ = json.NewEncoder(connection).Encode(response)
}

// clientIdentityCache pins the verified digest of the allowed client to the
// exact NTFS volume/file identity it was computed from. Re-hashing a ~150MB Electron
// executable on EVERY pipe request (including the 5s liveness reconcile while
// TUN is active) would burn sustained disk reads for no security gain: the
// client executable lives in an administrator-owned install directory, and a
// replacement necessarily changes its file index, even if size and modification
// time are restored, which forces a fresh hash+compare on the next request.
var clientIdentityCache struct {
	sync.Mutex
	known *fileIdentity
}

// verifyAllowedClientDigest re-verifies the pinned client digest unless the
// executable's file identity is unchanged since the last verified hash. A
// digest mismatch or an unreadable file is always a rejection (fail closed);
// only the steady-state re-hash is skipped.
func verifyAllowedClientDigest(config serviceConfig) error {
	file, identity, err := openFileIdentity(config.AllowedClientPath)
	if err != nil {
		return fmt.Errorf("pipe client executable unreadable: %w", err)
	}
	defer file.Close()
	clientIdentityCache.Lock()
	defer clientIdentityCache.Unlock()
	if cache := clientIdentityCache.known; cache != nil && *cache == identity {
		return nil
	}
	digest, err := hashOpenFile(file, identity)
	if err != nil {
		return fmt.Errorf("pipe client executable unreadable: %w", err)
	}
	if digest != config.AllowedClientSHA256 {
		return errors.New("pipe client executable digest mismatch")
	}
	clientIdentityCache.known = &identity
	return nil
}

// verifyClient authenticates the pipe client on EVERY connection: the client
// process image must match the pinned AllowedClientPath AND its digest must
// still equal the pinned AllowedClientSHA256 (verified per file identity — see
// verifyAllowedClientDigest). The initialize-time digest check alone would
// leave a window where an updated/tampered GUI binary could connect (or a
// stale binary be trusted after the file was replaced); checking at use time
// keeps the pinned identity true at the moment of use, matching the threat
// model's C3 control (path + digest on every call).
func (service *windowsService) verifyClient(connection net.Conn) (bool, error) {
	fdConnection, ok := connection.(interface{ Fd() uintptr })
	if !ok {
		return false, errors.New("pipe handle is unavailable")
	}
	var pid uint32
	if err := windows.GetNamedPipeClientProcessId(windows.Handle(fdConnection.Fd()), &pid); err != nil {
		return false, err
	}
	handle, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
	if err != nil {
		return false, err
	}
	defer windows.CloseHandle(handle)
	buffer := make([]uint16, 32768)
	size := uint32(len(buffer))
	if err := windows.QueryFullProcessImageName(handle, 0, &buffer[0], &size); err != nil {
		return false, err
	}
	observed := windows.UTF16ToString(buffer[:size])
	if !strings.EqualFold(filepath.Clean(observed), filepath.Clean(service.config.AllowedClientPath)) {
		return false, errors.New("pipe client executable mismatch")
	}
	if err := verifyAllowedClientDigest(service.config); err != nil {
		return false, err
	}
	return isDiagnosticOwner(handle, service.config.AllowedSID), nil
}

// The ACL also permits maintenance by SYSTEM and administrators. Preserve
// those operations without granting access to another user's core diagnostics.
func isDiagnosticOwner(process windows.Handle, allowedSID string) bool {
	var token windows.Token
	if windows.OpenProcessToken(process, windows.TOKEN_QUERY, &token) != nil {
		return false
	}
	defer token.Close()
	user, err := token.GetTokenUser()
	return err == nil && user.User.Sid.String() == allowedSID
}

func (service *windowsService) shutdown() {
	service.closeOnce.Do(func() {
		if service.listener != nil {
			_ = service.listener.Close()
		}
		if service.manager == nil {
			return
		}
		if service.stopTicks != nil {
			close(service.stopTicks)
		}
		// Never leave the host forwarding after the service is gone.
		defer service.manager.forwarding.ClearDevice()
		status := service.manager.Handle(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "18446744073709551614", Operation: "status"})
		if status.SessionID != nil {
			service.manager.Handle(serviceRequest{
				ProtocolVersion: protocolVersion,
				RequestID:       "18446744073709551615",
				Operation:       "stop",
				SessionID:       *status.SessionID,
			})
		}
	})
}

var _ svc.Handler = (*windowsService)(nil)
