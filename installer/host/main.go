//go:build windows && !provision

package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"sync/atomic"
	"syscall"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

const product = "PureTune"

var publisher = "i-han9"
var edition, badge, signatureLine, homeLine, copyrightLine, badgePlacement, buildLabel string
var appTitle = product

var arpBase = "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\"
var runKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Run"

const runName = "PureTune.BackgroundStartup"
const appExe = "PureTune.exe"
const uninstallExe = "uninstall.exe"
const journalName = ".PureTune-install"
const mib = 1024 * 1024

var version, digest string // Injected from the built player by build.ps1.
var cancel = errors.New("已取消")
var stopping atomic.Bool
var source string
var stamp = time.Now().Format("20060102-150405.000")
var join = filepath.Join
var equal = strings.EqualFold
var fail = fmt.Errorf

type options struct {
	rollback                                                                      string
	confirmRestore                                                                bool
	inApp                                                                         string
	dir, data, log                                                                string
	silent, clean, keep, upgrade, allow, noLaunch, uninstall, desktop, menu, auto bool
}
type install struct {
	Dir, Version, Data, Uninstall string
	Key                           string
	Hive                          registry.Key
	View                          uint32
}
type metadata struct {
	Product, Version, SHA256, Data, InstalledAt string
	Desktop, Menu, AutoStart                    bool
	OwnerSID                                    string
}

func exists(p string) bool { _, e := os.Stat(p); return e == nil }
func ptr(s string) *uint16 {
	p, e := windows.UTF16PtrFromString(s)
	if e != nil {
		panic(e)
	}
	return p
}
func stringOf(s []uint16) string { return windows.UTF16ToString(s) }
func long(p string) string {
	if len(p) > 235 && filepath.IsAbs(p) && !strings.HasPrefix(p, "\\\\") {
		return "\\\\?\\" + p
	}
	return p
}
func clean(p string) string {
	return filepath.Clean(strings.TrimPrefix(strings.TrimSpace(p), "\\\\?\\"))
}
func child(base, p string) bool {
	return strings.HasPrefix(strings.ToLower(clean(p)), strings.ToLower(clean(base))+"\\")
}

var known = func(id *windows.KNOWNFOLDERID) string { s, _ := windows.KnownFolderPath(id, 0); return s }

func system() string    { p, _ := windows.GetWindowsDirectory(); return filepath.VolumeName(p) }
func onC(p string) bool { return equal(filepath.VolumeName(p), "C:") }
func dataDir(dir string) string {
	b, e := os.ReadFile(join(dir, "data.path"))
	if e == nil && len(b) > 0 {
		d := strings.TrimSpace(strings.TrimPrefix(string(b), "\ufeff"))
		if d == "" {
			return join(dir, "Data")
		}
		if !filepath.IsAbs(d) {
			d = join(dir, d)
		}
		return clean(d)
	}
	return join(dir, "Data")
}
func (o *options) actualData() string {
	if o.data != "" {
		return clean(o.data)
	}
	return dataDir(o.dir)
}
func parse(args []string) (options, error) {
	o := options{menu: true, desktop: true}
	for _, arg := range args {
		k, v, has := strings.Cut(strings.TrimLeft(arg, "-/"), "=")
		v = strings.Trim(v, "\"")
		switch strings.ToUpper(k) {
		case "S", "VERYSILENT":
			o.silent = true
		case "DIR", "DATA", "LOG":
			if !has || v == "" || !filepath.IsAbs(v) {
				return o, fail("参数 %s 需要完整路径", k)
			}
			switch strings.ToUpper(k) {
			case "DIR":
				o.dir = clean(v)
			case "DATA":
				o.data = clean(v)
			case "LOG":
				o.log = clean(v)
			}
		case "ROLLBACK":
			if !validID(v) {
				return o, fail("请指定有效的恢复点 ID")
			}
			o.rollback = v
		case "CONFIRM-RESTORE":
			o.confirmRestore = true
		case "INAPP":
			if !has || v == "" || v != version {
				return o, fail("安装包与目标版本不符")
			}
			o.inApp = v
		case "UPGRADE":
			o.upgrade = true
		case "CLEAN":
			o.clean = true
		case "KEEPDATA":
			o.keep = true
		case "NOLAUNCH":
			o.noLaunch = true
		case "ALLOW-DOWNGRADE":
			o.allow = true
		case "NODESKTOP":
			o.desktop = false
		case "NOMENU":
			o.menu = false
		case "AUTOSTART":
			o.auto = true
		case "REMOVE":
			o.uninstall = true
		default:
			return o, fail("无法识别参数 %s", arg)
		}
	}
	if o.rollback != "" && (!o.confirmRestore || !o.silent || !o.noLaunch || o.dir == "" || o.data != "" || o.inApp != "" || o.clean || o.uninstall || o.upgrade) {
		return o, fail("回滚会将程序、歌单和设置恢复到备份版本，须指定 /DIR、/S、/NOLAUNCH 和 /CONFIRM-RESTORE")
	}
	if o.inApp != "" && (!o.upgrade || !o.keep || !o.noLaunch || !o.silent || o.dir == "" || o.data != "" || o.uninstall) {
		return o, fail("应用内更新只允许原路径保留数据升级")
	}
	if o.upgrade && o.clean {
		return o, fail("/UPGRADE 和 /CLEAN 不可同时使用")
	}
	return o, nil
}

