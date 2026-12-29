package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"reflect"
	"strings"
	"testing"
)

const safeProfile = `mixed-port: 17890
allow-lan: false
mode: direct
log-level: info
ipv6: false
external-controller: 127.0.0.1:19090
secret: abababababababababababababababababababababababababababababababab
tun:
  enable: true
  device: Product TUN
  stack: mixed
  auto-route: true
  auto-detect-interface: true
  strict-route: false
  dns-hijack:
    - any:53
dns:
  enable: true
  enhanced-mode: fake-ip
  fake-ip-range: 198.18.0.1/16
  nameserver:
    - system
rules:
  - MATCH,DIRECT
`

// proxiedProfile is what the main process now submits: a real subscription's
// proxies, groups, providers and rules on top of the same structural boundary.
const proxiedProfile = `mixed-port: 17890
allow-lan: false
bind-address: 127.0.0.1
mode: rule
log-level: info
external-controller: 127.0.0.1:19090
secret: abababababababababababababababababababababababababababababababab
proxies:
  - name: node-a
    type: ss
    server: example.invalid
    port: 8388
    cipher: aes-128-gcm
    password: pw
proxy-groups:
  - name: PROXY
    type: select
    proxies:
      - node-a
      - DIRECT
proxy-providers:
  vendor:
    type: http
    url: https://example.invalid/sub.yaml
    path: ./providers/vendor.yaml
rule-providers:
  reject:
    type: http
    behavior: domain
    url: https://example.invalid/reject.yaml
    path: ./ruleset/reject.yaml
tun:
  enable: true
  device: Product TUN
  stack: mixed
  auto-route: true
  auto-detect-interface: true
  strict-route: false
  mtu: 9000
  dns-hijack:
    - any:53
dns:
  enable: true
  enhanced-mode: fake-ip
  fake-ip-range: 198.18.0.1/16
  nameserver:
    - 223.5.5.5
  fallback:
    - 1.1.1.1
rules:
  - RULE-SET,reject,REJECT
  - GEOIP,CN,DIRECT
  - MATCH,PROXY
`

func encodedStart(profile string) []byte {
	digest := sha256.Sum256([]byte(profile))
	data, _ := json.Marshal(serviceRequest{
		ProtocolVersion: protocolVersion, RequestID: "1", Operation: "start",
		SessionID: "8a86eb80-621f-4a73-8249-1e4455df80de",
		Profile:   profile, ProfileSHA256: hex.EncodeToString(digest[:]),
	})
	return data
}

func TestDecodeSafeStart(t *testing.T) {
	if _, err := decodeRequest(encodedStart(safeProfile)); err != nil {
		t.Fatal(err)
	}
}

func BenchmarkValidateLargeProfile(b *testing.B) {
	profile := strings.Replace(proxiedProfile, "  - MATCH,PROXY", strings.Repeat("  - DOMAIN,example.invalid,DIRECT\n", 10000)+"  - MATCH,PROXY", 1)
	b.ReportAllocs()
	for b.Loop() {
		if err := validateTunProfile(profile); err != nil {
			b.Fatal(err)
		}
	}
}

func TestStopRejectsFieldsItCannotApply(t *testing.T) {
	for _, field := range []string{`"version":"preview"`, `"proxyPort":7890`} {
		data := []byte(`{"protocolVersion":8,"requestId":"1","operation":"stop","sessionId":"` + staleSession + `",` + field + `}`)
		if _, err := decodeRequest(data); err == nil {
			t.Fatalf("ignored %s", field)
		}
	}
}

