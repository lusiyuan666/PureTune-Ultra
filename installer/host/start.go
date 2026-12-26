package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"github.com/lxn/win"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
	"os"
	"path/filepath"
	"strings"
	"time"
)

func question(s string) bool {
	return win.MessageBox(window, ptr(s), ptr(product), win.MB_OKCANCEL|win.MB_ICONQUESTION|win.MB_DEFBUTTON2) == win.IDOK
}
func alert(s string) {
	win.MessageBox(window, ptr(s), ptr("PureTune 安装"), win.MB_OK|win.MB_ICONERROR)
}
func code(o options, e error) int {
	if e == nil {
		return 0
	}
	if errors.Is(e, cancel) {
		logLine(o, "用户已取消")
		return 2
	}
	logLine(o, "失败 "+e.Error())
	if !o.silent {
		alert(e.Error())
	}
	if errors.Is(e, windows.ERROR_SUCCESS_REBOOT_REQUIRED) {
		return 3010
	}
	return 1603
}
func launch(path string, args *uint16) bool {
	return win.ShellExecute(window, ptr("open"), ptr(path), args, nil, win.SW_SHOWNORMAL)
}
func start() int {
	exe, _ := os.Executable()
	source = filepath.Dir(exe)
	args := os.Args[1:]
	if len(args) == 0 {
		return 1603
	}
	if args[0] == "--prepare" {
		return provision(args[1:])
	}
	removing := args[0] == "--remove"
	if !removing && args[0] != "--install" && args[0] != wizardWorker {
		return 1603
	}
	var root string
	if removing {
		if len(args) < 2 {
			return 1603
		}
		root = clean(args[1])
		args = args[2:]
	} else {
		args = args[1:]
	}
	o, e := parse(args)
	if o.uninstall {
		return 1603
	}
	if e != nil {
		return code(o, e)
	}
	if version == "" || digest == "" {
		return code(o, fail("安装包版本信息缺失"))
	}
	if windows.RtlGetVersion().BuildNumber < 17763 {
		return code(o, fail("需要 Windows 10 1809 或更高版本的 x64 系统"))
	}
	if os.Args[1] == wizardWorker {
		return serveWorker(o)
	}
	if removing {
		o.uninstall = true
		o.dir = root
		o.data = ""
	}
	if o.dir == "" {
		o.dir = defaultDir()
	}
	// Only an active clean install may delegate to its own uninstaller.
	nested := removing && o.upgrade && o.keep && exists(join(root, journalName, "started"))
	if !nested {
		lock, err := windows.CreateMutex(nil, false, ptr("Local\\PureTune-Setup-OneInstance"))
		if lock != 0 {
			defer windows.CloseHandle(lock)
		}
		if err != nil {
			return code(o, fail("另一个安装或卸载程序正在运行"))
		}
	}
	if removing {
		return code(o, uninstall(o, nested))
	}
	if o.log != "" {
		logLine(o, "开始安装 "+version)
	}
	if !o.auto && equal(getRun(), "\""+join(o.dir, appExe)+"\" --background") {
		o.auto = true
	}
	if o.silent {
		if e = doInstall(o, func(int, string) {}); e != nil {
			return code(o, e)
		}
		if !o.noLaunch {
			launch(join(o.dir, appExe), nil)
		}
		return 0
	}
	return wizard(o)
}

