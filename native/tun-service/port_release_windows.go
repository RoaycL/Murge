//go:build windows

package main

import (
	"errors"
	"net"
	"os/exec"
	"strconv"
	"syscall"

	"golang.org/x/sys/windows"
)

type windowsReservedPortAdapter struct{}

func hiddenCommand(name string, args ...string) *exec.Cmd {
	command := exec.Command(name, args...)
	command.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	return command
}

func (windowsReservedPortAdapter) Reserved(port int) bool {
	listener, err := net.Listen("tcp", "127.0.0.1:"+strconv.Itoa(port))
	if err == nil {
		_ = listener.Close()
		return false
	}
	if !errors.Is(err, windows.WSAEACCES) {
		return false
	}
	output, err := hiddenCommand("netsh.exe", "interface", "ipv4", "show", "excludedportrange", "protocol=tcp").Output()
	if err != nil {
		return false
	}
	return portInRanges(port, parseExcludedPortRanges(string(output)))
}

func (windowsReservedPortAdapter) StopWinNAT() bool {
	return hiddenCommand("net.exe", "stop", "winnat").Run() == nil
}

func (windowsReservedPortAdapter) StartWinNAT() bool {
	return hiddenCommand("net.exe", "start", "winnat").Run() == nil
}

func exclusionCommand(action string, port int) *exec.Cmd {
	return hiddenCommand("netsh.exe", "interface", "ipv4", action, "excludedportrange", "protocol=tcp",
		"startport="+strconv.Itoa(port), "numberofports=1", "store=persistent")
}

func (windowsReservedPortAdapter) AddExclusion(port int) bool {
	return exclusionCommand("add", port).Run() == nil
}

func (windowsReservedPortAdapter) DeleteExclusion(port int) bool {
	return exclusionCommand("delete", port).Run() == nil
}