// A profile right at the byte limit is JSON-escaped on the wire (every newline
// becomes two bytes), so the request line is much longer than the profile.
// The request cap must leave room for that and leave the exact limit to the
// decoded profile check.
func TestDecodeProfileAtLimitDespiteJSONEscaping(t *testing.T) {
	padding := maxProfileBytes - len(safeProfile)
	profile := safeProfile + strings.Repeat("#\n", padding/2)
	if len(profile) > maxProfileBytes {
		t.Fatalf("test profile is %d bytes, over the limit", len(profile))
	}
	data := encodedStart(profile)
	if len(data) <= maxProfileBytes+4096 {
		t.Fatalf("request is only %d bytes; the test no longer exercises escaping", len(data))
	}
	if _, err := decodeRequest(data); err != nil {
		t.Fatal(err)
	}
	if _, err := decodeRequest(encodedStart(profile + strings.Repeat("#", maxProfileBytes))); err == nil {
		t.Fatal("expected a profile over the byte limit to be rejected")
	}
}

func TestDecodeSafeValidate(t *testing.T) {
	digest := sha256.Sum256([]byte(safeProfile))
	data, _ := json.Marshal(serviceRequest{
		ProtocolVersion: protocolVersion, RequestID: "4", Operation: "validate",
		Profile: safeProfile, ProfileSHA256: hex.EncodeToString(digest[:]),
	})
	if _, err := decodeRequest(data); err != nil {
		t.Fatal(err)
	}
}

func TestDecodeOfficialVersionInstall(t *testing.T) {
	data, _ := json.Marshal(serviceRequest{
		ProtocolVersion: protocolVersion, RequestID: "2", Operation: "install", Version: "v1.19.29", ProxyPort: 7890,
	})
	if _, err := decodeRequest(data); err != nil {
		t.Fatal(err)
	}
	data, _ = json.Marshal(serviceRequest{
		ProtocolVersion: protocolVersion, RequestID: "3", Operation: "install", Version: "latest",
	})
	if _, err := decodeRequest(data); err == nil {
		t.Fatal("accepted a non-version install target")
	}
	for _, channel := range []string{"preview", "smart"} {
		data, _ = json.Marshal(serviceRequest{
			ProtocolVersion: protocolVersion, RequestID: "4", Operation: "install", Version: channel,
		})
		if _, err := decodeRequest(data); err != nil {
			t.Fatalf("rejected trusted %s channel: %v", channel, err)
		}
	}
}

// The service must now accept real proxy content: that is the point of a TUN
// proxy. Only the structural boundary stays enforced.
func TestAcceptProxiedProfile(t *testing.T) {
	if _, err := decodeRequest(encodedStart(proxiedProfile)); err != nil {
		t.Fatalf("rejected a legitimate proxied profile: %v", err)
	}
}

func TestExtractListenerPortsFromValidatedProfile(t *testing.T) {
	profile := stringsReplaceOnce(proxiedProfile, "mode: rule", "mode: rule\nport: 7890\nsocks-port: 7891")
	ports, err := listenerPortsFromProfile(profile)
	if err != nil {
		t.Fatal(err)
	}
	expected := []int{17890, 7890, 7891, 19090}
	if !reflect.DeepEqual(ports, expected) {
		t.Fatalf("unexpected listener ports: %v", ports)
	}
}

// Content that used to be refused by the DIRECT-only policy is now allowed.
func TestAcceptProxyContentMutations(t *testing.T) {
	accepted := []struct {
		name        string
		replacement string
		original    string
	}{
		{"reject rule", "  - MATCH,REJECT", "  - MATCH,PROXY"},
		{"rule mode", "mode: rule", "mode: rule"},
		{"ipv6 enabled", "mode: rule\nipv6: true", "mode: rule"},
		{"strict route", "  strict-route: true", "  strict-route: false"},
		{"auto route off", "  auto-route: false", "  auto-route: true"},
		{"extra dns hijack", "    - any:53\n    - 198.18.0.2:53", "    - any:53"},
		{"custom fake-ip range", "  fake-ip-range: 28.0.0.1/8", "  fake-ip-range: 198.18.0.1/16"},
	}
	for _, row := range accepted {
		profile := stringsReplaceOnce(proxiedProfile, row.original, row.replacement)
		if _, err := decodeRequest(encodedStart(profile)); err != nil {
			t.Fatalf("%s: rejected legitimate content: %v", row.name, err)
		}
	}
}

