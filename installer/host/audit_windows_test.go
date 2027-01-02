package main

import (
	"os"
	"strings"
	"testing"

	"golang.org/x/sys/windows"
)

func TestAuditSetupBoundary(t *testing.T) {
	o := fixture(t)
	root := known(windows.FOLDERID_ProgramFiles)
	if root == "" || !protected(join(root, product)) || protected("D:\\Program Files\\PureTune") || protected(join(root, product, "other")) {
		t.Fatal("provision scope")
	}
	if err := register(o); err == nil {
		t.Fatal("missing installed executable")
	}
	path := join(source, uninstallExe)
	if f, e := lockPayload(path, strings.Repeat("0", 64)); e == nil {
		f.Close()
		t.Fatal("incorrect digest")
	}
	f, e := lockPayload(path, checksum(path))
	if e != nil {
		t.Fatal(e)
	}
	defer f.Close()
	if os.Remove(path) == nil {
		t.Fatal("payload not locked")
	}
	o.data = join(o.dir, strings.Repeat("a", 901))
	if validate(o) == nil {
		t.Fatal("argument budget")
	}
}

func TestAuditPrivateRecovery(t *testing.T) {
	o := fixture(t)
	generation(t, 0)
	runInstall(t, o)
	sampleLibrary(t, o, "test")
	names := []string{"session.json", "session.json.tmp", "qq_cookie.txt", "QQ_COOKIE.TXT.tmp", "qq_renewal.dat", "qq_renewal.bin"}
	for _, name := range names {
		put(t, join(o.actualData(), name), "fixture")
	}
	generation(t, 1)
	// In-place upgrades intentionally create no point. Move to a new data directory.
	o.data = join(source, "..", "MigratedData")
	runInstall(t, o)
	c := expectPoints(t, o.dir, "1.2.61")
	data := join(pointDir(o.dir, c.Points[0]), "Data")
	if !exists(join(data, "settings.json")) {
		t.Fatal("settings missing")
	}
	for _, name := range names {
		if exists(join(data, name)) || read(t, join(o.actualData(), name)) != "fixture" {
			t.Fatal(name)
		}
	}
	sd, err := windows.GetNamedSecurityInfo(recoveryRoot(o.dir), windows.SE_FILE_OBJECT, windows.DACL_SECURITY_INFORMATION)
	if err != nil {
		t.Fatal(err)
	}
	control, _, err := sd.Control()
	if err != nil || control&windows.SE_DACL_PROTECTED == 0 {
		t.Fatal("inherited recovery ACL", err)
	}
	var m metadata
	if readMeta(o.dir, &m) != nil || m.OwnerSID == "" {
		t.Fatal("missing owner")
	}
	m.OwnerSID = "test-other-user"
	if err := writeJSON(join(o.dir, "version.json"), m); err != nil {
		t.Fatal(err)
	}
	o.inApp = version
	if e := doInstall(o, func(int, string) {}); e == nil || !strings.Contains(e.Error(), "原安装账号") {
		t.Fatal("unexpected account check", e)
	}
}
