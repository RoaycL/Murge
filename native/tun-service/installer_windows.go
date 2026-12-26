//go:build windows

package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"syscall"
	"time"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"
)

// removeAllWithRetry backoff: bounded retries with a growing sleep so a service
// image file that is transiently locked during process teardown does not abort a
// completed uninstall. 5 attempts * 250ms..1.25s ≈ 1.5s worst case, well under
// the 30s stop budget and far beyond how long Windows holds a terminated
// service's image for.
const (
	maxRemoveAllAttempts   = 5
	removeAllRetryInterval = 250 * time.Millisecond
)

type serviceTemplate struct {
	ServiceName          string `json:"serviceName"`
	PipeName             string `json:"pipeName"`
	NamespaceID          string `json:"namespaceId"`
	ArchiveFilename      string `json:"archiveFilename"`
	ArchiveSHA256        string `json:"archiveSha256"`
	ArchiveInnerName     string `json:"archiveInnerName"`
	ClientExecutableName string `json:"clientExecutableName"`
}

func runInstallerCommand(operation string, bootstrapDirectory string) error {
	token := windows.GetCurrentProcessToken()
	if !token.IsElevated() {
		return errors.New("service installation requires an elevated token")
	}
	template, err := loadServiceTemplate(filepath.Join(bootstrapDirectory, "service-template.json"))
	if err != nil {
		return err
	}
	programData := os.Getenv("ProgramData")
	if !filepath.IsAbs(programData) {
		return errors.New("ProgramData is unavailable")
	}
	// The updater, a repair and the uninstaller are separate processes.
	// The last handle closes even when an installer crashes.
	if operation == "--install" || operation == "--uninstall" {
		name, err := windows.UTF16PtrFromString(`Global\` + template.ServiceName + "-install")
		if err != nil {
			return err
		}
		for deadline := time.Now().Add(30 * time.Second); ; {
			lock, err := windows.CreateMutex(nil, false, name)
			if err == nil {
				defer windows.CloseHandle(lock)
				break
			}
			if !errors.Is(err, windows.ERROR_ALREADY_EXISTS) {
				return fmt.Errorf("lock service installation: %w", err)
			}
			windows.CloseHandle(lock)
			if operation != "--uninstall" || time.Now().After(deadline) {
				return errInstallerBusy
			}
			time.Sleep(250 * time.Millisecond)
		}
	}
	root := filepath.Join(programData, template.NamespaceID, "tun-service")
	serviceHome := filepath.Join(root, "service")
	stateDirectory := filepath.Join(root, "state")
	switch operation {
	case "--install":
		allowedSID, err := installingUserSID(token)
		if err != nil {
			return recordInstallResult(bootstrapDirectory, fmt.Errorf("resolve installing user: %w", err))
		}
		return recordInstallResult(bootstrapDirectory,
			installOrUpgradeService(template, bootstrapDirectory, serviceHome, stateDirectory, allowedSID))
	case "--session-user-sid":
		allowedSID, err := installingUserSID(token)
		if err != nil {
			return err
		}
		_, err = fmt.Println(allowedSID)
		return err
	case "--restore-client-proxy":
		code, err := restoreClientProxy(installedClientPath(bootstrapDirectory, template))
		if err != nil {
			return err
		}
		if code != 0 {
			return fmt.Errorf("system-proxy restore exited %d", code)
		}
		return nil
	case "--uninstall":
		return uninstallService(template, root, stateDirectory)
	default:
		return errors.New("unknown installer operation")
	}
}

// installedClientPath is the GUI next to the installed resources directory.
func installedClientPath(bootstrapDirectory string, template serviceTemplate) string {
	return filepath.Clean(filepath.Join(bootstrapDirectory, "..", "..", template.ClientExecutableName+".exe"))
}

func loadServiceTemplate(path string) (serviceTemplate, error) {
	file, err := os.Open(path)
	if err != nil {
		return serviceTemplate{}, err
	}
	defer file.Close()
	decoder := json.NewDecoder(file)
	decoder.DisallowUnknownFields()
	var template serviceTemplate
	if err := decoder.Decode(&template); err != nil {
		return serviceTemplate{}, err
	}
	if err := ensureJSONEOF(decoder); err != nil {
		return serviceTemplate{}, err
	}
	if !safeNamePattern.MatchString(template.ServiceName) || !safeNamePattern.MatchString(template.PipeName) || !safeNamePattern.MatchString(template.NamespaceID) {
		return serviceTemplate{}, errors.New("unsafe service template identity")
	}
	if filepath.Base(template.ArchiveFilename) != template.ArchiveFilename || filepath.Base(template.ArchiveInnerName) != template.ArchiveInnerName || !sha256Pattern.MatchString(template.ArchiveSHA256) {
		return serviceTemplate{}, errors.New("unsafe service template asset")
	}
	if !safeNamePattern.MatchString(template.ClientExecutableName) {
		return serviceTemplate{}, errors.New("unsafe client executable name")
	}
	return template, nil
}

func installOrUpgradeService(template serviceTemplate, bootstrapDirectory, serviceHome, stateDirectory, allowedSID string) error {
	// Everything that can be checked without touching the installed service is
	// checked first: a damaged package must not stop a working one.
	sourceExe := filepath.Join(bootstrapDirectory, "tun-service.exe")
	archivePath := filepath.Clean(filepath.Join(bootstrapDirectory, "..", "bin", template.ArchiveFilename))
	if digest, err := hashFile(archivePath); err != nil || digest != template.ArchiveSHA256 {
		return errors.New("installer-bundled mihomo archive failed verification")
	}
	clientPath := installedClientPath(bootstrapDirectory, template)
	clientDigest, err := hashFile(clientPath)
	if err != nil {
		return fmt.Errorf("hash installed GUI: %w", err)
	}
	configBytes, err := json.Marshal(serviceConfig{
		ServiceName: template.ServiceName, PipeName: template.PipeName, AllowedSID: allowedSID,
		ArchivePath: archivePath, ArchiveSHA256: template.ArchiveSHA256,
		ArchiveInnerName: template.ArchiveInnerName, StateDirectory: stateDirectory, TrustDirectory: serviceHome,
		AllowedClientPath: clientPath, AllowedClientSHA256: clientDigest,
	})
	if err != nil {
		return err
	}
	manager, err := mgr.Connect()
	if err != nil {
		return fmt.Errorf("connect service manager: %w", err)
	}
	defer manager.Disconnect()
	serviceExe := filepath.Join(serviceHome, "tun-service.exe")
	return replaceService(serviceReplacement{
		Executable: serviceExe,
		Stop: func() (bool, error) {
			existing, err := manager.OpenService(template.ServiceName)
			if errors.Is(err, windows.ERROR_SERVICE_DOES_NOT_EXIST) {
				return false, nil
			}
			if err != nil {
				return false, fmt.Errorf("open existing service: %w", err)
			}
			defer existing.Close()
			if err := stopServiceAndWait(existing, 30*time.Second); err != nil {
				return true, fmt.Errorf("stop existing service: %w", err)
			}
			if ownershipRemains(stateDirectory) {
				return true, errors.New("owned mihomo process remains after service stop")
			}
			return true, nil
		},
		Prepare: func() error {
			// Claim and harden every product-owned component from the namespace
			// root downward. Securing only service/state would leave a writable
			// ancestor able to redirect or replace privileged files after the
			// reparse-point check.
			for _, directory := range protectedServiceDirectories(serviceHome, stateDirectory) {
				if err := os.MkdirAll(directory, 0700); err != nil {
					return fmt.Errorf("create protected directory %s: %w", directory, err)
				}
				if err := secureStateDirectory(directory); err != nil {
					return fmt.Errorf("secure protected directory %s: %w", directory, err)
				}
			}
			// The new trust goes in before the new executable: the GUI on disk
			// is already the new one, so a kept old service needs it as well.
			if err := writePrivateFile(filepath.Join(serviceHome, "service-config.json"), configBytes); err != nil {
				return fmt.Errorf("write service config: %w", err)
			}
			// The persistent service core resolves GEOIP/GEOSITE databases under
			// its protected state directory. Seed installer-verified copies
			// before the first core start so bootstrap never depends on
			// DNS/network availability.
			return seedGeodata(filepath.Join(bootstrapDirectory, "..", "geodata"), stateDirectory)
		},
		Install: func() error {
			if err := copyFileAtomic(sourceExe, serviceExe); err != nil {
				return fmt.Errorf("install service executable: %w", err)
			}
			return nil
		},
		Start: func() error { return registerAndStartService(manager, template, serviceExe) },
	})
}

func registerAndStartService(manager *mgr.Mgr, template serviceTemplate, serviceExe string) error {
	serviceConfig := privilegedServiceConfig(template, serviceExe)
	service, err := manager.OpenService(template.ServiceName)
	if err == nil {
		defer service.Close()
		if err := service.UpdateConfig(serviceConfig); err != nil {
			return fmt.Errorf("update service configuration: %w", err)
		}
	} else if errors.Is(err, windows.ERROR_SERVICE_DOES_NOT_EXIST) {
		service, err = manager.CreateService(template.ServiceName, serviceExe, serviceConfig)
		if err != nil {
			return fmt.Errorf("create service: %w", err)
		}
		defer service.Close()
	} else {
		return fmt.Errorf("open service for update: %w", err)
	}
	_ = service.SetRecoveryActions([]mgr.RecoveryAction{
		{Type: mgr.ServiceRestart, Delay: 2 * time.Second},
		{Type: mgr.ServiceRestart, Delay: 10 * time.Second},
		{Type: mgr.ServiceRestart, Delay: 60 * time.Second},
		{Type: mgr.NoAction},
	}, 24*60*60)
	// A failed startup (a file briefly locked by an antivirus scan at boot)
	// ends as SERVICE_STOPPED with an exit code, which Windows does not count
	// as a crash: without this flag it would stay stopped until a reboot.
	_ = service.SetRecoveryActionsOnNonCrashFailures(true)
	return startConfiguredService(service, 30*time.Second)
}

// ownershipRemains discards a stale record of the stopped service (left by a
// power loss) and reports whether a live core still owns one.
func ownershipRemains(stateDirectory string) bool {
	store := ownershipStoreFor(stateDirectory)
	if _, err := os.Lstat(store.path); errors.Is(err, os.ErrNotExist) {
		return false
	}
	record, err := store.Read()
	stale := staleOwnership(record, err, func(pid int) (bool, error) {
		return processRunsFrom(pid, stateDirectory)
	})
	return !stale || store.Clear() != nil
}

func privilegedServiceConfig(template serviceTemplate, serviceExe string) mgr.Config {
	return mgr.Config{
		// CreateService escapes its executable argument. UpdateConfig instead
		// uses this field verbatim and leaves a stale path intact if empty.
		BinaryPathName: syscall.EscapeArg(serviceExe),
		// CreateService supplies WIN32_OWN_PROCESS when ServiceType is zero,
		// but UpdateConfig forwards zero to ChangeServiceConfig, where it is
		// invalid. Preserved-service upgrades require this field explicitly.
		ServiceType: windows.SERVICE_WIN32_OWN_PROCESS,
		StartType:   mgr.StartAutomatic, ErrorControl: mgr.ErrorNormal,
		ServiceStartName: "LocalSystem", DisplayName: template.ServiceName,
		Description: "Privileged mihomo core lifecycle service",
		SidType:     windows.SERVICE_SID_TYPE_UNRESTRICTED, DelayedAutoStart: false,
	}
}

func protectedServiceDirectories(serviceHome, stateDirectory string) []string {
	root := filepath.Dir(serviceHome)
	namespaceRoot := filepath.Dir(root)
	return []string{namespaceRoot, root, serviceHome, stateDirectory}
}

var geodataSeedNames = []string{"geosite.dat", "geoip.dat", "geoip.metadb", "country.mmdb", "ASN.mmdb"}

func seedGeodata(sourceDirectory, stateDirectory string) error {
	for _, name := range geodataSeedNames {
		source := filepath.Join(sourceDirectory, name)
		info, err := os.Lstat(source)
		if errors.Is(err, os.ErrNotExist) {
			continue
		}
		if err != nil {
			return fmt.Errorf("inspect geodata seed %s: %w", name, err)
		}
		if !info.Mode().IsRegular() || info.Mode()&os.ModeSymlink != 0 || info.Size() <= 0 || info.Size() > 256*1024*1024 {
			return fmt.Errorf("invalid geodata seed: %s", name)
		}
		if err := copyFileAtomic(source, filepath.Join(stateDirectory, name)); err != nil {
			return fmt.Errorf("seed geodata %s: %w", name, err)
		}
	}
	return nil
}

func uninstallService(template serviceTemplate, root, stateDirectory string) error {
	manager, err := mgr.Connect()
	if err != nil {
		return err
	}
	defer manager.Disconnect()
	service, err := manager.OpenService(template.ServiceName)
	if err == nil {
		if err := stopServiceAndWait(service, 30*time.Second); err != nil {
			service.Close()
			return err
		}
		if ownershipRemains(stateDirectory) {
			service.Close()
			return errors.New("refusing uninstall while mihomo ownership remains")
		}
		if err := service.Delete(); err != nil {
			service.Close()
			return err
		}
		service.Close()
	} else if !errors.Is(err, windows.ERROR_SERVICE_DOES_NOT_EXIST) {
		return fmt.Errorf("open service for uninstall: %w", err)
	}
	return removeAllWithRetry(root)
}

// removeAllWithRetry removes root, retrying briefly so a just-stopped service
// process that is still releasing its image file (the exe under root/service)
// does not make an otherwise-complete uninstall fail. The SCM entry has already
// been deleted by the caller's service.Delete(); this only needs the on-disk
// state gone. A genuinely persistent lock still surfaces as an error after the
// retry window, so real problems are never silently swallowed.
func removeAllWithRetry(root string) error {
	var err error
	for attempt := 0; attempt < maxRemoveAllAttempts; attempt++ {
		err = os.RemoveAll(root)
		if err == nil {
			return nil
		}
		time.Sleep(time.Duration(attempt+1) * removeAllRetryInterval)
	}
	return err
}

type serviceControl interface {
	Query() (svc.Status, error)
	Control(svc.Cmd) (svc.Status, error)
	Start(...string) error
}

func stopServiceAndWait(service serviceControl, timeout time.Duration) error {
	deadline := time.Now().Add(timeout)
	stopSent := false
	for time.Now().Before(deadline) {
		status, err := service.Query()
		if err != nil {
			return err
		}
		switch status.State {
		case svc.Stopped:
			return nil
		case svc.Running, svc.Paused:
			if !stopSent {
				_, err := service.Control(svc.Stop)
				// The state can change between Query and Control. Only an
				// accepted stop suppresses further requests.
				if err != nil && !errors.Is(err, windows.ERROR_SERVICE_CANNOT_ACCEPT_CTRL) && !errors.Is(err, windows.ERROR_SERVICE_NOT_ACTIVE) {
					return err
				}
				stopSent = err == nil
			}
		}
		time.Sleep(min(250*time.Millisecond, time.Until(deadline)))
	}
	return errors.New("service stop timed out")
}

func startConfiguredService(service serviceControl, timeout time.Duration) error {
	deadline := time.Now().Add(timeout)
	err := service.Start()
	if errors.Is(err, windows.ERROR_SERVICE_ALREADY_RUNNING) {
		// SCM recovery may have started the old image before UpdateConfig.
		// Restart once so we only accept a launch with the new configuration.
		if err := stopServiceAndWait(service, time.Until(deadline)); err != nil {
			return fmt.Errorf("stop already running service: %w", err)
		}
		err = service.Start()
	}
	if err != nil {
		return fmt.Errorf("start service: %w", err)
	}
	for time.Now().Before(deadline) {
		status, err := service.Query()
		if err != nil {
			return fmt.Errorf("query service startup: %w", err)
		}
		switch status.State {
		case svc.Running:
			return nil
		case svc.Stopped:
			return fmt.Errorf(
				"service stopped during startup (win32ExitCode=%d, serviceExitCode=%d)",
				status.Win32ExitCode,
				status.ServiceSpecificExitCode,
			)
		}
		time.Sleep(min(250*time.Millisecond, time.Until(deadline)))
	}
	return errors.New("service start timed out")
}