func uninstall(o options, nested bool) error {
	d := o.dir
	if !nested {
		unlock, e := lockInstance(d)
		if e != nil {
			return e
		}
		defer unlock()
	}
	if _, e := volume(d); e != nil {
		return e
	}
	if e := regularPath(d); e != nil {
		return e
	}
	// A copied uninstaller cannot be used to erase an unrelated directory.
	var info metadata
	if e := readMeta(d, &info); e != nil || info.Product != product || !equal(clean(regstr(registry.CURRENT_USER, arp, "InstallLocation", 0)), d) {
		return fail("此卸载器与登记的 PureTune 安装目录不一致")
	}
	if !o.silent {
		if !question("确定要卸载 PureTune 吗？") {
			return cancel
		}
		o.keep = win.MessageBox(0, ptr("保留用户数据、设置和升级恢复点吗？选“否”将清除可确认归属的用户数据和受管备份，独立手工备份保持不变。"), ptr("卸载 PureTune"), win.MB_YESNO|win.MB_ICONQUESTION) == win.IDYES
	}
	if e := closePlayer(o); e != nil {
		return e
	}
	if !nested && exists(join(d, journalName)) {
		return fail("检测到未完成的安装，请先重新运行安装器恢复")
	}
	if !o.keep && !nested {
		if e := regularPath(dataDir(d)); e != nil {
			return e
		}
		if e := rotate(d, true); e != nil {
			return fail("已保留无法确认归属或被占用的备份：%w", e)
		}
	}
	if info.Desktop {
		if e := remove(desktop()); e != nil {
			return e
		}
	}
	if info.Menu {
		if e := remove(menu()); e != nil {
			return e
		}
	}
	if equal(getRun(), "\""+join(d, appExe)+"\" --background") {
		if e := setRun(""); e != nil {
			return e
		}
	}
	if e := remove(join(d, appExe)); e != nil {
		return e
	}
	if !o.keep && !nested {
		// Custom external directories can also hold unrelated data. Only the
		// dedicated directory bearing this installation's marker is removable.
		data := dataDir(d)
		if e := regularPath(data); e != nil {
			return e
		}
		if b, e := os.ReadFile(join(data, ".puretune-owned")); e == nil && string(b) == info.InstalledAt &&
			(equal(info.Data, "Data") && equal(data, join(d, "Data")) || equal(info.Data, data)) {
			if e = os.RemoveAll(data); e != nil {
				return e
			}
		}
	}
	if !nested {
		logs := join(d, "Logs")
		if regularPath(logs) == nil {
			files, _ := os.ReadDir(logs)
			for _, f := range files {
				if strings.HasPrefix(f.Name(), "install-") && strings.HasSuffix(f.Name(), ".log") {
					remove(join(logs, f.Name()))
				}
			}
			remove(logs)
		}
	}
	for _, name := range []string{"version.json", "data.path", uninstallExe} {
		if e := remove(join(d, name)); e != nil {
			return e
		}
	}
	if e := setRegistration(nil, nil); e != nil {
		return e
	}
	if o.log != "" {
		logLine(o, "已卸载")
	}
	remove(d)
	if !o.silent {
		win.MessageBox(0, ptr("PureTune 已卸载。"), ptr(product), win.MB_OK)
	}
	return nil
}
func readMeta(d string, m *metadata) error {
	b, e := os.ReadFile(join(d, "version.json"))
	if e != nil {
		return e
	}
	return json.Unmarshal(b, m)
}

// Only a fresh, dedicated PureTune subfolder may be provisioned. Never
// grant permissions on a parent, existing install, junction or volume root.
func protected(d string) bool {
	return equal(filepath.Base(d), product) && equal(filepath.Base(filepath.Dir(d)), "Program Files") && len(filepath.Dir(filepath.Dir(d))) == 3
}
func provision(a []string) int {
	if len(a) != 2 || !protected(clean(a[0])) || !windows.GetCurrentProcessToken().IsElevated() {
		return 1603
	}
	d := clean(a[0])
	sid, e := windows.StringToSid(a[1])
	if e != nil || !strings.HasPrefix(sid.String(), "S-1-5-21-") {
		return 1603
	}
	if _, e = volume(d); e != nil || regularPath(d) != nil || exists(d) {
		return 1603
	}
	if e = os.MkdirAll(filepath.Dir(d), 0755); e != nil {
		return 1603
	}
	if e = os.Mkdir(d, 0755); e != nil {
		return 1603
	}
	sys, _ := windows.GetSystemDirectory()
	if e = hidden(join(sys, "icacls.exe"), d, "/grant", "*"+sid.String()+":(OI)(CI)M").Run(); e != nil {
		remove(d)
		return 1603
	}
	return 0
}
func ensureAccess(o options) error {
	if _, e := volume(o.dir); e != nil {
		return e
	}
	if writable(o.dir) {
		return nil
	}
	if o.silent || !protected(o.dir) || exists(o.dir) {
		return fail("目录不可写，请选择可写目录或使用管理员部署")
	}
	u, e := windows.GetCurrentProcessToken().GetTokenUser()
	if e != nil {
		return e
	}
	params := fmt.Sprintf("--prepare \"%s\" %s", o.dir, u.User.Sid.String())
	if !win.ShellExecute(window, ptr("runas"), ptr(join(source, "Provision.exe")), ptr(params), nil, 0) {
		return cancel
	}
	for i := 0; i < 80; i++ {
		if writable(o.dir) {
			return nil
		}
		time.Sleep(100 * time.Millisecond)
	}
	return fail("未获得安装目录的写入权限，请选择可写目录")
}