// Compare numeric components including the optional fourth (build) component.
func compare(a, b string) int {
	parts := func(s string) (v [4]int) {
		for i, x := range strings.Split(strings.TrimLeft(s, "vV"), ".") {
			if i == 4 {
				break
			}
			v[i], _ = strconv.Atoi(x)
		}
		return
	}
	x, y := parts(a), parts(b)
	for i := range x {
		if x[i] < y[i] {
			return -1
		}
		if x[i] > y[i] {
			return 1
		}
	}
	return 0
}
func fileVersion(file string) string {
	n, e := windows.GetFileVersionInfoSize(long(file), nil)
	if e != nil || n < 16 || n > 16*mib {
		return ""
	}
	b := make([]byte, n)
	if windows.GetFileVersionInfo(long(file), 0, n, unsafe.Pointer(&b[0])) != nil {
		return ""
	}
	var v *[4]uint32
	var size uint32
	if windows.VerQueryValue(unsafe.Pointer(&b[0]), "\\", unsafe.Pointer(&v), &size) != nil || size < 16 || v == nil {
		return ""
	}
	return fmt.Sprintf("%d.%d.%d.%d", v[2]>>16, v[2]&65535, v[3]>>16, v[3]&65535)
}
func regstr(h registry.Key, k, n string, view uint32) string {
	r, e := registry.OpenKey(h, k, registry.QUERY_VALUE|view)
	if e != nil {
		return ""
	}
	defer r.Close()
	s, _, _ := r.GetStringValue(n)
	return s
}
func installed() []install {
	var all []install
	for _, h := range []registry.Key{registry.CURRENT_USER, registry.LOCAL_MACHINE} {
		for _, v := range []uint32{registry.WOW64_64KEY, registry.WOW64_32KEY} {
			for _, base := range []string{arpBase, "Software\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\"} {
				root, e := registry.OpenKey(h, strings.TrimSuffix(base, "\\"), registry.ENUMERATE_SUB_KEYS|v)
				if e != nil {
					continue
				}
				names, _ := root.ReadSubKeyNames(-1)
				root.Close()
				for _, name := range names {
					if name == "" {
						continue
					}
					key := base + name
					get := func(n string) string { return regstr(h, key, n, v) }
					if !strings.HasPrefix(strings.ToLower(get("DisplayName")), "puretune") {
						continue
					}
					d := get("InstallLocation")
					if d == "" {
						continue
					}
					all = append(all, install{clean(d), get("DisplayVersion"), dataDir(d), get("UninstallString"), key, h, v})
				}
			}
		}
	}
	return all
}
func detect(dir string) install {
	info := install{Dir: dir, Data: dataDir(dir)}
	for _, prev := range installed() {
		if equal(prev.Dir, dir) {
			info = prev
			break
		}
	}
	var meta metadata
	if b, e := os.ReadFile(join(dir, "version.json")); e == nil && json.Unmarshal(b, &meta) == nil && (meta.Product == "" || meta.Product == product) {
		if info.Version == "" || compare(meta.Version, info.Version) > 0 {
			info.Version = meta.Version
		}
	}
	if v := fileVersion(join(dir, appExe)); v != "" && (info.Version == "" || compare(v, info.Version) > 0) {
		info.Version = v
	}
	if info.Version == "" && exists(join(dir, appExe)) {
		info.Version = "0.0.0.0"
	}
	if info.Uninstall == "" && exists(join(dir, uninstallExe)) {
		info.Uninstall = join(dir, uninstallExe)
	}
	return info
}
func defaultDir() string {
	if a := installed(); len(a) > 0 {
		return a[0].Dir
	}
	if d := regstr(registry.CURRENT_USER, "Software\\PureTune", "InstallDir", 0); d != "" && exists(join(d, appExe)) {
		return d
	}
	mask, _ := windows.GetLogicalDrives()
	for i := 0; i < 26; i++ {
		d := string(rune('A'+i)) + ":"
		if mask&(1<<i) == 0 || equal(d, system()) || windows.GetDriveType(ptr(d+"\\")) != windows.DRIVE_FIXED {
			continue
		}
		p := join(d+"\\", "Program Files", product)
		if _, e := volume(p); e == nil && writable(p) {
			return p
		}
	}
	return join(known(windows.FOLDERID_ProgramFiles), product)
}
func writable(p string) bool {
	for !exists(p) {
		parent := filepath.Dir(p)
		if parent == p {
			return false
		}
		p = parent
	}
	f, e := os.CreateTemp(p, ".PureTune-probe-")
	if e != nil {
		return false
	}
	f.Close()
	return os.Remove(f.Name()) == nil
}
func volume(p string) (uint64, error) {
	if !filepath.IsAbs(p) || strings.HasPrefix(p, "\\\\") || strings.ContainsAny(p[2:], "<>:\"|?*") || len(syscall.StringToUTF16(p)) >= 32000 {
		return 0, fail("请选择有效的本地磁盘路径，网络盘不受支持")
	}
	root := filepath.VolumeName(p) + "\\"
	if equal(root, p) {
		return 0, fail("请选择独立的子目录，不能安装在磁盘根目录")
	}
	typ := windows.GetDriveType(ptr(root))
	if typ == windows.DRIVE_REMOTE {
		return 0, fail("不支持网络盘，请选择本地磁盘")
	}
	if typ != windows.DRIVE_FIXED && typ != windows.DRIVE_REMOVABLE {
		return 0, fail("磁盘不可用或为只读介质")
	}
	var name [64]uint16
	var flags uint32
	if e := windows.GetVolumeInformation(ptr(root), nil, 0, nil, nil, &flags, &name[0], 64); e != nil {
		return 0, e
	}
	if flags&0x80000 != 0 {
		return 0, fail("磁盘为只读介质，无法写入")
	}
	if !equal(stringOf(name[:]), "NTFS") {
		return 0, fail("不支持 %s 格式（含 exFAT），请选择 NTFS 磁盘", stringOf(name[:]))
	}
	var avail uint64
	if e := windows.GetDiskFreeSpaceEx(ptr(root), &avail, nil, nil); e != nil {
		return 0, e
	}
	return avail, nil
}
func regularPath(p string) error {
	for {
		attr, e := windows.GetFileAttributes(ptr(long(p)))
		if e != nil && !os.IsNotExist(e) {
			return e
		}
		if e == nil && attr&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0 {
			return fail("路径含有链接或挂载点，请更换目录：%s", p)
		}
		parent := filepath.Dir(p)
		if parent == p {
			break
		}
		p = parent
	}
	return nil
}
func required() uint64 {
	f, e := os.Stat(join(source, appExe))
	if e != nil {
		return 0
	}
	return uint64(f.Size())*3/2 + 12*mib
}
func validate(o options) error {
	dir, data := o.dir, o.actualData()
	if len(windows.StringToUTF16(dir+o.data+o.log)) > 900 || len(windows.StringToUTF16(data)) > 900 {
		return fail("安装、数据与日志路径过长，请缩短路径")
	}
	for _, p := range []string{dir, data} {
		if _, e := volume(p); e != nil {
			return e
		}
		if e := regularPath(p); e != nil {
			return e
		}
	}
	if equal(dir, data) || child(data, dir) || child(dir, data) && !equal(data, join(dir, "Data")) {
		return fail("独立数据目录须与程序目录分开，或使用默认 Data 子目录")
	}
	for _, k := range []*windows.KNOWNFOLDERID{windows.FOLDERID_Windows, windows.FOLDERID_Profile, windows.FOLDERID_Desktop, windows.FOLDERID_Documents, windows.FOLDERID_ProgramFiles, windows.FOLDERID_ProgramFilesX86} {
		root := known(k)
		if equal(dir, root) || equal(data, root) || k == windows.FOLDERID_Windows && (child(root, dir) || child(root, data)) {
			return fail("不能使用系统或个人文件根目录")
		}
	}
	if o.uninstall {
		return nil
	}
	for _, k := range []*windows.KNOWNFOLDERID{windows.FOLDERID_RoamingAppData, windows.FOLDERID_LocalAppData, windows.FOLDERID_ProgramData, windows.FOLDERID_Documents} {
		if root := known(k); root != "" && (equal(data, root) || child(root, data)) {
			return fail("请在用户配置和文档目录之外存放数据")
		}
	}
	if o.log != "" {
		if _, e := volume(o.log); e != nil {
			return e
		}
		if e := regularPath(o.log); e != nil {
			return e
		}
	}
	available, _ := volume(dir)
	if available < required() {
		return fail("空间不足，需要至少 %d MB，当前剩余 %d MB", required()/mib+1, available/mib)
	}
	if !writable(dir) || !writable(data) {
		return fail("目录没有写入权限，请更换目录或以管理员权限安装")
	}
	return nil
}
func policy(o options, prev install) error {
	if prev.Version == "" {
		return nil
	}
	switch compare(prev.Version, version) {
	case 1:
		if !o.allow {
			return fail("已安装较新版本 %s，默认禁止降级。请使用 /allow-downgrade 明确允许", prev.Version)
		}
	case 0:
		if o.clean {
			return fail("版本相同，只能修复或退出")
		}
	}
	return nil
}
func checksum(p string) string {
	f, e := os.Open(p)
	if e != nil {
		return ""
	}
	defer f.Close()
	h := sha256.New()
	if _, e = io.Copy(h, f); e != nil {
		return ""
	}
	return hex.EncodeToString(h.Sum(nil))
}
func running(o options) []uint32 {
	var ids []uint32
	h, e := windows.CreateToolhelp32Snapshot(windows.TH32CS_SNAPPROCESS, 0)
	if e != nil {
		return nil
	}
	defer windows.CloseHandle(h)
	var pe windows.ProcessEntry32
	pe.Size = uint32(unsafe.Sizeof(pe))
	for e = windows.Process32First(h, &pe); e == nil; e = windows.Process32Next(h, &pe) {
		if !equal(stringOf(pe.ExeFile[:]), appExe) {
			continue
		}
		proc, e := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, pe.ProcessID)
		if e != nil {
			continue
		}
		b := make([]uint16, 32768)
		n := uint32(len(b))
		e = windows.QueryFullProcessImageName(proc, 0, &b[0], &n)
		windows.CloseHandle(proc)
		if e != nil {
			continue
		}
		path := clean(stringOf(b[:n]))
		if equal(path, join(o.dir, appExe)) || child(join(dataDir(o.dir), "Runtime"), path) || child(join(o.actualData(), "Runtime"), path) {
			ids = append(ids, pe.ProcessID)
		}
	}
	return ids
}
func hidden(exe string, args ...string) *exec.Cmd {
	c := exec.Command(exe, args...)
	c.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	return c
}
func closePlayer(o options) error {
	ids := running(o)
	if len(ids) == 0 {
		return nil
	}
	if o.silent {
		return fail("请先从系统托盘退出 PureTune")
	}
	if !question("检测到此目录中的 PureTune 正在运行。是否结束播放器后继续？未保存的进度可能丢失。") {
		return cancel
	}
	sys, _ := windows.GetSystemDirectory()
	if e := hidden(join(sys, "tasklist.exe"), "/FI", "IMAGENAME eq PureTune.exe", "/NH").Run(); e != nil {
		return e
	}
	for _, pid := range running(o) {
		if e := hidden(join(sys, "taskkill.exe"), "/PID", strconv.Itoa(int(pid)), "/FI", "IMAGENAME eq PureTune.exe", "/F").Run(); e != nil {
			return fail("无法关闭播放器，请手动退出后重试")
		}
	}
	return nil
}
func waitOld(prev install) error {
	exe := join(prev.Dir, uninstallExe)
	if !exists(exe) || prev.Key == "" || !strings.Contains(strings.ToLower(prev.Uninstall), strings.ToLower(exe)) {
		return fail("旧版缺少可验证的卸载程序，请改用覆盖安装")
	}
	ctx, done := context.WithTimeout(context.Background(), 35*time.Second)
	defer done()
	c := exec.CommandContext(ctx, exe, "/S", "/KEEPDATA", "/UPGRADE")
	if e := c.Run(); e != nil {
		return fail("旧版卸载失败：%w", e)
	}
	for {
		if (prev.Key == "" || regstr(prev.Hive, prev.Key, "DisplayName", prev.View) == "") && !exists(exe) {
			return nil
		}
		select {
		case <-ctx.Done():
			return fail("旧版卸载超时，未确认卸载完成")
		case <-time.After(150 * time.Millisecond):
		}
	}
}
func main() {
	runtime.LockOSThread()
	rc := start()
	// The Go runtime can exit with 2 on an unhandled failure. Use a distinct
	// internal cancellation status; the NSIS wrapper still returns 2 to callers.
	if rc == 2 && len(os.Args) > 1 && os.Args[1] == "--install" {
		rc = int(windows.ERROR_CANCELLED)
	}
	os.Exit(rc)
}