// The non-negotiable structural boundary must still fail closed.
func TestRejectUnsafeProfileMutations(t *testing.T) {
	rejected := []struct {
		name        string
		original    string
		replacement string
	}{
		{"public bind-address", "bind-address: 127.0.0.1", "bind-address: 0.0.0.0"},
		{"tun enable malformed", "  enable: true", "  enable: invalid"},
		{"bad device", "  device: Product TUN", "  device: bad\\nname"},
		{"bad stack", "  stack: mixed", "  stack: hyper"},
		{"short secret", "secret: abababababababababababababababababababababababababababababababab", "secret: abc"},
		{"privileged port", "mixed-port: 17890", "mixed-port: 53"},
		{"redir inbound", "mode: rule", "mode: rule\nredir-port: 7892"},
		{"tproxy inbound", "mode: rule", "mode: rule\ntproxy-port: 7893"},
		{"extra listeners", "mode: rule", "mode: rule\nlisteners:\n  - name: in\n    type: http\n    port: 1080"},
		{"unauthenticated pipe controller", "mode: rule", "mode: rule\nexternal-controller-pipe: \\\\.\\pipe\\evil"},
		{"unauthenticated unix controller", "mode: rule", "mode: rule\nexternal-controller-unix: /tmp/evil.sock"},
		{"unauthenticated tls controller", "mode: rule", "mode: rule\nexternal-controller-tls: 0.0.0.0:9443"},
		{"external doh server", "mode: rule", "mode: rule\nexternal-doh-server: /dns-query"},
		{"external ui path", "mode: rule", "mode: rule\nexternal-ui: C:\\Windows\\Temp\\ui"},
		{"external ui download", "mode: rule", "mode: rule\nexternal-ui-url: https://attacker.invalid/ui.zip"},
		{"external ui name", "mode: rule", "mode: rule\nexternal-ui-name: evil"},
		{"tunnels inbound", "mode: rule", "mode: rule\ntunnels:\n  - tcp/udp,0.0.0.0:12345,10.0.0.5:22,node-a"},
		{"ntp clock write", "mode: rule", "mode: rule\nntp:\n  enable: true\n  server: 1.2.3.4\n  write-to-system: true"},
		{"controller cors", "mode: rule", "mode: rule\nexternal-controller-cors:\n  allow-origins:\n    - '*'\n  allow-private-network: true"},
		{"absolute provider path", "    path: ./ruleset/reject.yaml", "    path: C:\\Windows\\System32\\evil.dll"},
		{"traversing provider path", "    path: ./ruleset/reject.yaml", "    path: ../../../../Windows/System32/evil.dll"},
		{"all-dot provider segment", "    path: ./ruleset/reject.yaml", "    path: ...\\...\\Windows\\win.ini"},
		{"spaced all-dot provider segment", "    path: ./ruleset/reject.yaml", "    path: '... \\cache.yaml'"},
		{"rooted provider path", "    path: ./ruleset/reject.yaml", "    path: /Windows/System32/evil.dll"},
		{"drive relative provider path", "    path: ./ruleset/reject.yaml", "    path: C:evil.dll"},
		{"public dns bind", "  enhanced-mode: fake-ip", "  enhanced-mode: fake-ip\n  listen: 0.0.0.0:53"},
		{"hijack without dns", "  enable: true\n  enhanced-mode: fake-ip", "  enable: false\n  enhanced-mode: fake-ip"},
		{"invalid dns mode", "  enhanced-mode: fake-ip", "  enhanced-mode: invalid"},
	}
	for _, row := range rejected {
		profile := stringsReplaceOnce(proxiedProfile, row.original, row.replacement)
		if profile == proxiedProfile {
			t.Fatalf("%s: test fixture did not change (bad anchor %q)", row.name, row.original)
		}
		if _, err := decodeRequest(encodedStart(profile)); err == nil {
			t.Fatalf("%s: accepted an unsafe profile", row.name)
		}
	}
}

