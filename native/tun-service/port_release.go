package main

import (
	"strconv"
	"strings"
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
// again. Returns the ports that are still reserved afterwards.
func releaseReservedPorts(ports []int, adapter reservedPortAdapter) []int {
	reserved := filterPorts(uniqueListenerPorts(ports), adapter.Reserved)
	if len(reserved) == 0 || !adapter.StopWinNAT() {
		return reserved
	}
	added := filterPorts(reserved, adapter.AddExclusion)
	adapter.StartWinNAT()
	for _, port := range filterPorts(added, adapter.Reserved) {
		adapter.DeleteExclusion(port)
	}
	return filterPorts(reserved, adapter.Reserved)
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
