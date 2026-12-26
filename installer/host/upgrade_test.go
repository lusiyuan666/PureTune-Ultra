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
			if read(t, join(d, "settings.json")) != "personal" || read(t, join(newest(t, o.dir), "Data", "settings.json")) != "personal" ||
				read(t, join(c, "ui.json")) != "theme" || read(t, join(newest(t, o.dir), "Config", "ui.json")) != "theme" {
				t.Fatal("snapshot mismatch")
			}
			var meta metadata
			if readMeta(o.dir, &meta) != nil || read(t, join(d, ".puretune-owned")) != meta.InstalledAt ||
				regstr(registry.CURRENT_USER, arp, "DisplayVersion", 0) != version || exists(desktop()) || !exists(menu()) || getRun() == "" {
				t.Fatal("registration, marker or shortcut")
			}
		})
	}
}

func TestBlockedBackupLeavesOriginal(t *testing.T) {
	o := fixture(t)
	runInstall(t, o)
	d := o.actualData()
	cfg := join(d, "settings.json")
	put(t, cfg, "never overwrite")
	prev := read(t, join(o.dir, "version.json"))
	stamp = "20261215-203120.261"
	handle, e := windows.CreateFile(ptr(long(cfg)), windows.GENERIC_READ, 0, nil, windows.OPEN_EXISTING, 0, 0)
	if e != nil {
		t.Fatal(e)
	}
	defer windows.CloseHandle(handle)
	version = "1.2.19"
	e = doInstall(o, func(int, string) {})
	if e == nil || !strings.Contains(e.Error(), "备份") || !errors.Is(e, windows.ERROR_SHARING_VIOLATION) {
		t.Fatalf("bad failure: %v", e)
	}
	if !exists(cfg) || exists(backupName(d, stamp)) || exists(join(o.dir, journalName)) ||
		read(t, join(o.dir, "version.json")) != prev || regstr(registry.CURRENT_USER, arp, "DisplayVersion", 0) == version {
		t.Fatal("blocked backup changed installation")
	}
}