func TestAcceptExplicitLANAndControllerSettings(t *testing.T) {
	profile := stringsReplaceOnce(proxiedProfile, "allow-lan: false", "allow-lan: true")
	profile = stringsReplaceOnce(profile, "bind-address: 127.0.0.1", "bind-address: '*'")
	profile = stringsReplaceOnce(profile, "external-controller: 127.0.0.1:19090", "external-controller: 0.0.0.0:19090")
	if _, err := decodeRequest(encodedStart(profile)); err != nil {
		t.Fatalf("rejected explicitly enabled LAN/controller settings: %v", err)
	}
}

func TestAcceptManagedControllerPanel(t *testing.T) {
	profile := stringsReplaceOnce(proxiedProfile, "mode: rule", "mode: rule\nexternal-ui: ui\nexternal-ui-name: metacubexd\nexternal-ui-url: https://github.com/MetaCubeX/metacubexd/archive/refs/heads/gh-pages.zip")
	if _, err := decodeRequest(encodedStart(profile)); err != nil {
		t.Fatalf("rejected managed controller panel: %v", err)
	}
}

func TestAcceptDedicatedLoopbackProxyPorts(t *testing.T) {
	profile := stringsReplaceOnce(proxiedProfile, "mode: rule", "mode: rule\nport: 7890\nsocks-port: 7891")
	if _, err := decodeRequest(encodedStart(profile)); err != nil {
		t.Fatalf("rejected dedicated loopback proxy ports: %v", err)
	}
}

// clash-party DNS-takeover parity: a profile with no dns block (or an explicit
// enable: false) is legitimate as long as it does not hijack port 53.
func TestAcceptDisabledDnsWithoutHijack(t *testing.T) {
	noDns := stringsReplaceOnce(
		proxiedProfile,
		"dns:\n  enable: true\n  enhanced-mode: fake-ip\n  fake-ip-range: 198.18.0.1/16\n  nameserver:\n    - 223.5.5.5\n  fallback:\n    - 1.1.1.1\n",
		"",
	)
	noDns = stringsReplaceOnce(noDns, "  dns-hijack:\n    - any:53", "  dns-hijack: []")
	if _, err := decodeRequest(encodedStart(noDns)); err != nil {
		t.Fatalf("rejected a dns-less profile without hijack: %v", err)
	}

	explicitOff := stringsReplaceOnce(
		proxiedProfile,
		"  enable: true\n  enhanced-mode: fake-ip",
		"  enable: false",
	)
	explicitOff = stringsReplaceOnce(explicitOff, "  dns-hijack:\n    - any:53", "  dns-hijack: []")
	if _, err := decodeRequest(encodedStart(explicitOff)); err != nil {
		t.Fatalf("rejected a dns-disabled profile without hijack: %v", err)
	}
}

func TestAcceptDormantTunForPersistentCore(t *testing.T) {
	profile := stringsReplaceOnce(proxiedProfile, "  enable: true", "  enable: false")
	if _, err := decodeRequest(encodedStart(profile)); err != nil {
		t.Fatalf("rejected dormant TUN profile: %v", err)
	}
}

// A missing TUN/DNS block must fail closed rather than default to permissive.
func TestRejectMissingRequiredBlocks(t *testing.T) {
	minimal := `mixed-port: 17890
allow-lan: false
external-controller: 127.0.0.1:19090
secret: abababababababababababababababababababababababababababababababab
rules:
  - MATCH,DIRECT
`
	if _, err := decodeRequest(encodedStart(minimal)); err == nil {
		t.Fatal("accepted a profile with no tun block")
	}
}

// YAML-level smuggling must still be refused regardless of content policy.
func TestRejectYAMLTricks(t *testing.T) {
	alias := stringsReplaceOnce(proxiedProfile, "  device: Product TUN", "  device: &d Product TUN\n  extra: *d")
	if _, err := decodeRequest(encodedStart(alias)); err == nil {
		t.Fatal("accepted YAML aliases")
	}
	tagged := stringsReplaceOnce(proxiedProfile, "  device: Product TUN", "  device: !!python/object Product TUN")
	if _, err := decodeRequest(encodedStart(tagged)); err == nil {
		t.Fatal("accepted a custom YAML tag")
	}
	multi := proxiedProfile + "---\nmixed-port: 1\n"
	if _, err := decodeRequest(encodedStart(multi)); err == nil {
		t.Fatal("accepted multiple YAML documents")
	}
}

