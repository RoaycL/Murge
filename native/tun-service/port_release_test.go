package main

import (
	"reflect"
	"testing"
)

type fakeReservedPorts struct {
	reserved     map[int]bool
	stopOK       bool
	stopped      bool
	started      bool
	exclusions   map[int]bool
	blocksOwnUse bool
	deleted      []int
}

func (fake *fakeReservedPorts) Reserved(port int) bool {
	if fake.exclusions[port] {
		return fake.blocksOwnUse
	}
	return fake.reserved[port]
}
func (fake *fakeReservedPorts) StopWinNAT() bool {
	fake.stopped = fake.stopOK
	return fake.stopOK
}
func (fake *fakeReservedPorts) StartWinNAT() bool {
	// A WinNAT restart drops its dynamic reservations.
	fake.started = true
	fake.reserved = map[int]bool{}
	return true
}
func (fake *fakeReservedPorts) AddExclusion(port int) bool {
	fake.exclusions[port] = true
	return true
}
func (fake *fakeReservedPorts) DeleteExclusion(port int) bool {
	delete(fake.exclusions, port)
	fake.deleted = append(fake.deleted, port)
	return true
}

func TestReleaseReservedPortsRestartsWinNATAndKeepsTheExclusion(t *testing.T) {
	fake := &fakeReservedPorts{reserved: map[int]bool{7890: true}, stopOK: true, exclusions: map[int]bool{}}
	if still := releaseReservedPorts([]int{7890, 9090}, fake); len(still) != 0 {
		t.Fatalf("ports still reserved: %v", still)
	}
	if !fake.stopped || !fake.started || !fake.exclusions[7890] || fake.exclusions[9090] {
		t.Fatalf("unexpected host actions: %+v", fake)
	}
}

func TestReleaseReservedPortsRemovesAnExclusionThatBlocksTheCore(t *testing.T) {
	fake := &fakeReservedPorts{reserved: map[int]bool{9090: true}, stopOK: true, exclusions: map[int]bool{}, blocksOwnUse: true}
	if still := releaseReservedPorts([]int{9090}, fake); len(still) != 0 {
		t.Fatalf("ports still reserved: %v", still)
	}
	if !reflect.DeepEqual(fake.deleted, []int{9090}) || fake.exclusions[9090] {
		t.Fatalf("blocking exclusion was kept: %+v", fake)
	}
}

func TestReleaseReservedPortsLeavesWinNATAloneWhenNothingIsReserved(t *testing.T) {
	fake := &fakeReservedPorts{reserved: map[int]bool{}, stopOK: true, exclusions: map[int]bool{}}
	releaseReservedPorts([]int{7890}, fake)
	if fake.stopped || fake.started {
		t.Fatal("WinNAT restarted without a reserved port")
	}
	fake = &fakeReservedPorts{reserved: map[int]bool{7890: true}, stopOK: false, exclusions: map[int]bool{}}
	if still := releaseReservedPorts([]int{7890}, fake); !reflect.DeepEqual(still, []int{7890}) || fake.started {
		t.Fatalf("a failed WinNAT stop must report the port: %v %+v", still, fake)
	}
}

func TestParseExcludedPortRangesIgnoresLocalizedHeaders(t *testing.T) {
	text := "\r\n协议 tcp 端口排除范围\r\n\r\n开始端口    结束端口\r\n----------    --------\r\n      7850        7949\r\n     50000       50059     *\r\n\r\n* - 管理的端口排除。\r\n"
	ranges := parseExcludedPortRanges(text)
	if !reflect.DeepEqual(ranges, []portRange{{7850, 7949}, {50000, 50059}}) {
		t.Fatalf("ranges: %+v", ranges)
	}
	if !portInRanges(7890, ranges) || portInRanges(9090, ranges) {
		t.Fatal("range membership is wrong")
	}
}
