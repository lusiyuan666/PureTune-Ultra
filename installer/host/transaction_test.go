package main

import (
	"errors"
	"fmt"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// Keep integration tests completely separate from Programs and Features,
// real startup items, user shortcuts, cloud playlists and production data.
func fixture(t *testing.T) options {
	t.Helper()
	base := t.TempDir()
	savedCheck := startupCheck
	startupCheck = func(d string) error { return nil }
	t.Cleanup(func() { startupCheck = savedCheck })
	savedA, savedB, savedK, savedD := arp, arpBase, runKey, known
	oldVer, oldHash, oldSource, oldStamp := version, digest, source, stamp
	oldUninstall := uninstallDigest
	key := fmt.Sprintf("Software\\PureTuneTest-%d-%d", os.Getpid(), time.Now().UnixNano())
	arpBase = key + "\\"
	arp = arpBase + product
	runKey = arpBase + "StartupTest"
	known = func(id *windows.KNOWNFOLDERID) string {
		if id == windows.FOLDERID_RoamingAppData || id == windows.FOLDERID_LocalAppData || id == windows.FOLDERID_ProgramData || id == windows.FOLDERID_Documents {
			return join(base, "Reserved")
		}
		if id == windows.FOLDERID_Desktop {
			return join(base, "desk")
		}
		if id == windows.FOLDERID_Programs {
			return join(base, "menu")
		}
		return savedD(id)
	}
	t.Cleanup(func() {
		for _, k := range []string{arp, runKey, key} {
			if e := registry.DeleteKey(registry.CURRENT_USER, k); e != nil && e != registry.ErrNotExist {
				t.Error(e)
			}
		}
		arp, arpBase, runKey, known = savedA, savedB, savedK, savedD
		version, digest, source, stamp = oldVer, oldHash, oldSource, oldStamp
		uninstallDigest = oldUninstall
		stopping.Store(false)
	})
	version = "1.2.0"
	source = join(base, "source")
	for _, d := range []string{source, filepath.Dir(desktop()), filepath.Dir(menu())} {
		if e := os.MkdirAll(d, 0700); e != nil {
			t.Fatal(e)
		}
	}
	put(t, join(source, appExe), strings.Repeat("A", 1100000))
	put(t, join(source, uninstallExe), "test file only")
	uninstallDigest = checksum(join(source, uninstallExe))
	digest = checksum(join(source, appExe))
	return options{dir: join(base, "中文 空格", "PureTune"), noLaunch: true, silent: true, desktop: true, menu: true}
}
func put(t *testing.T, p, s string) {
	t.Helper()
	if e := os.WriteFile(p, []byte(s), 0600); e != nil {
		t.Fatal(e)
	}
}
func read(t *testing.T, p string) string {
	t.Helper()
	b, e := os.ReadFile(p)
	if e != nil {
		t.Fatal(e)
	}
	return string(b)
}
func runInstall(t *testing.T, o options) {
	t.Helper()
	last := 0
	if e := doInstall(o, func(n int, _ string) {
		if n < last {
			t.Errorf("Progress %d -> %d", last, n)
		}
		last = n
	}); e != nil {
		t.Fatal(e)
	}
	if last != 100 {
		t.Fatal(last)
	}
}
func newest(t *testing.T, d string) string {
	t.Helper()
	c, err := loadCatalog(d)
	if err != nil || len(c.Points) == 0 {
		t.Fatal("missing recovery points", err)
	}
	r := c.Points[len(c.Points)-1]
	if _, err = verifyReceipt(d, r); err != nil {
		t.Fatal(err)
	}
	return pointDir(d, r)
}
func TestCLI(t *testing.T) {
	for _, s := range []string{"/S", "/VERYSILENT"} {
		o, e := parse([]string{s, "/DIR=H:\\中文 空格", "/DATA=H:\\资料", "/CLEAN", "/KEEPDATA", "/NOLAUNCH", "--allow-downgrade", "/LOG=H:\\测试.log"})
		if e != nil || !o.silent || !o.noLaunch || !o.clean || !o.keep || !o.allow || o.dir != "H:\\中文 空格" || o.actualData() != "H:\\资料" {
			t.Fatal(o, e)
		}
	}
	if _, e := parse([]string{"/UPGRADE", "/CLEAN"}); e == nil {
		t.Fatal("conflicting modes")
	}
	if compare("1.10.0", "1.9.99") != 1 || compare("1.2.0.1", "1.2.0.2") != -1 || compare("1.2", "1.2.0.0") != 0 {
		t.Fatal("numeric versions")
	}
	if _, e := volume("\\\\server\\share"); e == nil {
		t.Fatal("UNC path accepted")
	}
}
func TestVersionLabelAndUpgrade(t *testing.T) {
	if displayVersion("12.7.0") != "12.7" || displayVersion("1.2.64") != "1.2.64" ||
		displayVersion("12.7.1") != "12.7.1" || displayVersion("12.7.1.0") != "12.7.1.0" {
		t.Fatal("version label")
	}
	if compare("1.2.64", "12.7.0") >= 0 || compare("1.2.66", "12.7.0") >= 0 ||
		compare("12.7.0", "12.7.0.0") != 0 || compare("12.7.0", "12.7.1") >= 0 {
		t.Fatal("release ordering")
	}
}

func TestLifecycle(t *testing.T) {
	o := fixture(t)
	o.auto = true
	runInstall(t, o)
	if !exists(menu()) || !exists(desktop()) || getRun() == "" {
		t.Fatal("links or simulated startup missing")
	}
	for _, n := range names {
		if regstr(registry.CURRENT_USER, arp, n, 0) == "" {
			t.Fatal(n)
		}
	}
	d := o.actualData()
	cfg := join(d, "settings.json")
	put(t, cfg, "personal")
	stamp = "2026" + "1213-120001.010"
	runInstall(t, o)
	if read(t, cfg) != "personal" || exists(recoveryRoot(o.dir)) {
		t.Fatal("repair lost data")
	}
	o.clean = true
	if e := doInstall(o, func(int, string) {}); e == nil {
		t.Fatal("same version clean allowed")
	}
	o.clean = false
	version = "1.1.0"
	if e := doInstall(o, func(int, string) {}); e == nil {
		t.Fatal("downgrade allowed")
	}
	version = "1.10.1"
	stamp = "20261213-120002.010"
	runInstall(t, o)
	if detect(o.dir).Version != version || read(t, cfg) != "personal" {
		t.Fatal("upgrade")
	}
	o.uninstall = true
	if e := uninstall(o, false); e != nil {
		t.Fatal(e)
	}
	if exists(o.dir) || exists(menu()) || exists(desktop()) || getRun() != "" || regstr(registry.CURRENT_USER, arp, "DisplayName", 0) != "" {
		t.Fatal("uninstall residue")
	}
}
func TestCancelAndRecovery(t *testing.T) {
	o := fixture(t)
	runInstall(t, o)
	cfg := join(o.actualData(), "file")
	put(t, cfg, "exact")
	old := read(t, join(o.dir, "version.json"))
	for _, stop := range []int{7, 40, 89, 97} {
		stamp = fmt.Sprintf("20261213-1200%02d.000", stop%60)
		err := doInstall(o, func(n int, _ string) {
			if n >= stop {
				stopping.Store(true)
			}
		})
		stopping.Store(false)
		if !errors.Is(err, cancel) || exists(join(o.dir, journalName)) || read(t, cfg) != "exact" || read(t, join(o.dir, "version.json")) != old {
			t.Fatal(stop, err)
		}
	}
	// Simulate death after moving the existing Data, before committing.
	j := journal{Stamp: "20261213-100000.000", SrcData: o.actualData(), DestData: o.actualData(), Data: true}
	if e := snapshot(o, &j); e != nil {
		t.Fatal(e)
	}
	put(t, join(o.dir, journalName, "started"), "")
	if e := os.Rename(j.SrcData, backupName(j.SrcData, j.Stamp)); e != nil {
		t.Fatal(e)
	}
	put(t, join(o.dir, appExe), "broken")
	if e := recoverInstall(o.dir); e != nil {
		t.Fatal(e)
	}
	if checksum(join(o.dir, appExe)) != digest || read(t, cfg) != "exact" {
		t.Fatal("crash recovery")
	}
}
func TestLongAndSeparateData(t *testing.T) {
	o := fixture(t)
	o.dir = join(o.dir, strings.Repeat("长目录路径abcd\\", 32), "Player")
	o.data = join(filepath.Dir(source), "独立 路径")
	runInstall(t, o)
	if dataDir(o.dir) != o.data || !exists(join(o.dir, appExe)) {
		t.Fatal("long path install")
	}
	o.uninstall = true
	if e := uninstall(o, false); e != nil || exists(o.data) {
		t.Fatal("long path uninstall", e)
	}
}

func TestInAppRollbackWithOpenData(t *testing.T) {
	o := fixture(t)
	runInstall(t, o)
	cfg := join(o.actualData(), "settings.json")
	put(t, cfg, "preserve")
	open, err := os.Open(cfg)
	if err != nil {
		t.Fatal(err)
	}
	defer open.Close()
	old, oldVersion := digest, version
	oldMeta := read(t, join(o.dir, "version.json"))
	version = "1.2.13"
	o.upgrade, o.keep, o.inApp = true, true, version
	put(t, join(source, appExe), strings.Repeat("B", 1100000))
	digest = checksum(join(source, appExe))
	last := 0
	// The fixture executable has no version resource. Final validation must undo
	// the program replacement and registration without renaming the live Data.
	err = doInstall(o, func(n int, _ string) { last = max(last, n) })
	if err == nil || last != 97 || checksum(join(o.dir, appExe)) != old ||
		read(t, cfg) != "preserve" || read(t, join(o.dir, "version.json")) != oldMeta ||
		exists(join(o.dir, journalName)) || regstr(registry.CURRENT_USER, arp, "DisplayVersion", 0) != oldVersion {
		t.Fatal(last, err)
	}
}

// An interrupted manual upgrade leaves the live data in place and a partial
// .pt-backup-* under the transaction. Retry must leave current files in place.
func TestRetryInterruptedInPlaceBackup(t *testing.T) {
	o := fixture(t)
	runInstall(t, o)
	d := o.actualData()
	put(t, join(d, "settings.json"), "before")
	j := journal{Stamp: stamp, SrcData: d, DestData: d, Keep: true, Data: true, InPlace: true}
	if err := snapshot(o, &j); err != nil {
		t.Fatal(err)
	}
	work := join(o.dir, journalName)
	put(t, join(work, "started"), "")
	tmp, err := os.MkdirTemp(work, ".pt-backup-")
	if err != nil {
		t.Fatal(err)
	}
	put(t, join(tmp, ".pt-copy-123"), "partial")
	put(t, join(tmp, "settings.json"), "before")
	put(t, join(d, "settings.json"), "updated after exit")
	for i := 0; i < 80; i++ {
		put(t, join(d, fmt.Sprintf("track-%d", i)), strings.Repeat("a", i*200+1))
	}
	stamp = "20261223-174011.123"
	o.keep = true
	runInstall(t, o)
	if exists(work) || exists(backupName(d, j.Stamp)) || exists(recoveryRoot(o.dir)) {
		t.Fatal("published incomplete data")
	}
	if read(t, join(d, "settings.json")) != "updated after exit" {
		t.Fatal("stale data")
	}
	for i := 0; i < 80; i++ {
		key := fmt.Sprintf("track-%d", i)
		if read(t, join(d, key)) != strings.Repeat("a", i*200+1) {
			t.Fatal("changed original", i)
		}
	}
	log := read(t, join(o.dir, "Logs", "install-"+stamp+".log"))
	if !strings.Contains(log, "上次未完成") || strings.Contains(log, "正在备份用户数据") || !strings.Contains(log, "安装完成") {
		t.Fatal("missing diagnostics")
	}
}

func TestBackupAbortRestoresState(t *testing.T) {
	o := fixture(t)
	runInstall(t, o)
	data := o.actualData()
	put(t, join(data, "settings.json"), strings.Repeat("abc", 400000))
	prev := read(t, join(o.dir, "version.json"))
	stamp = "20261223-174012.123"
	o.data = join(filepath.Dir(source), "relocated") // a move still requires a full recovery point
	err := doInstall(o, func(n int, msg string) {
		if msg == "正在备份用户数据" {
			panic("test injected failure")
		}
	})
	if err == nil || !strings.Contains(err.Error(), "安装中断") || strings.Contains(err.Error(), "test injected") {
		t.Fatal(err)
	}
	if exists(join(o.dir, journalName)) || exists(backupName(data, stamp)) || read(t, join(o.dir, "version.json")) != prev || read(t, join(data, "settings.json")) != strings.Repeat("abc", 400000) {
		t.Fatal("recovery failed")
	}
	runInstall(t, o)
}

func TestBackupChangedLength(t *testing.T) {
	d := t.TempDir()
	src, dst := join(d, "live"), join(d, "backup")
	put(t, src, "1234")
	put(t, dst, "original")
	for _, length := range []int64{3, 5} {
		if copyBuffered(src, dst, nil, make([]byte, 2), length) == nil || read(t, dst) != "original" {
			t.Fatal("partial copy published")
		}
	}
}

func TestChineseLicenseAndNotices(t *testing.T) {
	old := licenseOriginal
	defer func() { licenseOriginal = old }()
	licenseOriginal = "MIT License\nQRC\r\nOFL\nBASSOPUS\nGo"
	for _, text := range []string{"免费安装", "版权声明", "MIT", "非商业", "Un4seen", "原文"} {
		if !strings.Contains(licenseText(false), text) {
			t.Fatal(text)
		}
	}
	if licenseText(true) != "MIT License\r\nQRC\r\nOFL\r\nBASSOPUS\r\nGo" {
		t.Fatal("original notices changed")
	}
}
