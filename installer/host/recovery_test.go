package main

import (
	"errors"
	"fmt"
	"golang.org/x/sys/windows"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func generation(t *testing.T, n int) {
	t.Helper()
	stamp = fmt.Sprintf("20261224-0810%02d.222", n)
	version = fmt.Sprintf("1.2.%d", 61+n)
	put(t, join(source, appExe), strings.Repeat(string(rune('A'+n)), 1100000))
	digest = checksum(join(source, appExe))
}
func sampleLibrary(t *testing.T, o options, s string) {
	t.Helper()
	for p, value := range map[string]string{
		join(o.actualData(), "playlists", "user.json"):             "list-" + s,
		join(o.actualData(), "AudioCache", "never-discard.ptsnap"): "offline-" + s,
		join(o.actualData(), "settings.json"):                      "settings-" + s,
		join(o.actualData(), "Runtime", "Standard", appExe):        "runtime-" + s,
		join(o.actualData(), "Data.bak-personal", "mine.txt"):      "owned-" + s,
		join(o.actualData(), "版本备份", "user-file"):                  "owned-" + s,
		join(o.dir, "Config", "theme.json"):                        "theme-" + s,
	} {
		if e := os.MkdirAll(filepath.Dir(p), 0700); e != nil {
			t.Fatal(e)
		}
		put(t, p, value)
	}
}
func expectPoints(t *testing.T, d string, want ...string) catalog {
	t.Helper()
	c, e := loadCatalog(d)
	if e != nil || len(c.Points) != len(want) {
		t.Fatal("catalog", c, e, want)
	}
	for i, r := range c.Points {
		if _, e = verifyReceipt(d, r); e != nil || r.Version != want[i] {
			t.Fatal(i, r.Version, e, want[i])
		}
	}
	return c
}
func rollbackOptions(t *testing.T, d, id string) options {
	t.Helper()
	o, e := parse([]string{"/S", "/NOLAUNCH", "/DIR=" + d, "/ROLLBACK=" + id, "/CONFIRM-RESTORE"})
	if e != nil {
		t.Fatal(e)
	}
	return o
}
func TestOfflineRollbackAndMigration(t *testing.T) {
	for _, target := range []int{1, 2} {
		t.Run(fmt.Sprint(target), func(t *testing.T) {
			o := fixture(t)
			for n := 0; n < 4; n++ {
				generation(t, n)
				if n == 2 {
					o.data = join(filepath.Dir(source), "独立资料")
				} else if n == 3 {
					seedHistoricalPoint(t, o)
				}
				runInstall(t, o)
				if n == 0 {
					expectPoints(t, o.dir)
				}
				sampleLibrary(t, o, fmt.Sprint(n))
			}
			c := expectPoints(t, o.dir, "1.2.62", "1.2.63")
			r := c.Points[target-1]
			if _, e := parse([]string{"/S", "/NOLAUNCH", "/DIR=" + o.dir, "/ROLLBACK=" + r.ID}); e == nil {
				t.Fatal("unconfirmed rollback")
			}
			restore := rollbackOptions(t, o.dir, r.ID)
			checkBoot := false
			startupCheck = func(d string) error {
				checkBoot = true
				if !strings.HasPrefix(read(t, join(d, appExe)), string(rune('A'+target))) {
					return errors.New("wrong launcher")
				}
				return nil
			}
			if err := os.Rename(source, source+".disconnected"); err != nil {
				t.Fatal(err)
			}
			runInstall(t, restore)
			wantData := o.data
			if target == 1 {
				wantData = join(o.dir, "Data")
			}
			id := fmt.Sprint(target)
			if !checkBoot || !equal(dataDir(o.dir), wantData) || detect(o.dir).Version != r.Version ||
				read(t, join(wantData, "playlists", "user.json")) != "list-"+id ||
				read(t, join(wantData, "AudioCache", "never-discard.ptsnap")) != "offline-"+id ||
				read(t, join(wantData, "settings.json")) != "settings-"+id ||
				read(t, join(wantData, "Runtime", "Standard", appExe)) != "runtime-"+id ||
				read(t, join(o.dir, "Config", "theme.json")) != "theme-"+id {
				t.Fatal("offline rollback incomplete")
			}
			expectPoints(t, o.dir, "1.2.63", "1.2.64")
			if read(t, join(newest(t, o.dir), "Data", "playlists", "user.json")) != "list-3" {
				t.Fatal("pre-rollback data lost")
			}
		})
	}
}
func logicalSize(t *testing.T, d string) int64 {
	var n int64
	if missing(d) {
		return 0
	}
	if e := filepath.WalkDir(d, func(p string, de os.DirEntry, e error) error {
		if e != nil {
			return e
		}
		if !de.IsDir() {
			st, e := de.Info()
			if e != nil {
				return e
			}
			n += st.Size()
		}
		return nil
	}); e != nil {
		t.Fatal(e)
	}
	return n
}
func TestFiveUpgrades(t *testing.T) {
	o := fixture(t)
	generation(t, 0)
	runInstall(t, o)
	sampleLibrary(t, o, "fixed")
	put(t, join(o.actualData(), "offline.cache"), strings.Repeat("F", 8*mib))
	for i := 1; i <= 5; i++ {
		generation(t, i)
		var peak int64
		sample := func() int64 { return logicalSize(t, recoveryRoot(o.dir)) + logicalSize(t, join(o.dir, journalName)) }
		if e := doInstall(o, func(_ int, _ string) {
			peak = max(peak, sample())
		}); e != nil {
			t.Fatal(e)
		}
		stable := sample()
		t.Logf("round=%d stable=%d peak=%d bytes (recovery + journal)", i, stable, peak)
		// The journal temporarily holds both 1.1 MB program files and
		// installation metadata. The 8 MiB user cache must stay in place.
		if !missing(recoveryRoot(o.dir)) || !missing(join(o.dir, journalName)) || stable != 0 || peak > 3*mib {
			t.Fatal("direct upgrade created a recovery point or copied user data", stable, peak)
		}
		if detect(o.dir).Version != version || read(t, join(o.actualData(), "settings.json")) != "settings-fixed" || read(t, join(o.dir, "Config", "theme.json")) != "theme-fixed" {
			t.Fatal("upgrade did not preserve settings")
		}
		if matches, _ := filepath.Glob(join(o.dir, "*.bak-*")); len(matches) != 0 {
			t.Fatal("old data containers", matches)
		}
	}
}
func TestFailedCommitDoesNotRotate(t *testing.T) {
	o := fixture(t)
	generation(t, 0)
	runInstall(t, o)
	sampleLibrary(t, o, "A")
	generation(t, 1)
	seedHistoricalPoint(t, o)
	runInstall(t, o)
	generation(t, 2)
	seedHistoricalPoint(t, o)
	runInstall(t, o)
	old := checksum(join(o.dir, appExe))
	generation(t, 3)
	for _, failure := range []string{"disk", "probe", "corrupt", "concurrent", "migrate", "cancel", "cancel-migration"} {
		t.Run(failure, func(t *testing.T) {
			space, probe := freeSpace, startupCheck
			defer func() { freeSpace, startupCheck = space, probe; stopping.Store(false) }()
			opt := o
			if failure == "disk" {
				freeSpace = func(string) (uint64, error) { return 1, nil }
			}
			if failure == "probe" || failure == "migrate" {
				startupCheck = func(string) error { return errors.New("probe failed") }
			}
			moving := failure == "migrate" || failure == "corrupt" || failure == "cancel-migration"
			if moving {
				opt.data = join(filepath.Dir(source), "changed")
			}
			if failure == "concurrent" {
				unlock, e := lockInstance(o.dir)
				if e != nil {
					t.Fatal(e)
				}
				defer unlock()
			}
			e := doInstall(opt, func(n int, msg string) {
				if failure == "corrupt" && n == 97 {
					put(t, join(o.dir, journalName, "point", "manifest.json"), "{}")
				}
				if (failure == "cancel" && n == 89) || (failure == "cancel-migration" && strings.Contains(msg, "备份用户")) {
					stopping.Store(true)
				}
			})
			if e == nil || checksum(join(o.dir, appExe)) != old || exists(join(o.dir, journalName)) || read(t, join(o.actualData(), "settings.json")) != "settings-A" {
				t.Fatal("failure recovery", failure, e)
			}
			if moving && exists(opt.data) {
				t.Fatal("left migration copy")
			}
			expectPoints(t, o.dir, "1.2.61", "1.2.62")
		})
	}
}
func TestOwnedPruningAndBusyRecovery(t *testing.T) {
	o := fixture(t)
	generation(t, 0)
	runInstall(t, o)
	sampleLibrary(t, o, "first")
	for _, name := range []string{journalName, "Data.bak-20261224-111010.123"} {
		p := join(o.actualData(), name)
		if e := os.MkdirAll(join(p, ".pt-backup-old"), 0700); e != nil {
			t.Fatal(e)
		}
		if name == journalName {
			put(t, join(p, "owner"), product)
		} else {
			put(t, join(p, ".puretune-owned"), stamp)
		}
		put(t, join(p, ".pt-backup-old", "unexpected"), "legacy")
	}
	generation(t, 1)
	seedHistoricalPoint(t, o)
	runInstall(t, o)
	first := newest(t, o.dir)
	if exists(join(first, "Data", journalName)) || exists(join(first, "Data", "Data.bak-20261224-111010.123")) || !exists(join(first, "Data", "版本备份", "user-file")) || !exists(join(first, "Data", "Data.bak-personal", "mine.txt")) {
		t.Fatal("bad pruning")
	}
	held, e := os.Open(join(first, "Data", "settings.json"))
	if e != nil {
		t.Fatal(e)
	}
	defer held.Close()
	generation(t, 2)
	seedHistoricalPoint(t, o)
	runInstall(t, o)
	generation(t, 3)
	seedHistoricalPoint(t, o)
	runInstall(t, o)
	if !exists(first) || !exists(join(first, "Config", "theme.json")) {
		t.Fatal("partial cleanup")
	}
	held.Close()
	extra := join(first, "mine.txt")
	put(t, extra, "owned")
	if rotate(o.dir, false) == nil || !exists(extra) {
		t.Fatal("unknown data removed")
	}
	if e = remove(extra); e != nil {
		t.Fatal(e)
	}
	current := join(newest(t, o.dir), "Data", "settings.json")
	saved := read(t, current)
	put(t, current, "corrupt")
	if rotate(o.dir, false) == nil || !exists(first) {
		t.Fatal("retention despite damaged keeper")
	}
	put(t, current, saved)
	if e = rotate(o.dir, false); e != nil {
		t.Fatal(e)
	}
	expectPoints(t, o.dir, "1.2.62", "1.2.63")
	if exists(first) {
		t.Fatal("cleanup retry failed")
	}
}

// Recreate an interrupted transaction from a version that took a complete
// snapshot on every upgrade. Normal in-place installs no longer do this.
func stageLegacyTransaction(t *testing.T, o options) (metadata, catalog, journal) {
	t.Helper()
	d := o.dir
	data := dataDir(d)
	work := join(d, journalName)
	var meta metadata
	if e := readMeta(d, &meta); e != nil {
		t.Fatal(e)
	}
	c, e := beginCatalog(o, meta)
	if e != nil {
		t.Fatal(e)
	}
	j := journal{Managed: true, InPlace: true, Stamp: stamp, Keep: true, Data: true, SrcData: data, DestData: data}
	if e = snapshot(o, &j); e != nil {
		t.Fatal(e)
	}
	m, e := planBackup(d, d, data, meta.Version, version, transactionID(), c.Last+1)
	if e != nil {
		t.Fatal(e)
	}
	put(t, join(work, "started"), "")
	if e = stagePoint(o, &j, m, func(int) {}); e != nil {
		t.Fatal(e)
	}
	return meta, c, j
}

// Seed a real, restorable point using only the old transaction format.
func seedHistoricalPoint(t *testing.T, o options) {
	t.Helper()
	_, _, j := stageLegacyTransaction(t, o)
	put(t, join(o.dir, journalName, "done"), "")
	if err := finishCommitted(o.dir, j); err != nil {
		t.Fatal(err)
	}
}

func TestCrashReceipts(t *testing.T) {
	o := fixture(t)
	generation(t, 0)
	runInstall(t, o)
	for i, phase := range []string{"pre", "post", "moved", "indexed"} {
		t.Run(phase, func(t *testing.T) {
			generation(t, i+1)
			d := o.dir
			work := join(d, journalName)
			meta, c, j := stageLegacyTransaction(t, o)
			var e error
			if phase == "pre" {
				put(t, join(d, appExe), "broken")
			} else {
				put(t, join(work, "done"), "")
			}
			if phase == "moved" {
				if e = os.Rename(join(work, "point"), pointDir(d, *j.Point)); e != nil {
					t.Fatal(e)
				}
			}
			if phase == "indexed" {
				if e = publishPoint(d, *j.Point); e != nil {
					t.Fatal(e)
				}
			}
			for k := 0; k < 2; k++ {
				if e = recoverInstall(d); e != nil {
					t.Fatal(e)
				}
			}
			c2, e := loadCatalog(d)
			if phase != "pre" {
				c.Last++
			}
			if e != nil || c2.Last != c.Last || len(c2.Points) > 2 || !equal(checksum(join(d, appExe)), meta.SHA256) {
				t.Fatal("replay", e, c2.Last)
			}
		})
	}
}
func TestNoFollow(t *testing.T) {
	o := fixture(t)
	runInstall(t, o)
	outside := join(filepath.Dir(source), "external")
	if e := os.Mkdir(outside, 0700); e != nil {
		t.Fatal(e)
	}
	put(t, join(outside, "owned"), "preserve")
	link := join(o.actualData(), "junction")
	if e := os.Symlink(outside, link); e != nil {
		sys, _ := windows.GetSystemDirectory()
		if x := hidden(join(sys, "WindowsPowerShell", "v1.0", "powershell.exe"), "-NoProfile", "-NonInteractive", "-Command", "New-Item -ItemType Junction -Path '"+strings.ReplaceAll(link, "'", "''")+"' -Target '"+strings.ReplaceAll(outside, "'", "''")+"' -ErrorAction Stop").Run(); x != nil {
			t.Fatal(x)
		}
	}
	defer os.Remove(link)
	// An in-place repair never needs to walk into the nested link.
	runInstall(t, o)
	if !missing(recoveryRoot(o.dir)) {
		t.Fatal("unexpected recovery point")
	}
	// A data migration must still reject the link before copying anything.
	move := o
	move.data = join(filepath.Dir(source), "relocated")
	if e := doInstall(move, func(int, string) {}); e == nil || !missing(move.data) {
		t.Fatal("migration accepted a nested link")
	}
	if read(t, join(outside, "owned")) != "preserve" {
		t.Fatal("external file touched")
	}
	if _, e := tree(o.actualData(), join(o.actualData(), "child"), nil); e == nil {
		t.Fatal("nested paths allowed")
	}
}
func TestLegacyReadOnly(t *testing.T) {
	d := os.Getenv("PURETUNE_LEGACY_AUDIT")
	if d == "" {
		t.Skip("read-only local verification")
	}
	var prior metadata
	if e := readMeta(d, &prior); e != nil {
		t.Fatal(e)
	}
	catalog, err := loadCatalog(d)
	if err != nil {
		t.Fatal(err)
	}
	for _, r := range catalog.Points {
		if r.Legacy == "" {
			continue
		}
		if _, err = verifyReceipt(d, r); err != nil {
			t.Fatal(err)
		}
		t.Logf("read-only existing receipt verified %s #%d, importing=%t", r.Version, r.Sequence, catalog.Importing)
	}
	dirs := discoverLegacy(d, prior)
	if len(dirs) != 2 {
		t.Fatalf("legacy directories=%d", len(dirs))
	}
	for i, p := range dirs {
		var v metadata
		if e := readMeta(p, &v); e != nil {
			t.Fatal(e)
		}
		before := time.Now()
		plan, e := planBackup(d, p, join(d, "Data"), v.Version, prior.Version, transactionID(), uint64(i+1))
		if e == nil {
			e = plan.materialize("", nil)
		}
		if e == nil {
			e = validatePoint(d, plan.recoveryManifest, p, true, false)
		}
		if e != nil {
			t.Fatal(e)
		}
		t.Logf("external verified %s %d entries %d bytes %s", v.Version, len(plan.Files), plan.size, time.Since(before))
	}
}
func TestNamedLock(t *testing.T) {
	o := fixture(t)
	free, e := lockInstance(o.dir)
	if e != nil {
		t.Fatal(e)
	}
	defer free()
	h, e := windows.CreateMutex(nil, false, ptr("Global\\PureTune-Install-"+instanceKey(strings.ToLower(o.dir))))
	if h != 0 {
		windows.CloseHandle(h)
	}
	if e == nil {
		t.Fatal("same instance opened twice")
	}
}

func TestRealLauncherProbe(t *testing.T) {
	if os.Getenv("PURETUNE_TEST_BUNDLE") != "1" {
		t.Skip("packaged launcher required")
	}
	dir, _ := os.Getwd()
	launcher := join(dir, "..", "build", appExe)
	oldVersion := version
	defer func() { version = oldVersion }()
	version = strings.TrimSuffix(fileVersion(launcher), ".0")
	for _, length := range []int{18, 1} {
		d := join(t.TempDir(), strings.Repeat("目录长路径abcdefghij\\", length), "PureTune")
		if e := os.MkdirAll(join(d, journalName), 0700); e != nil {
			t.Fatal(e)
		}
		if e := copyFile(launcher, join(d, appExe), nil); e != nil {
			t.Fatal(e)
		}
		if e := probePlayer(d); e != nil {
			t.Fatal(e)
		}
		if exists(join(d, "Data")) {
			t.Fatal("setup check touched Data")
		}
	}
}

func TestRetireCrashBetweenFileAndIndex(t *testing.T) {
	o := fixture(t)
	generation(t, 0)
	runInstall(t, o)
	sampleLibrary(t, o, "kept")
	generation(t, 1)
	seedHistoricalPoint(t, o)
	runInstall(t, o)
	first := newest(t, o.dir)
	h, err := os.Open(join(first, "Data", "settings.json"))
	if err != nil {
		t.Fatal(err)
	}
	defer h.Close()
	for i := 2; i <= 3; i++ {
		generation(t, i)
		seedHistoricalPoint(t, o)
		runInstall(t, o)
	}
	// Uninstall must fail before touching the live player or settings.
	o.silent, o.keep = true, false
	if uninstall(o, false) == nil || !exists(join(o.dir, appExe)) || !exists(join(o.actualData(), "settings.json")) {
		t.Fatal("busy recovery point left an incomplete installation")
	}
	h.Close()
	c := expectPoints(t, o.dir, "1.2.61", "1.2.62", "1.2.63")
	if err = os.Rename(first, first+".held"); err != nil {
		t.Fatal(err)
	}
	if rotate(o.dir, false) == nil {
		t.Fatal("unexplained missing receipt was ignored")
	}
	c.Retiring = c.Points[0].ID
	if err = storeCatalog(o.dir, c); err != nil {
		t.Fatal(err)
	}
	if err = rotate(o.dir, false); err != nil {
		t.Fatal(err)
	}
	if expectPoints(t, o.dir, "1.2.62", "1.2.63").Retiring != "" || !exists(first+".held") {
		t.Fatal("incomplete retire recovery")
	}
}

func TestIncompleteRecoveryRecords(t *testing.T) {
	for _, damaged := range []string{"empty", "null", "missingInstance", "missingPoints", "missingLast"} {
		t.Run(damaged, func(t *testing.T) {
			o := fixture(t)
			runInstall(t, o)
			if e := os.MkdirAll(recoveryRoot(o.dir), 0700); e != nil {
				t.Fatal(e)
			}
			path := join(recoveryRoot(o.dir), "index.json")
			data := map[string]string{
				"empty": "{}", "null": "null", "missingInstance": `{"Last":0,"Points":null,"Importing":true}`,
				"missingPoints": fmt.Sprintf(`{"Instance":"%s","Last":3}`, instanceKey(o.dir)),
				"missingLast":   fmt.Sprintf(`{"Instance":"%s","Points":null}`, instanceKey(o.dir)),
			}[damaged]
			put(t, path, data)
			if _, e := beginCatalog(o, metadata{}); e == nil || read(t, path) != data {
				t.Fatal("accepted or rewrote an incomplete recovery index")
			}
			generation(t, 1)
			runInstall(t, o)
			if read(t, path) != data || detect(o.dir).Version != version {
				t.Fatal("ordinary update rewrote the incomplete recovery index or failed to install")
			}
		})
	}
	for _, damaged := range []string{"absentPrev", "missingEntry", "missingCopy", "missingRegistration", "missingStartup"} {
		t.Run(damaged, func(t *testing.T) {
			o := fixture(t)
			runInstall(t, o)
			work := join(o.dir, journalName)
			j := journal{Managed: true, Stamp: stamp, Data: true, Keep: true, InPlace: true, SrcData: o.actualData(), DestData: o.actualData()}
			if e := snapshot(o, &j); e != nil {
				t.Fatal(e)
			}
			put(t, join(work, "started"), "")
			switch damaged {
			case "absentPrev":
				j.Prev = nil
			case "missingEntry":
				delete(j.Prev, appExe)
			case "missingCopy", "missingStartup":
				f := appExe
				if damaged == "missingStartup" {
					f = "startup"
				}
				if e := os.Remove(join(work, f)); e != nil {
					t.Fatal(e)
				}
			case "missingRegistration":
				j.Strings = nil
			}
			if e := writeJSON(join(work, "state.json"), j); e != nil {
				t.Fatal(e)
			}
			// Detect even a partial rollback of other targets before noticing the error.
			put(t, join(o.dir, "version.json"), "unchanged")
			if e := recoverInstall(o.dir); e == nil || !exists(join(work, "state.json")) || checksum(join(o.dir, appExe)) != digest || read(t, join(o.dir, "version.json")) != "unchanged" {
				t.Fatal("incomplete recovery journal should leave every target alone")
			}
		})
	}
}
