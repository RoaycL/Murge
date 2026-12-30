package main

import (
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"regexp"
	"strings"
)

type coreReleaseSpec struct {
	APIBase     string
	OwnerRepo   string
	Tag         string
	AssetPrefix string
	AssetExact  string
	InnerName   string
}

type githubReleaseAsset struct {
	Name               string `json:"name"`
	Digest             string `json:"digest"`
	Size               int64  `json:"size"`
	BrowserDownloadURL string `json:"browser_download_url"`
}

// GitHub's release download host serves every asset of a release, plus the
// version.txt and checksums.txt the mihomo build workflows publish. Unlike
// api.github.com it has no 60-requests-per-hour anonymous limit, which proxy
// exit addresses shared by many users exhaust quickly.
const releaseDownloadHost = "https://github.com/"

// A rolling build name such as "alpha-smart-1a2b3c4" (written to version.txt
// by the release workflow). It becomes part of a file name, so stay strict.
var rollingBuildPattern = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`)

func releaseDownloadBase(spec coreReleaseSpec) string {
	return releaseDownloadHost + spec.OwnerRepo + "/releases/download/" + url.PathEscape(spec.Tag) + "/"
}

func readReleaseFile(client *http.Client, address string, limit int64) ([]byte, error) {
	request, err := http.NewRequest(http.MethodGet, address, nil)
	if err != nil {
		return nil, err
	}
	request.Header.Set("User-Agent", "murge-tun-service")
	response, err := client.Do(request)
	if err != nil {
		return nil, err
	}
	defer response.Body.Close()
	if response.StatusCode != http.StatusOK {
		return nil, fmt.Errorf("%s returned HTTP %d", releaseFileLabel(address), response.StatusCode)
	}
	body, err := io.ReadAll(io.LimitReader(response.Body, limit+1))
	if err != nil {
		return nil, err
	}
	if int64(len(body)) > limit {
		return nil, fmt.Errorf("%s is too large", releaseFileLabel(address))
	}
	return body, nil
}

func releaseFileLabel(address string) string {
	if index := strings.LastIndex(address, "/"); index >= 0 {
		return address[index+1:]
	}
	return address
}

// checksumFor reads `sha256sum` output ("<hex>  ./name" or "<hex> *name").
func checksumFor(sums []byte, name string) (string, bool) {
	for _, line := range strings.Split(string(sums), "\n") {
		fields := strings.Fields(line)
		if len(fields) != 2 {
			continue
		}
		file := strings.TrimPrefix(strings.TrimPrefix(fields[1], "*"), "./")
		digest := strings.ToLower(fields[0])
		if file == name && sha256Pattern.MatchString(digest) {
			return digest, true
		}
	}
	return "", false
}

// fetchReleaseDownloadAsset resolves a release asset and its published
// SHA-256 without the GitHub API. The size is unknown (0); the download
// enforces maxCoreBytes and the digest instead.
func fetchReleaseDownloadAsset(spec coreReleaseSpec, base string, client *http.Client) (githubReleaseAsset, error) {
	name := spec.AssetExact
	if spec.AssetPrefix != "" {
		body, err := readReleaseFile(client, base+"version.txt", 256)
		if err != nil {
			return githubReleaseAsset{}, err
		}
		build := strings.TrimSpace(string(body))
		if !rollingBuildPattern.MatchString(build) {
			return githubReleaseAsset{}, errors.New("version.txt does not name a build")
		}
		name = spec.AssetPrefix + build + ".zip"
	}
	if name == "" {
		return githubReleaseAsset{}, errors.New("release asset name is unknown")
	}
	sums, err := readReleaseFile(client, base+"checksums.txt", 1024*1024)
	if err != nil {
		return githubReleaseAsset{}, err
	}
	digest, ok := checksumFor(sums, name)
	if !ok {
		return githubReleaseAsset{}, fmt.Errorf("checksums.txt has no entry for %s", name)
	}
	return githubReleaseAsset{Name: name, Digest: digest, BrowserDownloadURL: base + url.PathEscape(name)}, nil
}

// describeReleaseFailure turns the common GitHub refusals into an actionable hint.
func describeReleaseFailure(err error) string {
	message := err.Error()
	switch {
	case strings.Contains(message, "HTTP 403"), strings.Contains(message, "HTTP 429"):
		return message + " (GitHub refused or rate-limited the request)"
	case strings.Contains(message, "HTTP 404"):
		return message + " (the release or file does not exist)"
	default:
		return message
	}
}
