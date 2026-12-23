package main

import (
	"os"
	"time"
)

func writePrivateFile(path string, data []byte) error {
	temporary := path + ".tmp"
	_ = os.Remove(temporary)
	file, err := os.OpenFile(temporary, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return err
	}
	if _, err = file.Write(data); err == nil {
		err = file.Sync()
	}
	closeErr := file.Close()
	if err != nil {
		_ = os.Remove(temporary)
		return err
	}
	if closeErr != nil {
		_ = os.Remove(temporary)
		return closeErr
	}
	return renameWithRetry(temporary, path)
}

// renameWithRetry replaces path, absorbing the short sharing violations an
// antivirus scan or backup reader causes on Windows right after a write.
func renameWithRetry(temporary, path string) error {
	var err error
	for attempt := 0; attempt < 5; attempt++ {
		if err = os.Rename(temporary, path); err == nil {
			return nil
		}
		time.Sleep(time.Duration(attempt+1) * 50 * time.Millisecond)
	}
	_ = os.Remove(temporary)
	return err
}
