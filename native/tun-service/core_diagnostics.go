package main

import (
	"bytes"
	"errors"
	"fmt"
	"os/exec"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
)

// stdout and stderr can contain arbitrary profile values, credentials and URLs.
// Keep only a bounded partial line per stream and synthesize diagnostics from
// known conditions. Never pass an arbitrary substring of the child's text to IPC.
const (
	coreLineBytes = 4096
	coreLogLines  = 12
	coreDrainTime = time.Second
)

type coreRun struct {
	pid   int
	start time.Time
	done  chan struct{}
	exit  error // published by closing done

	mu             sync.Mutex
	stdout, stderr coreStream
	binds          []string
	lines          []string
}

type coreStream struct {
	run  *coreRun
	name string
	line []byte
}

func captureCore(command *exec.Cmd) *coreRun {
	run := &coreRun{start: time.Now(), done: make(chan struct{})}
	run.stdout = coreStream{run: run, name: "stdout"}
	run.stderr = coreStream{run: run, name: "stderr"}
	command.Stdout, command.Stderr = &run.stdout, &run.stderr
	// A descendant retaining an inherited pipe must not stall exit detection.
	command.WaitDelay = coreDrainTime
	return run
}

func (stream *coreStream) Write(p []byte) (int, error) {
	n := len(p)
	stream.run.mu.Lock()
	defer stream.run.mu.Unlock()
	for len(p) > 0 {
		line, rest, complete := bytes.Cut(p, []byte{'\n'})
		stream.line = append(stream.line, line[:min(len(line), coreLineBytes-len(stream.line))]...)
		if complete {
			stream.flush()
		}
		p = rest
	}
	return n, nil
}

func (stream *coreStream) flush() {
	raw := stream.line
	stream.line = stream.line[:0]
	if len(raw) == 0 || bytes.Contains(raw, []byte("[TCP]")) || bytes.Contains(raw, []byte("[UDP]")) {
		return // connection traffic, never a useful startup diagnostic
	}
	level, message, bind := coreCondition(strings.ToLower(string(raw)))
	if message == "" {
		return
	}
	run := stream.run
	line := fmt.Sprintf("time=%s level=%s msg=\"%s: %s\"", time.Now().UTC().Format(time.RFC3339), level, stream.name, message)
	if bind {
		// A busy core can emit thousands of unrelated lines before readiness is
		// checked. Keep listener errors separately for the existing port mover.
		for _, previous := range run.binds {
			if strings.Contains(previous, message) {
				return
			}
		}
		if len(run.binds) < 4 {
			run.binds = append(run.binds, line)
		}
		return
	}
	if len(run.lines) == coreLogLines {
		copy(run.lines, run.lines[1:])
		run.lines = run.lines[:coreLogLines-1]
	}
	run.lines = append(run.lines, line)
}

var (
	bindPort       = regexp.MustCompile(`listen tcp [^\s]*:([0-9]{1,5}): bind:`)
	configLocation = regexp.MustCompile(`\b(line [0-9]{1,7}\b|(?:rules|proxies|proxy-groups)\[[0-9]{1,7}\])`)
)

func coreCondition(line string) (level, message string, bind bool) {
	if port := bindPort.FindStringSubmatch(line); len(port) != 0 {
		if n, err := strconv.ParseUint(port[1], 10, 16); err == nil && n > 0 {
			reason := "listener unavailable"
			if strings.Contains(line, "forbidden") || strings.Contains(line, "denied") {
				reason = "access denied"
			} else if strings.Contains(line, "only one usage") || strings.Contains(line, "address already in use") {
				reason = "address already in use"
			}
			return "error", "listen tcp :" + port[1] + ": bind: " + reason, true
		}
	}
	switch {
	case strings.Contains(line, "level=fatal"), strings.Contains(line, "panic:"), strings.Contains(line, "fatal error"):
		level = "fatal"
	case strings.Contains(line, "level=warn"):
		level = "warning"
	case strings.Contains(line, "error"), strings.Contains(line, "failed"), strings.Contains(line, "invalid"):
		level = "error"
	default:
		// A hung startup may never produce an error. Surface its last known
		// phase even if a geodata download blocks controller initialization.
		for _, phase := range []string{"start initial configuration", "geodata loader", "initial configuration complete",
			"start download", "restful api listening", "mixed(http+socks) proxy listening"} {
			if strings.Contains(line, phase) {
				return "info", phase, false
			}
		}
		return "", "", false
	}
	for _, condition := range []string{
		"out of memory", "access violation", "panic:", "external controller", "mixed(http+socks)",
		"wintun", "tun device", "tun adapter", "dns", "geosite", "geoip", "mmdb",
		"provider", "proxy group", "proxy-groups", "proxy", "rule", "yaml", "config",
	} {
		if strings.Contains(line, condition) {
			message = condition
			break
		}
	}
	if where := configLocation.FindString(line); where != "" {
		message += " " + where
	}
	for _, reason := range []string{
		"access is denied", "permission denied", "cannot find the file", "no such file", "file not found",
		"address already in use", "network is unreachable", "connection refused", "no such host",
		"certificate", "unauthorized", "deadline exceeded", "timeout", "download failed",
		"unsupported", "not found", "already exists", "invalid", "parse", "unmarshal", "failed",
	} {
		if strings.Contains(line, reason) {
			message += " " + reason
			break
		}
	}
	if message == "" {
		message = "unclassified core " + level
	}
	return level, strings.TrimSpace(message), false
}

func (run *coreRun) output() string {
	run.mu.Lock()
	defer run.mu.Unlock()
	lines := []string{fmt.Sprintf("pid=%d started=%s", run.pid, run.start.UTC().Format(time.RFC3339))}
	lines = append(lines, run.binds...)
	lines = append(lines, run.lines...)
	return strings.Join(lines, "\n")
}

// Wait drains both pipes before publishing the final result. By the next
// reconcile Windows may already have discarded the PID or assigned it anew.
func (run *coreRun) wait(command *exec.Cmd) error {
	err := command.Wait()
	run.mu.Lock()
	run.stdout.flush()
	run.stderr.flush()
	run.mu.Unlock()
	code := "exit code unknown"
	if state := command.ProcessState; state != nil && state.Exited() {
		value := uint32(state.ExitCode())
		code = fmt.Sprintf("exit code %d (0x%08X)", value, value)
	}
	if errors.Is(err, exec.ErrWaitDelay) {
		code += ", output drain timed out"
	}
	run.exit = fmt.Errorf("%w: %s\nlevel=error msg=\"pid=%d %s after %s at %s\"",
		errOwnedProcessExited, run.output(), run.pid, code, time.Since(run.start).Round(time.Millisecond), time.Now().UTC().Format(time.RFC3339))
	close(run.done)
	return err
}

func checkCore(command *exec.Cmd) error {
	run := captureCore(command)
	if err := command.Start(); err != nil {
		return err
	}
	run.pid = command.Process.Pid
	if run.wait(command) != nil {
		return run.exit
	}
	return nil
}

func (run *coreRun) finished() bool {
	select {
	case <-run.done:
		return true
	default:
		return false
	}
}

func (run *coreRun) exitReason() error {
	select {
	case <-run.done:
		return run.exit
	case <-time.After(coreDrainTime + 250*time.Millisecond):
		return fmt.Errorf("%w: %s\nlevel=error msg=\"pid=%d exit code pending: output drain timed out\"", errOwnedProcessExited, run.output(), run.pid)
	}
}
