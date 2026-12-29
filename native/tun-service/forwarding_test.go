package main

import (
	"encoding/json"
	"errors"
	"testing"
)

type fakeForwardingHost struct {
	adapters   []netAdapter
	forwarding map[uint64]bool
	failSet    map[uint64]bool
	sets       []string
	rule       string
	ruleErr    error
}

func (host *fakeForwardingHost) AllowInbound(program string) error {
	if host.ruleErr != nil {
		return host.ruleErr
	}
	host.rule = program
	return nil
}

func (host *fakeForwardingHost) RemoveInbound() error {
	if host.ruleErr != nil {
		return host.ruleErr
	}
	host.rule = ""
	return nil
}

func newFakeForwardingHost(adapters ...netAdapter) *fakeForwardingHost {
	return &fakeForwardingHost{adapters: adapters, forwarding: map[uint64]bool{}, failSet: map[uint64]bool{}}
}

func (host *fakeForwardingHost) Adapters() ([]netAdapter, error) { return host.adapters, nil }

func (host *fakeForwardingHost) present(luid uint64) bool {
	for _, adapter := range host.adapters {
		if adapter.LUID == luid {
			return true
		}
	}
	return false
}

func (host *fakeForwardingHost) Forwarding(luid uint64) (bool, error) {
	if !host.present(luid) {
		return false, errAdapterGone
	}
	return host.forwarding[luid], nil
}

func (host *fakeForwardingHost) SetForwarding(luid uint64, enabled bool) error {
	if !host.present(luid) {
		return errAdapterGone
	}
	if host.failSet[luid] {
		return errors.New("access denied")
	}
	host.forwarding[luid] = enabled
	state := "off"
	if enabled {
		state = "on"
	}
	host.sets = append(host.sets, state)
	return nil
}

var (
	ethernet = netAdapter{Name: "以太网", LUID: 1, Up: true, Physical: true, HasGateway: true}
	wifiDown = netAdapter{Name: "WLAN", LUID: 2, Up: false, Physical: true, HasGateway: true}
	hyperV   = netAdapter{Name: "vEthernet", LUID: 3, Up: true, Physical: true, HasGateway: false}
	tunCard  = netAdapter{Name: "Murge TUN", LUID: 9, Up: true}
)

func TestForwardingNeedsDesireDeviceAndAdapter(t *testing.T) {
	host := newFakeForwardingHost(ethernet, wifiDown, hyperV)
	keeper := newForwardingKeeper(host)
	keeper.SetDevice("Murge TUN", `C:\\core.exe`)
	if status := keeper.SetDesired(true); status.TunPresent || len(status.Interfaces) != 0 || len(host.sets) != 0 {
		t.Fatalf("forwarding applied without a TUN adapter: %+v %v", status, host.sets)
	}
	host.adapters = append(host.adapters, tunCard)
	keeper.Tick()
	if !host.forwarding[1] || !host.forwarding[9] || host.forwarding[2] || host.forwarding[3] {
		t.Fatalf("wrong adapters forwarded: %v", host.forwarding)
	}
	status := keeper.Status()
	if !status.TunPresent || len(status.Interfaces) != 2 || status.Interfaces[0].Role != "lan" || !status.Interfaces[1].Managed {
		t.Fatalf("unexpected status: %+v", status)
	}
}

func TestForwardingReappliesToARecreatedAdapterAndRestores(t *testing.T) {
	host := newFakeForwardingHost(ethernet, tunCard)
	keeper := newForwardingKeeper(host)
	keeper.SetDevice("murge tun", `C:\\core.exe`)
	keeper.SetDesired(true)
	// mihomo recreated the adapter: forwarding starts off again.
	host.forwarding[9] = false
	keeper.Tick()
	if !host.forwarding[9] {
		t.Fatal("recreated TUN adapter was not re-enabled")
	}
	// TUN switched off: the adapter disappears, the LAN side is restored.
	host.adapters = []netAdapter{ethernet}
	keeper.Tick()
	if host.forwarding[1] {
		t.Fatal("LAN forwarding was left on without a TUN adapter")
	}
	if len(keeper.managed) != 0 {
		t.Fatalf("managed adapters left behind: %v", keeper.managed)
	}
}

