package main

import (
	"archive/zip"
	"bytes"
	"crypto/sha256"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"testing"
)

func TestExtractCoreCommitsOnlyOneCompleteImage(t *testing.T) {
	const name = "mihomo.exe"
	for _, tc := range []struct {
		name    string
		entries []string
	}{
		{"valid", []string{"new image"}},
		{"bad CRC", []string{"new image"}},
		{"empty", []string{""}},
		{"duplicate", []string{"new image", "second image"}},
		{"missing", nil},
	} {
		t.Run(tc.name, func(t *testing.T) {
			var buf bytes.Buffer
			archive := zip.NewWriter(&buf)
			for _, body := range tc.entries {
				w, err := archive.CreateHeader(&zip.FileHeader{Name: name, Method: zip.Store})
				if err != nil {
					t.Fatal(err)
				}
				if _, err := w.Write([]byte(body)); err != nil {
					t.Fatal(err)
				}
			}
			if err := archive.Close(); err != nil {
				t.Fatal(err)
			}
			if tc.name == "bad CRC" {
				buf.Bytes()[bytes.Index(buf.Bytes(), []byte("new image"))] ^= 1
			}
			dir := t.TempDir()
			source, dest := filepath.Join(dir, "core.zip"), filepath.Join(dir, "core.exe")
			if err := os.WriteFile(source, buf.Bytes(), 0600); err != nil {
				t.Fatal(err)
			}
			want := "old image"
			if err := os.WriteFile(dest, []byte(want), 0600); err != nil {
				t.Fatal(err)
			}
			digest, err := extractCore(source, name, dest)
			if tc.name == "valid" {
				want = tc.entries[0]
				if err != nil || digest != fmt.Sprintf("%x", sha256.Sum256([]byte(want))) {
					t.Fatalf("unexpected digest %q, error %v", digest, err)
				}
			} else if err == nil || digest != "" || (tc.name == "bad CRC" && !errors.Is(err, zip.ErrChecksum)) {
				t.Fatalf("invalid archive returned digest %q, error %v", digest, err)
			}
			if got, err := os.ReadFile(dest); err != nil || string(got) != want {
				t.Fatalf("core.exe = %q, want %q, error %v", got, want, err)
			}
		})
	}
}
