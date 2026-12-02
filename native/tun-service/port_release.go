package main

import (
	"errors"
	"strconv"
	"strings"
	"time"
)

// reservedPortAdapter is the host surface for releasing listener ports that
// Windows reserves (Hyper-V / WSL / Docker WinNAT excluded port ranges).
// Nobody owns such a port, so the reclaimer cannot free it; mihomo would
// start and only log the failed listen.
type reservedPortAdapter interface {
	// Reserved reports that the port cannot be bound because it lies in an
	// excluded port range.
	Reserved(port int) bool
	StopWinNAT() bool
	StartWinNAT() bool
	AddExclusion(port int) bool
	DeleteExclusion(port int) bool
}

// releaseReservedPorts frees reserved listener ports by restarting WinNAT,
// which drops its dynamic reservations, and registers each port as an
// administered exclusion while WinNAT is down so the restarted service does
// not take it again. An exclusion that leaves the port unbindable is removed
// again. Returns every listener port that is still reserved afterwards (a
// WinNAT restart may reserve a port that was free before), and an error when
// WinNAT, once stopped, cannot be started again: the host's NAT networking
// (WSL, Docker, Hyper-V) would otherwise stay down without anyone noticing.
func releaseReservedPorts(ports []int, adapter reservedPortAdapter) ([]int, error) {
	listeners := uniqueListenerPorts(ports)
	reserved := filterPorts(listeners, adapter.Reserved)
	if len(reserved) == 0 || !adapter.StopWinNAT() {
		return reserved, nil
	}
	added := filterPorts(reserved, adapter.AddExclusion)
	if !startWinNATWithRetry(adapter) {
		// Undo our exclusions in case they are what keeps WinNAT from
		// starting, then try once more.
		for _, port := range added {
			adapter.DeleteExclusion(port)
		}
		if !startWinNATWithRetry(adapter) {
			return reserved, errors.New("WinNAT was stopped to release reserved ports and could not be started again; run `net start winnat` as administrator to restore WSL/Docker/Hyper-V networking")
		}
		return filterPorts(listeners, adapter.Reserved), nil
	}
	for _, port := range filterPorts(added, adapter.Reserved) {
		adapter.DeleteExclusion(port)
	}
	return filterPorts(listeners, adapter.Reserved), nil
}

func startWinNATWithRetry(adapter reservedPortAdapter) bool {
	for attempt := 0; attempt < 3; attempt++ {
		if adapter.StartWinNAT() {
			return true
		}
		time.Sleep(time.Duration(attempt+1) * 500 * time.Millisecond)
	}
	return false
}

func filterPorts(ports []int, keep func(int) bool) []int {
	result := make([]int, 0, len(ports))
	for _, port := range ports {
		if keep(port) {
			result = append(result, port)
		}
	}
	return result
}

type portRange struct{ start, end int }

// parseExcludedPortRanges reads `netsh interface ipv4 show excludedportrange`
// rows. Headers are localized, so only rows starting with two numbers count.
func parseExcludedPortRanges(text string) []portRange {
	var ranges []portRange
	for _, line := range strings.Split(strings.ReplaceAll(text, "\r\n", "\n"), "\n") {
		fields := strings.Fields(line)
		if len(fields) < 2 {
			continue
		}
		start, startErr := strconv.Atoi(fields[0])
		end, endErr := strconv.Atoi(fields[1])
		if startErr != nil || endErr != nil || start < 1 || end > 65535 || start > end {
			continue
		}
		ranges = append(ranges, portRange{start, end})
	}
	return ranges
}

func portInRanges(port int, ranges []portRange) bool {
	for _, candidate := range ranges {
		if candidate.start <= port && port <= candidate.end {
			return true
		}
	}
	return false
}
