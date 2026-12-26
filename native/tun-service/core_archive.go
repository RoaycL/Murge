package main

import (
	"archive/zip"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"io"
)

const maxCoreBytes = 128 * 1024 * 1024

// Both bundled and downloaded archives have already passed their pinned digest check.
func extractCore(archivePath, innerName, destination string) (string, error) {
	archive, err := zip.OpenReader(archivePath)
	if err != nil {
		return "", err
	}
	defer archive.Close()

	var entry *zip.File
	for _, candidate := range archive.File {
		if candidate.Name != innerName {
			continue
		}
		if entry != nil {
			return "", errors.New("duplicate mihomo archive entry")
		}
		entry = candidate
	}
	if entry == nil || !entry.Mode().IsRegular() || entry.UncompressedSize64 == 0 || entry.UncompressedSize64 > maxCoreBytes {
		return "", errors.New("mihomo archive entry is invalid")
	}
	reader, err := entry.Open()
	if err != nil {
		return "", err
	}
	defer reader.Close()

	// Read through EOF so archive/zip checks the declared size and CRC before
	// writeAtomic can replace the old image. Hash those same bytes in one pass.
	hash := sha256.New()
	if err := writeAtomic(destination, io.TeeReader(reader, hash), imageAttempts); err != nil {
		return "", err
	}
	return hex.EncodeToString(hash.Sum(nil)), nil
}
