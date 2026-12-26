package main

import (
	"bytes"
	"errors"
	"io"
	"os"
	"path/filepath"
	"runtime"
	"syscall"
	"time"
)

func writePrivateFile(path string, data []byte) error {
	return writeAtomic(path, bytes.NewReader(data), 5)
}

func copyFileAtomic(source, destination string) error {
	input, err := os.Open(source)
	if err != nil {
		return err
	}
	defer input.Close()
	return writeAtomic(destination, input, imageAttempts)
}

// Only the writer owns its staging file. A concurrent write cannot unlink it,
// and a failed rename never consumes a caller's rollback image.
func writeAtomic(path string, data io.Reader, attempts int) error {
	if info, err := os.Lstat(path); err == nil && info.IsDir() {
		return &os.PathError{Op: "write", Path: path, Err: syscall.EISDIR}
	}
	file, err := os.CreateTemp(filepath.Dir(path), ".write-*")
	if err != nil {
		return err
	}
	defer os.Remove(file.Name())
	if _, err = io.Copy(file, data); err == nil {
		err = file.Sync()
	}
	if err = errors.Join(err, file.Close()); err != nil {
		return err
	}
	return replaceFile(os.Rename, file.Name(), path, attempts)
}

// SCM can report Stopped before Windows releases the executable image.
const imageAttempts = 20

func replaceFile(operation func(string, string) error, source, path string, attempts int) error {
	for attempt := 1; ; attempt++ {
		err := operation(source, path)
		// Windows reports an image lock as access denied or a sharing/lock violation.
		if err == nil || attempt >= attempts || runtime.GOOS != "windows" ||
			!(errors.Is(err, os.ErrPermission) || errors.Is(err, syscall.Errno(32)) || errors.Is(err, syscall.Errno(33))) {
			return err
		}
		if info, statErr := os.Lstat(path); statErr == nil && info.IsDir() {
			return err
		}
		time.Sleep(time.Duration(min(attempt, 5)) * 50 * time.Millisecond)
	}
}
