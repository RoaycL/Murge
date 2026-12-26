//go:build windows

package main

import (
	"errors"
	"os"
	"path/filepath"
	"reflect"
	"testing"
	"testing/synctest"
	"time"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"
)

func TestProtectedServiceDirectoriesCoverProductOwnedAncestors(t *testing.T) {
	root := filepath.Join(`C:\ProgramData`, "murge", "tun-service")
	serviceHome := filepath.Join(root, "service")
	stateDirectory := filepath.Join(root, "state")
	want := []string{filepath.Dir(root), root, serviceHome, stateDirectory}
	if got := protectedServiceDirectories(serviceHome, stateDirectory); !reflect.DeepEqual(got, want) {
		t.Fatalf("unexpected protected directories: got %v want %v", got, want)
	}
}

func TestPrivilegedServiceConfigStartsAtBootAndSetsTypeForUpgrade(t *testing.T) {
	template := serviceTemplate{ServiceName: "ProxyDesktopTun_test"}
	const executable = `C:\Program Data\网络服务\tun-service.exe`
	config := privilegedServiceConfig(template, executable)
	if config.BinaryPathName != `"C:\Program Data\网络服务\tun-service.exe"` {
		t.Fatalf("unexpected upgrade command line: %q", config.BinaryPathName)
	}
	if config.ServiceType != windows.SERVICE_WIN32_OWN_PROCESS {
		t.Fatalf("upgrade service type must be explicit, got %d", config.ServiceType)
	}
	if config.StartType != mgr.StartAutomatic || config.DelayedAutoStart {
		t.Fatalf("unexpected startup configuration: %+v", config)
	}
}

type scriptedService struct {
	states    []svc.State
	queries   int
	stopAfter []int
	stopErr   error
	starts    int
	startErr  error
}

func (s *scriptedService) Query() (svc.Status, error) {
	s.queries++
	return svc.Status{State: s.states[min(s.queries, len(s.states))-1]}, nil
}

func (s *scriptedService) Control(cmd svc.Cmd) (svc.Status, error) {
	if cmd != svc.Stop {
		return svc.Status{}, windows.ERROR_INVALID_SERVICE_CONTROL
	}
	s.stopAfter = append(s.stopAfter, s.queries)
	err := s.stopErr
	s.stopErr = nil
	return svc.Status{}, err
}

func (s *scriptedService) Start(...string) error {
	s.starts++
	err := s.startErr
	s.startErr = nil
	return err
}

func TestStopWaitsForTransitionsAndRechecksRejectedControls(t *testing.T) {
	for _, test := range []struct {
		name    string
		states  []svc.State
		stopErr error
		want    []int // Query numbers after which Stop should be sent.
	}{
		{"starting", []svc.State{svc.StartPending, svc.Running, svc.Running, svc.StopPending, svc.Stopped}, nil, []int{2}},
		{"stopping", []svc.State{svc.StopPending, svc.Stopped}, nil, nil},
		{"not ready", []svc.State{svc.Running, svc.StartPending, svc.Running, svc.Stopped}, windows.ERROR_SERVICE_CANNOT_ACCEPT_CTRL, []int{1, 3}},
		{"already stopped", []svc.State{svc.Running, svc.Stopped}, windows.ERROR_SERVICE_NOT_ACTIVE, []int{1}},
	} {
		t.Run(test.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				s := &scriptedService{states: test.states, stopErr: test.stopErr}
				if err := stopServiceAndWait(s, 3*time.Second); err != nil {
					t.Fatal(err)
				}
				if s.queries != len(test.states) || !reflect.DeepEqual(s.stopAfter, test.want) {
					t.Fatalf("queries=%d, stops after %v, expected %v", s.queries, s.stopAfter, test.want)
				}
			})
		})
	}
}

func TestStopWaitIsBoundedAndPropagatesPermanentErrors(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		s := &scriptedService{states: []svc.State{svc.StopPending}}
		start := time.Now()
		if err := stopServiceAndWait(s, time.Second); err == nil || time.Since(start) != time.Second {
			t.Fatalf("expected stop timeout, got %v after %v", err, time.Since(start))
		}
		s = &scriptedService{states: []svc.State{svc.Running}, stopErr: windows.ERROR_ACCESS_DENIED}
		if err := stopServiceAndWait(s, time.Second); !errors.Is(err, windows.ERROR_ACCESS_DENIED) {
			t.Fatalf("lost stop error: %v", err)
		}
	})
}

func TestStartRestartsAnAlreadyRunningImageAfterConfigChange(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		s := &scriptedService{
			states:   []svc.State{svc.Running, svc.StopPending, svc.Stopped, svc.StartPending, svc.Running},
			startErr: windows.ERROR_SERVICE_ALREADY_RUNNING,
		}
		if err := startConfiguredService(s, 3*time.Second); err != nil {
			t.Fatal(err)
		}
		if s.starts != 2 || len(s.stopAfter) != 1 || s.queries != len(s.states) {
			t.Fatalf("accepted the old image or missed the new startup: %+v", s)
		}
	})
}

func TestCopyFileAtomicWaitsForDestinationImageLock(t *testing.T) {
	root := t.TempDir()
	source := filepath.Join(root, "new.exe")
	destination := filepath.Join(root, "service.exe")
	if err := os.WriteFile(source, []byte("new service"), 0600); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(destination, []byte("old service"), 0600); err != nil {
		t.Fatal(err)
	}
	pointer, err := windows.UTF16PtrFromString(destination)
	if err != nil {
		t.Fatal(err)
	}
	handle, err := windows.CreateFile(
		pointer,
		windows.GENERIC_READ,
		windows.FILE_SHARE_READ,
		nil,
		windows.OPEN_EXISTING,
		windows.FILE_ATTRIBUTE_NORMAL,
		0,
	)
	if err != nil {
		t.Fatal(err)
	}
	released := make(chan struct{})
	go func() {
		time.Sleep(500 * time.Millisecond)
		_ = windows.CloseHandle(handle)
		close(released)
	}()
	if err := copyFileAtomic(source, destination); err != nil {
		t.Fatal(err)
	}
	<-released
	content, err := os.ReadFile(destination)
	if err != nil {
		t.Fatal(err)
	}
	if string(content) != "new service" {
		t.Fatalf("destination was not replaced: %q", content)
	}
}