func TestForwardingNeverUndoesAManualSetting(t *testing.T) {
	host := newFakeForwardingHost(ethernet, tunCard)
	host.forwarding[1] = true // the user ran Set-NetIPInterface before
	keeper := newForwardingKeeper(host)
	keeper.SetDevice("Murge TUN", `C:\\core.exe`)
	keeper.SetDesired(true)
	keeper.SetDesired(false)
	if !host.forwarding[1] {
		t.Fatal("a forwarding flag the keeper did not set was switched off")
	}
	if host.forwarding[9] {
		t.Fatal("the keeper's own TUN forwarding was not restored")
	}
}

func TestForwardingClearDeviceRestoresButKeepsDesire(t *testing.T) {
	host := newFakeForwardingHost(ethernet, tunCard)
	keeper := newForwardingKeeper(host)
	keeper.SetDevice("Murge TUN", `C:\\core.exe`)
	keeper.SetDesired(true)
	keeper.ClearDevice()
	if host.forwarding[1] || host.forwarding[9] {
		t.Fatalf("forwarding survived the stop: %v", host.forwarding)
	}
	keeper.SetDevice("Murge TUN", `C:\\core.exe`)
	if !host.forwarding[1] || !host.forwarding[9] {
		t.Fatal("next session did not re-apply the remembered 网关模式")
	}
}

func TestForwardingFirewallRuleFollowsDesireAndCore(t *testing.T) {
	host := newFakeForwardingHost(ethernet, tunCard)
	keeper := newForwardingKeeper(host)
	keeper.SetDevice("Murge TUN", `C:\\core.exe`)
	if host.rule != "" {
		t.Fatal("rule added before 网关模式 was wanted")
	}
	if status := keeper.SetDesired(true); !status.Firewall || host.rule != `C:\\core.exe` {
		t.Fatalf("rule not added: %+v %q", status, host.rule)
	}
	keeper.SetDevice("Murge TUN", `C:\\versions\\core.exe`)
	if host.rule != `C:\\versions\\core.exe` {
		t.Fatalf("rule did not follow the new core: %q", host.rule)
	}
	keeper.ClearDevice()
	if host.rule != "" {
		t.Fatal("rule survived the core stop")
	}
	keeper.SetDevice("Murge TUN", `C:\\core.exe`)
	keeper.SetDesired(false)
	if host.rule != "" {
		t.Fatal("rule survived switching 网关模式 off")
	}
}

func TestFirewallRuleAlsoServesAllowLan(t *testing.T) {
	host := newFakeForwardingHost(ethernet)
	keeper := newForwardingKeeper(host)
	keeper.SetLANProxy(true)
	if host.rule != "" {
		t.Fatal("rule added without a running core")
	}
	keeper.SetDevice("Murge TUN", `C:\\core.exe`)
	if host.rule != `C:\\core.exe` {
		t.Fatal("allow-lan did not get the rule")
	}
	if len(host.sets) != 0 {
		t.Fatal("allow-lan alone must not switch forwarding on")
	}
	keeper.SetDesired(true)
	keeper.SetDesired(false)
	if host.rule == "" {
		t.Fatal("turning 网关模式 off removed the rule allow-lan still needs")
	}
	keeper.SetLANProxy(false)
	if host.rule != "" {
		t.Fatal("rule survived both switches off")
	}
}

func TestForwardingReportsFailures(t *testing.T) {
	host := newFakeForwardingHost(ethernet, tunCard)
	host.failSet[1] = true
	keeper := newForwardingKeeper(host)
	keeper.SetDevice("Murge TUN", `C:\\core.exe`)
	status := keeper.SetDesired(true)
	if status.Error == "" || status.Interfaces[0].Forwarding {
		t.Fatalf("failure not reported: %+v", status)
	}
}

