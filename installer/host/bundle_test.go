//go:build windows

package main

import (
	"context"
	"fmt"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// The just-installed player's startup probe has exited, but Windows can briefly
// retain its image mapping. Stage this QA-only downgrade once and retry only
// the atomic replacement, never the actual installer invocation.
func stageLegacyLauncher(t *testing.T, old, target string) {
	t.Helper()
	staged := join(filepath.Dir(target), "fixture-"+appExe)
	if err := copyFile(old, staged, nil); err != nil {
		t.Fatalf("stage legacy launcher: %v", err)
	}
	defer os.Remove(staged)
	dst := join(target, appExe)
	deadline := time.Now().Add(5 * time.Second)
	for {
		err := windows.MoveFileEx(ptr(long(staged)), ptr(long(dst)), windows.MOVEFILE_REPLACE_EXISTING|windows.MOVEFILE_WRITE_THROUGH)
		if err == nil {
			return
		}
		locked := err == windows.ERROR_ACCESS_DENIED || err == windows.ERROR_SHARING_VIOLATION || err == windows.ERROR_LOCK_VIOLATION
		if !locked || !time.Now().Before(deadline) {
			t.Fatalf("replace QA launcher %s: %v", dst, err)
		}
		time.Sleep(50 * time.Millisecond)
	}
}

// Run explicitly, after build.ps1. Package the production payload in a
// disposable copy with redirected registry and shell paths. No audio launch.
func TestBundle(t *testing.T) { testBundle(t, false) }
func testBundle(t *testing.T, wizard bool) {
	if os.Getenv("PURETUNE_TEST_BUNDLE") != "1" {
		t.Skip("opt in to isolated NSIS tests")
	}
	dir, _ := os.Getwd()
	name := fmt.Sprintf("PureTuneQA-%d", time.Now().UnixNano())
	base := join(t.TempDir(), name)
	stage := join(base, "build")
	for _, d := range []string{stage, join(base, "desk"), join(base, "menu")} {
		if e := os.MkdirAll(d, 0700); e != nil {
			t.Fatal(e)
		}
	}
	key := "Software\\" + name
	defer func() {
		for _, k := range []string{key + "\\" + product, key + "\\StartupTest", key} {
			if e := registry.DeleteKey(registry.CURRENT_USER, k); e != nil && e != registry.ErrNotExist {
				t.Error(e)
			}
		}
	}()
	put(t, join(base, "sandbox"), name)
	for _, n := range []string{appExe, "version.nsh", "LICENSE.txt", "Provision.exe"} {
		if e := copyFile(join(dir, "..", "build", n), join(stage, n), nil); e != nil {
			t.Fatal(e)
		}
	}
	ver := fileVersion(join(stage, appExe))
	if ver == "" {
		t.Fatal("missing PE version")
	}
	invoke := func(wd string, expected int, tool string, args ...string) {
		t.Helper()
		ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
		defer cancel()
		cmd := exec.CommandContext(ctx, tool, args...)
		cmd.Dir = wd
		buf, e := cmd.CombinedOutput()
		if cmd.ProcessState == nil || cmd.ProcessState.ExitCode() != expected {
			if body, e := os.ReadFile(join(base, "日志 检测.log")); e == nil {
				lines := strings.Split(strings.TrimSpace(string(body)), "\n")
				t.Log(lines[len(lines)-1])
			}
			t.Fatalf("%s expected=%d got=%v %s", filepath.Base(tool), expected, e, buf)
		}
	}
	host := join(stage, "SetupHost.exe")
	flags := fmt.Sprintf("-s -w -H=windowsgui -X main.version=%s -X main.digest=%s -X main.qaName=%s '-X' 'main.qaRoot=%s'", strings.TrimSuffix(ver, ".0"), checksum(join(stage, appExe)), name, base)
	invoke(dir, 0, "go", "build", "-tags", "setupqa", "-ldflags", flags, "-o", host, ".")
	script := read(t, join(dir, "..", "PureTune.nsi"))
	script = strings.ReplaceAll(script, "..\\CloudLitePlayer\\Assets\\app.ico", join(dir, "..", "..", "CloudLitePlayer", "Assets", "app.ico"))
	script = strings.ReplaceAll(script, "..\\dist\\PureTune-"+string('$')+"{VERSION}-Setup-x64.exe", "TestSetup.exe")
	put(t, join(base, "test.nsi"), script)
	invoke(base, 0, "makensis.exe", "/V2", "/INPUTCHARSET", "UTF8", "/DMAKE_UNINSTALL", "test.nsi")
	invoke(base, 0, join(stage, "make-remove.exe"), "/S")
	flags += " -X main.uninstallDigest=" + checksum(join(stage, uninstallExe)) + " -X main.provisionDigest=" + checksum(join(stage, "Provision.exe"))
	invoke(dir, 0, "go", "build", "-tags", "setupqa", "-ldflags", flags, "-o", host, ".")
	invoke(base, 0, "makensis.exe", "/V2", "/INPUTCHARSET", "UTF8", "test.nsi")
	target := join(base, "中文 安装", "程序")
	setup := join(base, "TestSetup.exe")
	log := join(base, "日志 检测.log")
	run := func(code int, mode ...string) {
		t.Helper()
		t.Log("case", mode)
		invoke(base, code, setup, append([]string{"/S", "/NOLAUNCH", "/DIR=" + target, "/LOG=" + log}, mode...)...)
	}
	uninstall := func(keep bool) {
		t.Helper()
		args := []string{"/S", "/LOG=" + log}
		if keep {
			args = append(args, "/KEEPDATA")
		}
		invoke(base, 0, join(target, uninstallExe), args...)
		for i := 0; i < 100; i++ {
			if regstr(registry.CURRENT_USER, key+"\\"+product, "DisplayName", 0) == "" && !exists(join(target, uninstallExe)) {
				return
			}
			time.Sleep(time.Millisecond * 100)
		}
		t.Fatalf("uninstall timeout. Log %s", read(t, log))
	}
	run(0)
	if !exists(log) || !exists(join(base, "desk", "PureTune 音乐.lnk")) || regstr(registry.CURRENT_USER, key+"\\"+product, "InstallLocation", 0) != target {
		t.Fatal("registration/shortcut mismatch")
	}
	cfg := join(target, "Data", "settings.json")
	put(t, cfg, "test")
	if wizard {
		checkWindowedUpgrade(t, setup, target, log, name, key, cfg)
		uninstall(true)
		return
	}
	run(0, "/VERYSILENT", "/UPGRADE", "/KEEPDATA", "/INAPP="+strings.TrimSuffix(ver, ".0"))
	if read(t, cfg) != "test" || exists(recoveryRoot(target)) {
		t.Fatal("in-app install changed settings or created a recovery point")
	}
	// Manual installer: read sharing is allowed, renaming live Data is not.
	reader, err := os.Open(cfg)
	if err != nil {
		t.Fatal(err)
	}
	func() {
		defer reader.Close()
		run(0, "/UPGRADE")
	}()
	if read(t, cfg) != "test" || exists(recoveryRoot(target)) {
		t.Fatal("manual repair lost open settings or created a recovery point")
	}
	run(1603, "/CLEAN")
	if read(t, cfg) != "test" {
		t.Fatal("repair changed settings")
	}
	// Model an upgrade using the real uninstaller, and a version increase in
	// the test host. Use registry and metadata only for a downgrade exercise.
	var m metadata
	if e := readMeta(target, &m); e != nil {
		t.Fatal(e)
	}
	m.Version = "99.1.0"
	if e := writeJSON(join(target, "version.json"), m); e != nil {
		t.Fatal(e)
	}
	run(1603)
	// A PE version inconsistent with its version.json is not a recovery point.
	run(1603, "--allow-downgrade", "/CLEAN", "/KEEPDATA")
	m.Version = strings.TrimSuffix(ver, ".0")
	if err := writeJSON(join(target, "version.json"), m); err != nil {
		t.Fatal(err)
	}
	if dir := os.Getenv("PURETUNE_QA_LAUNCHERS"); dir != "" {
		// Exercise a real older PE with this isolated uninstaller and registry hive.
		old := join(dir, "1.2.60.exe")
		stageLegacyLauncher(t, old, target)
		m.Version, m.SHA256 = "1.2.60", checksum(old)
		if e := writeJSON(join(target, "version.json"), m); e != nil {
			t.Fatal(e)
		}
		k, e := registry.OpenKey(registry.CURRENT_USER, key+"\\"+product, registry.SET_VALUE)
		if e != nil {
			t.Fatal(e)
		}
		e = k.SetStringValue("DisplayVersion", m.Version)
		k.Close()
		if e != nil {
			t.Fatal(e)
		}
		run(0, "/CLEAN", "/KEEPDATA")
	} else {
		run(0, "/UPGRADE", "/KEEPDATA")
	}
	if read(t, cfg) != "test" {
		t.Fatal("clean /keepdata lost settings")
	}
	// Keep existing points untouched during local deployment. Explicit
	// rollback, if a /CLEAN /KEEPDATA point exists, must still protect data.
	prior, err := loadCatalog(target)
	if err != nil || (os.Getenv("PURETUNE_QA_LAUNCHERS") != "" && len(prior.Points) != 1) {
		t.Fatal("unexpected prior catalog", err)
	}
	localName := "PureTune-" + strings.TrimSuffix(ver, ".0") + "-Setup-x64.exe"
	if err := copyFile(setup, join(base, localName), nil); err != nil {
		t.Fatal(err)
	}
	put(t, join(base, "SHA256SUMS.txt"), checksum(setup)+"  "+localName)
	scriptPath := join(dir, "..", "Deploy-Local.ps1")
	deploy := func(extra ...string) {
		invoke(base, 0, "pwsh.exe", append([]string{"-NoProfile", "-NonInteractive", "-File", scriptPath, "-InstallDir", target, "-PackageDir", base}, extra...)...)
	}
	deploy()
	deploy("-List")
	c, e := loadCatalog(target)
	if e != nil || len(c.Points) != len(prior.Points) || c.Last != prior.Last {
		t.Fatal("shared local recovery index", e)
	}
	if len(c.Points) > 0 {
		if c.Points[0] != prior.Points[0] {
			t.Fatal("local deployment replaced point")
		}
		put(t, cfg, "before explicit restore")
		deploy("-Restore", c.Points[0].ID, "-ConfirmRestore")
		if read(t, cfg) != "test" || read(t, join(newest(t, target), "Data", "settings.json")) != "before explicit restore" {
			t.Fatal("local rollback")
		}
	}
	uninstall(true)
	if read(t, cfg) != "test" {
		t.Fatal("uninstall /keepdata lost settings")
	}
	run(0, "/VERYSILENT")
	uninstall(false)
	time.Sleep(time.Millisecond * 350)
	if exists(target) || exists(join(base, "desk", "PureTune 音乐.lnk")) || exists(join(base, "menu", "PureTune 音乐.lnk")) {
		contents, _ := os.ReadDir(target)
		t.Fatal("residue", contents)
	}
	if c, e := loadCatalog(target); e != nil || len(c.Points) != 0 {
		t.Fatal("uninstall did not retire managed points", e)
	}
	target = join(base, strings.Repeat("目录长路径abcdefghij\\", 18), "PureTune")
	run(0)
	if !exists(join(target, appExe)) {
		t.Fatal("long install failed")
	}
	uninstall(false)
	time.Sleep(350 * time.Millisecond)
	if exists(target) {
		t.Fatal("long target residue")
	}
}