func TestRejectUnknownEnvelopeField(t *testing.T) {
	data := encodedStart(safeProfile)
	data = append(data[:len(data)-1], []byte(`,"executable":"cmd.exe"}`)...)
	if _, err := decodeRequest(data); err == nil {
		t.Fatal("accepted executable")
	}
}

func TestProviderContentRequestIsNarrowAndAllowlisted(t *testing.T) {
	data, _ := json.Marshal(serviceRequest{
		ProtocolVersion: protocolVersion, RequestID: "7", Operation: "provider-content",
		ProviderKind: "rule", ProviderName: "广告规则",
	})
	request, err := decodeRequest(data)
	if err != nil || request.ProviderName != "广告规则" {
		t.Fatalf("valid provider request was rejected: request=%+v err=%v", request, err)
	}
	data, _ = json.Marshal(serviceRequest{
		ProtocolVersion: protocolVersion, RequestID: "8", Operation: "provider-content",
		ProviderKind: "rule", ProviderName: "x", Profile: "forbidden",
	})
	if _, err := decodeRequest(data); err == nil {
		t.Fatal("provider request accepted unrelated privileged fields")
	}
}

func TestManagerReturnsProviderContent(t *testing.T) {
	manager := newSessionManager(&fakeRuntime{}, &memoryStore{})
	response := manager.Handle(serviceRequest{RequestID: "9", Operation: "provider-content", ProviderKind: "proxy", ProviderName: "Airport"})
	if response.Outcome != "content" || response.Content == nil || *response.Content != "proxy: Airport" {
		t.Fatalf("unexpected provider response: %+v", response)
	}
}

type fakeRuntime struct {
	nextPID    int
	live       bool
	stopErr    error
	inspectErr error
}

func (runtime *fakeRuntime) Start(string, string, string) (int, error) {
	runtime.live = true
	return runtime.nextPID, nil
}
func (runtime *fakeRuntime) Validate(string, string) error { return nil }
func (runtime *fakeRuntime) Install(string, int) error     { return nil }
func (runtime *fakeRuntime) ReadProvider(kind string, name string) (providerContent, error) {
	return providerContent{Text: kind + ": " + name, Format: "yaml", Source: "cache"}, nil
}
func (runtime *fakeRuntime) CoreOutput(int) string {
	return `level=error msg="External controller listen error: bind: forbidden"`
}
func (runtime *fakeRuntime) Stop(int) error {
	if runtime.stopErr != nil {
		return runtime.stopErr
	}
	runtime.live = false
	return nil
}
func (runtime *fakeRuntime) Inspect(int) (bool, error) { return runtime.live, runtime.inspectErr }

type memoryStore struct {
	owned    *ownedProcess
	writeErr error
}

func (store *memoryStore) Read() (*ownedProcess, error) { return store.owned, nil }
func (store *memoryStore) Write(value ownedProcess) error {
	if store.writeErr != nil {
		return store.writeErr
	}
	copy := value
	store.owned = &copy
	return nil
}
func (store *memoryStore) Clear() error { store.owned = nil; return nil }

func TestManagerRetainsOwnershipOnStopFailure(t *testing.T) {
	runtime := &fakeRuntime{nextPID: 42}
	store := &memoryStore{}
	manager := newSessionManager(runtime, store)
	start, _ := decodeRequest(encodedStart(safeProfile))
	if response := manager.Handle(start); response.Outcome != "running" {
		t.Fatalf("start: %s", response.Outcome)
	}
	runtime.stopErr = errors.New("timeout")
	response := manager.Handle(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "2", Operation: "stop", SessionID: start.SessionID})
	if response.Outcome != "stopping" || manager.owned == nil {
		t.Fatal("stop failure lost ownership")
	}
}

