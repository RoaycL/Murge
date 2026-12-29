package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
)

type fileOwnershipStore struct{ path string }

func (store fileOwnershipStore) Read() (*ownedProcess, error) {
	data, err := os.ReadFile(store.path)
	if errors.Is(err, os.ErrNotExist) {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	var owned ownedProcess
	decoder := json.NewDecoder(bytes.NewReader(data))
	decoder.DisallowUnknownFields()
	if err := decoder.Decode(&owned); err != nil {
		return nil, fmt.Errorf("%w: %v", errOwnershipCorrupt, err)
	}
	if err := ensureJSONEOF(decoder); err != nil {
		return nil, fmt.Errorf("%w: %v", errOwnershipCorrupt, err)
	}
	if !uuidPattern.MatchString(owned.SessionID) || owned.PID <= 0 {
		return nil, fmt.Errorf("%w: invalid fields", errOwnershipCorrupt)
	}
	return &owned, nil
}

func (store fileOwnershipStore) Write(owned ownedProcess) error {
	data, err := json.Marshal(owned)
	if err != nil {
		return err
	}
	return writePrivateFile(store.path, data)
}

func (store fileOwnershipStore) Clear() error {
	// Keep the record as a retry marker until the profile is gone.
	for _, path := range []string{filepath.Join(filepath.Dir(store.path), "session.yaml"), store.path} {
		if err := os.Remove(path); err != nil && !errors.Is(err, os.ErrNotExist) {
			return err
		}
	}
	return nil
}

func ownershipStoreFor(directory string) fileOwnershipStore {
	return fileOwnershipStore{path: filepath.Join(directory, "ownership.json")}
}

// staleOwnership decides whether a record left behind by a STOPPED service may
// be discarded. The service's job object kills its core when the service ends,
// so only a process that is still verifiably our core keeps the record.
func staleOwnership(record *ownedProcess, readErr error, isOurCore func(pid int) (bool, error)) bool {
	if errors.Is(readErr, errOwnershipCorrupt) {
		return true
	}
	if readErr != nil || record == nil {
		return false
	}
	ours, err := isOurCore(record.PID)
	return err == nil && !ours
}
