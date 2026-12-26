package main

import (
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"golang.org/x/sys/windows"
)

// Optional end-to-end exercise with four genuine offline player executables
// (no accounts or real data). An existing-instance mutex makes each old WPF
// client exit before building a player, network clients or the audio engine.
func TestFourReleases(t *testing.T) {
	dir := os.Getenv("PURETUNE_QA_LAUNCHERS")
	if dir == "" {
		t.Skip("provide verified local player binaries for the historical matrix")
	}
	mutex, _ := windows.CreateMutex(nil, false, ptr("Local\\PureTune_SingleInstance_Mutex_v1"))
	if mutex == 0 {
		t.Fatal("instance gate unavailable")
	}
	defer windows.CloseHandle(mutex)
	releases := []string{"1.2.55", "1.2.56", "1.2.59", "1.2.60"}
	for _, target := range []int{1, 2} {
		t.Run(releases[target], func(t *testing.T) {
			o := fixture(t)
			o.desktop, o.menu = false, false
			o.data = join(filepath.Dir(source), "测试库")
			var snapshots []string
			for i, v := range releases {
				version = v
				stamp = fmt.Sprintf("20261224-13140%d.000", i)
				if e := copyFile(join(dir, v+".exe"), join(source, appExe), nil); e != nil {
					t.Fatal(e)
				}
				if compare(fileVersion(join(source, appExe)), v) != 0 {
					t.Fatal("wrong executable")
				}
				digest = checksum(join(source, appExe))
				if i > 0 {
					o.upgrade, o.keep = true, true
					o.inApp = ""
					if i%2 == 1 {
						o.inApp = v
					}
					o.log = join(o.data, "Logs", "update-install.log")
				}
				if i > 1 {
					seedHistoricalPoint(t, o)
					snapshots = append(snapshots, releases[i-1])
				}
				runInstall(t, o)
				expectPoints(t, o.dir, snapshots...)
				sampleLibrary(t, o, v)
				// Store no old runtime at all: its exact revision must come from that launcher.
				if e := remove(join(o.data, "Runtime", "Standard", appExe)); e != nil {
					t.Fatal(e)
				}
				if i > 0 && exists(join(o.dir, journalName)) {
					t.Fatal("unfinished commit")
				}
			}
			c := expectPoints(t, o.dir, releases[1], releases[2])
			r := c.Points[target-1]
			if e := os.Rename(source, source+"-disconnected"); e != nil {
				t.Fatal(e)
			}
			runInstall(t, rollbackOptions(t, o.dir, r.ID))
			if dataDir(o.dir) != o.data || read(t, join(o.data, "settings.json")) != "settings-"+r.Version ||
				read(t, join(o.data, "playlists", "user.json")) != "list-"+r.Version ||
				read(t, join(o.data, "AudioCache", "never-discard.ptsnap")) != "offline-"+r.Version ||
				read(t, join(o.dir, "Config", "theme.json")) != "theme-"+r.Version {
				t.Fatal("restored state")
			}
			cmd := hidden(join(o.dir, appExe), "--background", "--data-dir", o.data)
			if err := cmd.Run(); err != nil {
				t.Fatal(err)
			}
			deadline := time.Now().Add(25 * time.Second)
			for len(running(o)) != 0 && time.Now().Before(deadline) {
				time.Sleep(100 * time.Millisecond)
			}
			runtimeName := "Standard"
			if !exists(join(o.data, "Runtime", runtimeName, appExe)) {
				runtimeName = "Compatible"
			}
			v := fileVersion(join(o.data, "Runtime", runtimeName, appExe))
			if strings.TrimSuffix(v, ".0") != r.Version || len(running(o)) != 0 || read(t, join(o.data, "settings.json")) != "settings-"+r.Version {
				t.Fatal("offline startup", v)
			}
			t.Log("A→B→C→D install from real launchers; restored and launched", r.Version, "runtime", v)
		})
	}
}

func TestLegacyImportRetry(t *testing.T) {
	dir := os.Getenv("PURETUNE_QA_LAUNCHERS")
	if dir == "" {
		t.Skip("requires local historic binaries")
	}
	o := fixture(t)
	generation(t, 0)
	runInstall(t, o)
	var prior metadata
	if e := readMeta(o.dir, &prior); e != nil {
		t.Fatal(e)
	}
	var paths []string
	for i, v := range []string{"1.2.55", "1.2.56"} {
		p := join(legacyDirs(o.dir)[i], "PureTune-"+v+"-backup")
		if e := os.MkdirAll(join(p, "Data"), 0700); e != nil {
			t.Fatal(e)
		}
		if e := copyFile(join(dir, v+".exe"), join(p, appExe), nil); e != nil {
			t.Fatal(e)
		}
		put(t, join(p, uninstallExe), "test-only")
		put(t, join(p, "Data", "settings.json"), v)
		m := prior
		m.Version, m.SHA256 = v, checksum(join(p, appExe))
		if e := writeJSON(join(p, "version.json"), m); e != nil {
			t.Fatal(e)
		}
		paths = append(paths, p)
	}
	stopping.Store(true)
	if _, e := beginCatalog(o, prior); e == nil {
		t.Fatal("expected interrupted import")
	}
	stopping.Store(false)
	if _, e := beginCatalog(o, prior); e != nil {
		t.Fatal(e)
	}
	c := expectPoints(t, o.dir, "1.2.55", "1.2.56")
	if c.Importing || c.Points[1].Legacy == "" {
		t.Fatal(c)
	}
	// Direct updates leave imported snapshots untouched. Explicit moves still
	// create new points and retire the references without deleting legacy data.
	generation(t, 1)
	runInstall(t, o)
	expectPoints(t, o.dir, "1.2.55", "1.2.56")
	for i := 2; i <= 3; i++ {
		generation(t, i)
		o.data = join(filepath.Dir(source), fmt.Sprintf("relocated-%d", i))
		runInstall(t, o)
	}
	expectPoints(t, o.dir, "1.2.62", "1.2.63")
	for i, p := range paths {
		if read(t, join(p, "Data", "settings.json")) != c.Points[i].Version || !exists(join(p, appExe)) {
			t.Fatal("legacy backup touched")
		}
	}
}
