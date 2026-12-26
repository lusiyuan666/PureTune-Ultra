package main

import (
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

// Model a reader that permits reads but forbids renaming the live directory.
// Never touches the real user's install, settings or registry.
func TestManualUpgradeWithOpenData(t *testing.T) {
	for _, custom := range []bool{false, true} {
		name := "default"
		if custom {
			name = "custom"
		}
		t.Run(name, func(t *testing.T) {
			o := fixture(t)
			o.dir = join(filepath.Dir(source), "Program Files", "PureTune")
			if custom {
				o.data = join(filepath.Dir(source), "独立 数据")
			}
			version = "1.2.12"
			runInstall(t, o)
			d := o.actualData()
			c := join(o.dir, "Config")
			if e := os.Mkdir(c, 0700); e != nil {
				t.Fatal(e)
			}
			put(t, join(d, "settings.json"), "personal")
			put(t, join(c, "ui.json"), "theme")
			before, err := os.Stat(d)
			if err != nil {
				t.Fatal(err)
			}
			for _, path := range []string{d, c} {
				handle, e := windows.CreateFile(ptr(long(path)), windows.GENERIC_READ, windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE, nil, windows.OPEN_EXISTING, windows.FILE_FLAG_BACKUP_SEMANTICS, 0)
				if e != nil {
					t.Fatal(e)
				}
				defer windows.CloseHandle(handle)
			}
			// The previous installer attempts Data -> Data.bak-... and fails here.
			stamp = "20261215-203119.261"
			version = "1.2.19"
			o.upgrade, o.keep = true, true
			o.desktop, o.auto = false, true
			runInstall(t, o)
			after, e := os.Stat(d)
			if e != nil || !os.SameFile(before, after) {
				t.Fatal("directory replaced")
			}
			if read(t, join(d, "settings.json")) != "personal" || read(t, join(c, "ui.json")) != "theme" || exists(recoveryRoot(o.dir)) {
				t.Fatal("in-place update changed user data or created a backup")
			}
			var meta metadata
			if readMeta(o.dir, &meta) != nil || read(t, join(d, ".puretune-owned")) != meta.InstalledAt ||
				regstr(registry.CURRENT_USER, arp, "DisplayVersion", 0) != version || exists(desktop()) || !exists(menu()) || getRun() == "" {
				t.Fatal("registration, marker or shortcut")
			}
		})
	}
}

func TestDirectUpdateWithExclusiveLocks(t *testing.T) {
	o := fixture(t)
	runInstall(t, o)
	d := o.actualData()
	sampleLibrary(t, o, "untouched")
	seedHistoricalPoint(t, o)
	old := newest(t, o.dir)
	files := []string{join(d, "settings.json"), join(d, "AudioCache", "never-discard.ptsnap"), join(o.dir, "Config", "theme.json"), join(old, "Data", "settings.json")}
	before := map[string]os.FileInfo{}
	for _, p := range files {
		info, err := os.Stat(p)
		if err != nil {
			t.Fatal(err)
		}
		before[p] = info
	}
	func() {
		for _, p := range files {
			handle, e := windows.CreateFile(ptr(long(p)), windows.GENERIC_READ, 0, nil, windows.OPEN_EXISTING, 0, 0)
			if e != nil {
				t.Fatal(e)
			}
			defer windows.CloseHandle(handle)
		}
		version = "1.2.62"
		stamp = "20261215-203120.261"
		runInstall(t, o)
		stamp = "20261215-203120.262"
		runInstall(t, o)
		if exists(join(o.dir, journalName)) || regstr(registry.CURRENT_USER, arp, "DisplayVersion", 0) != version {
			t.Fatal("in-place update failed")
		}
		// Changing the data location is a different transaction: it must
		// refuse a blocked backup instead of risking a partial migration.
		moving := o
		moving.data = join(filepath.Dir(source), "new-data")
		err := doInstall(moving, func(int, string) {})
		if !errors.Is(err, windows.ERROR_SHARING_VIOLATION) || exists(moving.data) || exists(join(o.dir, journalName)) {
			t.Fatal("migration failed to protect locked data", err)
		}
	}()
	for p, info := range before {
		after, e := os.Stat(p)
		if e != nil || !os.SameFile(info, after) || !info.ModTime().Equal(after.ModTime()) {
			t.Fatal("file replaced", p, e)
		}
	}
	if read(t, files[0]) != "settings-untouched" || read(t, files[1]) != "offline-untouched" || read(t, files[2]) != "theme-untouched" || newest(t, o.dir) != old {
		t.Fatal("changed settings, cache or history")
	}
	for _, s := range []string{"20261215-203120.261", "20261215-203120.262"} {
		log := read(t, join(o.dir, "Logs", "install-"+s+".log"))
		log = strings.Split(log, "安装完成")[0]
		if strings.Contains(log, "恢复点") || strings.Contains(log, "备份用户") {
			t.Fatal(log)
		}
	}
}

func TestLogCannotRecreateMissingLibrary(t *testing.T) {
	for _, kind := range []string{"default", "custom"} {
		t.Run(kind, func(t *testing.T) {
			o := fixture(t)
			if kind == "custom" {
				o.data = join(filepath.Dir(source), "独立 数据")
			}
			runInstall(t, o)
			d := o.actualData()
			put(t, join(d, "personal"), "unchanged")
			if err := os.Rename(d, d+".away"); err != nil {
				t.Fatal(err)
			}
			o.data = ""
			o.log = join(d, "Logs", "update-install.log")
			original := checksum(join(o.dir, appExe))
			logLine(o, "开始安装")
			version = "1.2.62"
			err := doInstall(o, func(int, string) {})
			logLine(o, "安装结束")
			if err == nil || !missing(d) || checksum(join(o.dir, appExe)) != original ||
				read(t, join(d+".away", "personal")) != "unchanged" {
				t.Fatal("logging masked missing library", err)
			}
			if !strings.Contains(read(t, join(o.dir, "Logs", "install-"+stamp+".log")), "安装结束") {
				t.Fatal("missing built-in diagnostics")
			}
		})
	}
}

func TestDirectUpdateChecksPriorInstallation(t *testing.T) {
	for _, broken := range []string{"lost-pointer", "missing-data", "program-digest", "metadata"} {
		t.Run(broken, func(t *testing.T) {
			o := fixture(t)
			o.data = join(filepath.Dir(source), "user-data")
			runInstall(t, o)
			put(t, join(o.data, "personal"), "unchanged")
			d := o.data
			o.data = ""
			switch broken {
			case "lost-pointer":
				if err := os.Remove(join(o.dir, "data.path")); err != nil {
					t.Fatal(err)
				}
			case "missing-data":
				if err := os.Rename(d, d+".away"); err != nil {
					t.Fatal(err)
				}
				d += ".away"
			case "program-digest":
				put(t, join(o.dir, appExe), "changed")
			case "metadata":
				put(t, join(o.dir, "version.json"), "{}")
			}
			original := checksum(join(o.dir, appExe))
			version = "1.2.62"
			if err := doInstall(o, func(int, string) {}); err == nil || exists(join(o.dir, "Data")) || exists(recoveryRoot(o.dir)) || checksum(join(o.dir, appExe)) != original || read(t, join(d, "personal")) != "unchanged" {
				t.Fatal("invalid original installation accepted", err)
			}
		})
	}
}
