package main

import (
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
)

func releaseFileServer(t *testing.T, files map[string]string) *httptest.Server {
	t.Helper()
	server := httptest.NewServer(http.HandlerFunc(func(writer http.ResponseWriter, request *http.Request) {
		name := request.URL.Path[strings.LastIndex(request.URL.Path, "/")+1:]
		body, ok := files[name]
		if !ok {
			http.NotFound(writer, request)
			return
		}
		_, _ = writer.Write([]byte(body))
	}))
	t.Cleanup(server.Close)
	return server
}

func TestReleaseDownloadFallbackResolvesRollingSmartBuild(t *testing.T) {
	digest := strings.Repeat("ab", 32)
	server := releaseFileServer(t, map[string]string{
		"version.txt": "alpha-smart-1a2b3c4\n",
		"checksums.txt": strings.Repeat("cd", 32) + "  ./mihomo-windows-amd64-v1-go120-alpha-smart-1a2b3c4.zip\n" +
			strings.ToUpper(digest) + "  ./mihomo-windows-amd64-v2-go120-alpha-smart-1a2b3c4.zip\n",
	})
	spec := coreReleaseSpec{
		OwnerRepo: "vernesong/mihomo", Tag: "Prerelease-Alpha",
		AssetPrefix: "mihomo-windows-amd64-v2-go120-", InnerName: "mihomo-windows-amd64-v2-go120.exe",
	}
	asset, err := fetchReleaseDownloadAsset(spec, server.URL+"/vernesong/mihomo/releases/download/Prerelease-Alpha/", server.Client())
	if err != nil {
		t.Fatal(err)
	}
	if asset.Name != "mihomo-windows-amd64-v2-go120-alpha-smart-1a2b3c4.zip" || asset.Digest != digest || asset.Size != 0 ||
		!strings.HasSuffix(asset.BrowserDownloadURL, "/Prerelease-Alpha/"+asset.Name) {
		t.Fatalf("unexpected asset: %+v", asset)
	}
}

func TestReleaseDownloadFallbackResolvesExactAsset(t *testing.T) {
	digest := strings.Repeat("0f", 32)
	server := releaseFileServer(t, map[string]string{
		"checksums.txt": digest + " *mihomo-windows-amd64-v1.19.30.zip\n",
	})
	spec := coreReleaseSpec{OwnerRepo: "MetaCubeX/mihomo", Tag: "v1.19.30", AssetExact: "mihomo-windows-amd64-v1.19.30.zip"}
	asset, err := fetchReleaseDownloadAsset(spec, server.URL+"/", server.Client())
	if err != nil || asset.Digest != digest {
		t.Fatalf("asset=%+v err=%v", asset, err)
	}
}

func TestReleaseDownloadFallbackRejectsUnsafeOrMissingEntries(t *testing.T) {
	spec := coreReleaseSpec{OwnerRepo: "vernesong/mihomo", Tag: "Prerelease-Alpha", AssetPrefix: "mihomo-windows-arm64-"}
	cases := map[string]map[string]string{
		"path in build name": {"version.txt": "../evil", "checksums.txt": ""},
		"no checksum entry":  {"version.txt": "alpha-smart-1a2b3c4", "checksums.txt": strings.Repeat("ab", 32) + "  ./other.zip\n"},
		"bad digest":         {"version.txt": "alpha-smart-1a2b3c4", "checksums.txt": "xyz  ./mihomo-windows-arm64-alpha-smart-1a2b3c4.zip\n"},
		"missing files":      {},
	}
	for name, files := range cases {
		server := releaseFileServer(t, files)
		if _, err := fetchReleaseDownloadAsset(spec, server.URL+"/", server.Client()); err == nil {
			t.Fatalf("%s: expected an error", name)
		}
	}
}

func TestReleaseFailureNamesGitHubRateLimit(t *testing.T) {
	server := httptest.NewServer(http.HandlerFunc(func(writer http.ResponseWriter, _ *http.Request) {
		writer.WriteHeader(http.StatusForbidden)
	}))
	defer server.Close()
	_, err := readReleaseFile(server.Client(), server.URL+"/version.txt", 256)
	if err == nil || !strings.Contains(describeReleaseFailure(err), "rate-limited") {
		t.Fatalf("unexpected error: %v", err)
	}
}
