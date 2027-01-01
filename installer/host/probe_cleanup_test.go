//go:build windows

package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"golang.org/x/sys/windows"
)

// Simulate a scanner which allows the test executable to run but prevents
// unlinking it until inspection finishes. No production profile or registry.
func holdProbeFile(name string) (windows.Handle, error) {
	return windows.CreateFile(ptr(long(name)), windows.GENERIC_READ,
		windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE, nil, windows.OPEN_EXISTING, windows.FILE_ATTRIBUTE_NORMAL, 0)
}

func TestRealLauncherProbeLocked(t *testing.T) {
	if os.Getenv("PURETUNE_TEST_BUNDLE") != "1" {
		t.Skip("packaged launcher required")
	}
	dir, _ := os.Getwd()
	launcher := join(dir, "..", "build", appExe)
	old := version
	defer func() { version = old }()
	version = strings.TrimSuffix(fileVersion(launcher), ".0")
	d := join(t.TempDir(), "Program Files", "PureTune")
	work := join(d, journalName)
	if err := os.MkdirAll(work, 0700); err != nil {
		t.Fatal(err)
	}
	if err := copyFile(launcher, join(d, appExe), nil); err != nil {
		t.Fatal(err)
	}
	put(t, join(work, "owner"), product)
	done := make(chan error, 1)
	go func() { done <- probePlayer(d) }()
	ticker := time.NewTicker(3 * time.Millisecond)
	defer ticker.Stop()
	var h windows.Handle
	held := false
	defer func() {
		if h != 0 {
			windows.CloseHandle(h)
		}
	}()
	for {
		select {
		case <-ticker.C:
			if held {
				continue
			}
			files, err := filepath.Glob(join(work, "probe-*", "Runtime", "*", appExe))
			if err != nil {
				t.Fatal(err)
			}
			for _, file := range files {
				if handle, e := holdProbeFile(file); e == nil {
					h = handle
					held = true
					break
				}
			}
		case err := <-done:
			if err != nil {
				t.Fatalf("lock acquired=%t, startup result: %v", held, err)
			}
			if !held {
				t.Fatal("probe finished before test acquired a handle")
			}
			if exists(join(d, "Data")) {
				t.Fatal("real data touched")
			}
			released := make(chan error, 1)
			go func(handle windows.Handle) {
				time.Sleep(135 * time.Millisecond)
				released <- windows.CloseHandle(handle)
			}(h)
			h = 0
			cleanup := discardJournal(work)
			if closeErr := <-released; closeErr != nil {
				t.Fatal(closeErr)
			}
			if cleanup != nil || exists(work) {
				t.Fatalf("probe left residue: %v", cleanup)
			}
			return
		}
	}
}

func TestUpgradeProbeCleanupBusy(t *testing.T) {
	o := fixture(t)
	version = "1.2.12"
	runInstall(t, o)
	data := join(o.actualData(), "settings.json")
	put(t, data, "user state")
	old := checksum(join(o.dir, appExe))
	version = "1.2.13"
	put(t, join(source, appExe), strings.Repeat("B", 1100000))
	digest = checksum(join(source, appExe))
	var h windows.Handle
	defer func() {
		if h != 0 {
			windows.CloseHandle(h)
		}
	}()
	work := join(o.dir, journalName)
	startupCheck = func(d string) error {
		tmp, err := os.MkdirTemp(work, "probe-")
		if err != nil {
			return err
		}
		path := join(tmp, "Runtime", "Standard")
		if err = os.MkdirAll(path, 0700); err != nil {
			return err
		}
		file := join(path, appExe)
		if err = os.WriteFile(file, []byte("test"), 0600); err != nil {
			return err
		}
		h, err = holdProbeFile(file)
		if err != nil {
			return err
		}
		return nil // successful self-check, handle still open
	}
	err := doInstall(o, func(int, string) {})
	if err != nil {
		t.Fatalf("install: %v; rolled back=%t, owner=%t, journal=%t, state=%t", err, checksum(join(o.dir, appExe)) == old, exists(join(work, "owner")), exists(work), exists(join(work, "state.json")))
	}
	if h == 0 || checksum(join(o.dir, appExe)) != digest || read(t, data) != "user state" {
		t.Fatal("unexpected upgrade state")
	}
	if !exists(join(work, "owner")) || exists(join(work, "state.json")) {
		t.Fatal("cleanup must be resumable without rollback")
	}
	windows.CloseHandle(h)
	h = 0
	if err = recoverInstall(o.dir); err != nil {
		t.Fatal(err)
	}
	if exists(work) || read(t, data) != "user state" || checksum(join(o.dir, appExe)) != digest {
		t.Fatal("deferred cleanup affected upgrade")
	}
}

func TestLegacyProbeResidue(t *testing.T) {
	for _, tc := range []string{"Standard", "Compatible", "extra", "bad-owner", "state", "fake-probe", "other-file"} {
		t.Run(tc, func(t *testing.T) {
			d := t.TempDir()
			work := join(d, journalName)
			probe := "probe-3387960855"
			if tc == "fake-probe" {
				probe = "probe-personal"
			}
			mode := "Standard"
			if tc == "Compatible" {
				mode = tc
			}
			path := join(probe, "Runtime", mode, appExe)
			if tc == "other-file" {
				path = join(probe, "Runtime", mode, "notes.txt")
			}
			if err := os.MkdirAll(filepath.Dir(join(work, path)), 0700); err != nil {
				t.Fatal(err)
			}
			put(t, join(work, path), "preserve me")
			if tc == "extra" {
				put(t, join(work, "private.txt"), "keep")
			}
			if tc == "bad-owner" {
				put(t, join(work, "owner"), "unrelated")
			}
			if tc == "state" {
				put(t, join(work, "state.json"), "{}")
			}
			err := recoverInstall(d)
			residues, _ := filepath.Glob(join(d, ".PureTune-probe-residue-*"))
			if tc == "Standard" || tc == "Compatible" {
				if err != nil || exists(work) || len(residues) != 1 || read(t, join(residues[0], path)) != "preserve me" {
					t.Fatalf("failed to safely preserve legacy probe: %v", err)
				}
			} else if err == nil || len(residues) != 0 || read(t, join(work, path)) != "preserve me" {
				t.Fatal("unknown directory was changed")
			}
		})
	}
}