func TestDisableRetriesOnlyFailedRestores(t *testing.T) {
	host := newFakeForwardingHost(ethernet, tunCard)
	keeper := newForwardingKeeper(host)
	keeper.SetDevice(tunCard.Name, "core.exe")
	keeper.SetDesired(true)
	host.failSet[ethernet.LUID] = true
	if got := keeper.SetDesired(false); got.Error == "" || !host.forwarding[ethernet.LUID] || host.forwarding[tunCard.LUID] {
		t.Fatalf("partial cleanup not reported: %+v %v", got, host.forwarding)
	}
	host.failSet[ethernet.LUID] = false
	host.forwarding[tunCard.LUID] = true // now manually enabled
	keeper.Tick()
	if host.forwarding[ethernet.LUID] || !host.forwarding[tunCard.LUID] {
		t.Fatalf("retry must restore only the failed adapter: %v", host.forwarding)
	}
}

func TestLANProxyRetriesFirewallWithoutGateway(t *testing.T) {
	host := newFakeForwardingHost()
	keeper := newForwardingKeeper(host)
	keeper.SetDevice("", "core.exe")
	for _, enabled := range []bool{true, false} {
		host.ruleErr = errors.New("host busy")
		if got := keeper.SetLANProxy(enabled); got.Error == "" {
			t.Fatal("missing firewall failure")
		}
		host.ruleErr = nil
		keeper.Tick()
		if (host.rule != "") != enabled {
			t.Fatalf("retry enabled=%v left rule %q", enabled, host.rule)
		}
	}
}

func TestForwardingOperationRoundTrip(t *testing.T) {
	host := newFakeForwardingHost(ethernet, tunCard)
	manager := newSessionManager(&fakeRuntime{}, &memoryStore{})
	unsupported := manager.Handle(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "1", Operation: "forwarding", Forwarding: "enable"})
	if unsupported.Outcome != "failed" {
		t.Fatalf("expected failure without a keeper, got %+v", unsupported)
	}
	manager.forwarding = newForwardingKeeper(host)
	manager.forwarding.SetDevice("Murge TUN", "")
	response := manager.Handle(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "2", Operation: "forwarding", Forwarding: "enable"})
	if response.Outcome != "forwarding" || response.Content == nil || response.ContentFormat == nil || *response.ContentFormat != "json" {
		t.Fatalf("unexpected response: %+v", response)
	}
	var status forwardingStatus
	if err := json.Unmarshal([]byte(*response.Content), &status); err != nil || !status.Desired || len(status.Interfaces) != 2 {
		t.Fatalf("bad status payload %q: %v", *response.Content, err)
	}
}

func TestForwardingRequestDecoding(t *testing.T) {
	for _, row := range []struct {
		body string
		ok   bool
	}{
		{`{"protocolVersion":8,"requestId":"1","operation":"forwarding","forwarding":"enable"}`, true},
		{`{"protocolVersion":8,"requestId":"1","operation":"forwarding","forwarding":"status"}`, true},
		{`{"protocolVersion":8,"requestId":"1","operation":"forwarding","forwarding":"lan-proxy-on"}`, true},
		{`{"protocolVersion":8,"requestId":"1","operation":"forwarding"}`, false},
		{`{"protocolVersion":8,"requestId":"1","operation":"forwarding","forwarding":"以太网"}`, false},
		{`{"protocolVersion":8,"requestId":"1","operation":"status","forwarding":"enable"}`, false},
		{`{"protocolVersion":8,"requestId":"1","operation":"forwarding","forwarding":"enable","providerName":"x"}`, false},
	} {
		_, err := decodeRequest([]byte(row.body))
		if (err == nil) != row.ok {
			t.Fatalf("%s: err=%v", row.body, err)
		}
	}
}

func TestTunDeviceFromProfile(t *testing.T) {
	if got := tunDeviceFromProfile("tun:\n  enable: false\n  device: Murge TUN\n"); got != "Murge TUN" {
		t.Fatalf("got %q", got)
	}
	if got := tunDeviceFromProfile("tun:\n  device: \"../x\"\n"); got != "" {
		t.Fatalf("unsafe device accepted: %q", got)
	}
}