func TestReconcileConflictNeitherStartsSecondChildNorKillsReusedPID(t *testing.T) {
	runtime := &fakeRuntime{nextPID: 99, live: true, inspectErr: errors.New("executable mismatch")}
	store := &memoryStore{owned: &ownedProcess{SessionID: "8a86eb80-621f-4a73-8249-1e4455df80de", PID: 42}}
	manager := newSessionManager(runtime, store)
	if response := manager.Handle(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "1", Operation: "reconcile"}); response.Outcome != "conflict" {
		t.Fatalf("reconcile: %s", response.Outcome)
	}
	start, _ := decodeRequest(encodedStart(safeProfile))
	if response := manager.Handle(start); response.Outcome != "conflict" {
		t.Fatalf("start: %s", response.Outcome)
	}
	if response := manager.Handle(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "2", Operation: "stop", SessionID: store.owned.SessionID}); response.Outcome != "conflict" {
		t.Fatalf("stop: %s", response.Outcome)
	}
	if runtime.nextPID != 99 || !runtime.live {
		t.Fatal("conflict path mutated the process")
	}
}

func TestStartPersistenceAndStopFailureBlocksASecondChild(t *testing.T) {
	runtime := &fakeRuntime{nextPID: 42, stopErr: errors.New("cannot terminate")}
	store := &memoryStore{writeErr: errors.New("disk full")}
	manager := newSessionManager(runtime, store)
	start, _ := decodeRequest(encodedStart(safeProfile))
	if response := manager.Handle(start); response.Outcome != "stopping" {
		t.Fatalf("first start: %s", response.Outcome)
	}
	// No record reached disk. A liveness poll must not forget the live core
	// the failed emergency stop left behind.
	response := manager.Handle(serviceRequest{Operation: "reconcile"})
	if response.Outcome != "running" || response.PID == nil || *response.PID != 42 {
		t.Fatalf("lost unpersisted live child during reconcile: %+v", response)
	}
	runtime.nextPID = 99
	if response := manager.Handle(start); response.Outcome != "conflict" {
		t.Fatalf("second start: %s", response.Outcome)
	}
	if manager.owned == nil || manager.owned.PID != 42 {
		t.Fatal("uncertain child ownership was lost")
	}
	runtime.stopErr = nil
	if got := manager.Handle(serviceRequest{Operation: "stop", SessionID: start.SessionID}); got.Outcome != "stopped" || runtime.live {
		t.Fatalf("retry stop: %+v", got)
	}
}

func stringsReplaceOnce(value, old, replacement string) string {
	index := bytes.Index([]byte(value), []byte(old))
	if index < 0 {
		return value
	}
	return value[:index] + replacement + value[index+len(old):]
}

func TestCoreOutputReturnsTheLiveCoreLogTail(t *testing.T) {
	data, _ := json.Marshal(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "3", Operation: "core-output", Profile: "forbidden"})
	if _, err := decodeRequest(data); err == nil {
		t.Fatal("core-output accepted privileged fields")
	}
	manager := newSessionManager(&fakeRuntime{nextPID: 42}, &memoryStore{})
	if response := manager.Handle(serviceRequest{RequestID: "4", Operation: "core-output"}); response.Outcome != "failed" {
		t.Fatalf("core-output without an owned core: %+v", response)
	}
	start, _ := decodeRequest(encodedStart(safeProfile))
	if response := manager.Handle(start); response.Outcome != "running" {
		t.Fatalf("start: %s", response.Outcome)
	}
	data, _ = json.Marshal(serviceRequest{ProtocolVersion: protocolVersion, RequestID: "5", Operation: "core-output", SessionID: start.SessionID})
	request, err := decodeRequest(data)
	if err != nil {
		t.Fatalf("core-output rejected: %v", err)
	}
	response := manager.Handle(request)
	if response.Outcome != "content" || response.Content == nil || !strings.Contains(*response.Content, "External controller listen error") ||
		*response.ContentFormat != "text" || *response.ContentSource != "inline" || response.SessionID != nil {
		t.Fatalf("unexpected core-output response: %+v", response)
	}
}
