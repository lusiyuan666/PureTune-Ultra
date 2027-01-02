//go:build !provision

package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
	"io"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"syscall"
	"time"
	"unsafe"
)

// All mutation targets are derived here; an interrupted transaction never
// supplies arbitrary commands or destination filenames for recovery.
var arp = arpBase + product
var owned = []string{appExe, uninstallExe, "version.json", "data.path"}
var names = []string{"DisplayName", "DisplayVersion", "Publisher", "DisplayIcon", "InstallLocation", "UninstallString", "QuietUninstallString", "InstallDate"}
var nums = []string{"NoModify", "NoRepair", "EstimatedSize"}

type journal struct {
	Stamp                              string
	Point                              *receipt
	Restore, Managed, PendingBoot      bool
	SourceID, ConfigID                 string
	Prev                               map[string]bool
	Strings                            map[string]string
	Numbers                            map[string]uint32
	SrcData, DestData                  string
	Data, Config, Fresh, Keep, InPlace bool
}

func desktop() string { return join(known(windows.FOLDERID_Desktop), "PureTune 音乐.lnk") }
func menu() string    { return join(known(windows.FOLDERID_Programs), "PureTune 音乐.lnk") }
func targets(d string) map[string]string {
	t := map[string]string{"desk": desktop(), "menu": menu()}
	for _, n := range owned {
		t[n] = join(d, n)
	}
	return t
}
func remove(p string) error {
	e := os.Remove(p)
	if os.IsNotExist(e) {
		return nil
	}
	return e
}

// Files replaced in the installation root are staged inside its journal so
// an abrupt power loss cannot strand a partial EXE in the app directory.
func tempArea(path string) string {
	d := filepath.Dir(path)
	if exists(join(d, journalName, "started")) {
		return join(d, journalName)
	}
	return d
}
func atomicFile(p string, data []byte) error {
	f, e := os.CreateTemp(tempArea(p), ".pt-")
	if e != nil {
		return e
	}
	defer os.Remove(f.Name())
	_, e = f.Write(data)
	if e == nil {
		e = f.Sync()
	}
	ce := f.Close()
	if e != nil {
		return e
	}
	if ce != nil {
		return ce
	}
	return windows.MoveFileEx(ptr(long(f.Name())), ptr(long(p)), windows.MOVEFILE_REPLACE_EXISTING|windows.MOVEFILE_WRITE_THROUGH)
}
func writeJSON(p string, v any) error {
	b, e := json.MarshalIndent(v, "", "  ")
	if e != nil {
		return e
	}
	return atomicFile(p, b)
}
func checkCancel() error {
	if stopping.Load() {
		return cancel
	}
	return nil
}
func copyFile(src, dst string, advance func(int)) error {
	return copyBuffered(src, dst, advance, make([]byte, 512*1024), -1)
}

// Copy into the destination volume, then replace only the complete file.
func copyBuffered(src, dst string, advance func(int), buf []byte, expected int64) error {
	return copyAndHash(src, dst, advance, buf, expected, nil)
}
func copyAndHash(src, dst string, advance func(int), buf []byte, expected int64, hash io.Writer) error {
	in, e := os.Open(src)
	if e != nil {
		return e
	}
	defer in.Close()
	if e = os.MkdirAll(filepath.Dir(dst), 0755); e != nil {
		return e
	}
	f, e := os.CreateTemp(tempArea(dst), ".pt-copy-")
	if e != nil {
		return e
	}
	defer os.Remove(f.Name())
	defer f.Close()
	var copied int64
	for {
		n, err := in.Read(buf)
		if n > 0 {
			if _, e = f.Write(buf[:n]); e != nil {
				return e
			}
			if hash != nil {
				if _, err := hash.Write(buf[:n]); err != nil {
					return err
				}
			}
			copied += int64(n)
			if expected >= 0 && copied > expected {
				return fail("备份期间源文件大小发生变化，请关闭占用数据的程序后重试")
			}
			if advance != nil {
				advance(n)
				if e = checkCancel(); e != nil {
					return e
				}
			}
		}
		if err == io.EOF {
			break
		}
		if err != nil {
			return err
		}
	}
	if expected >= 0 && copied != expected {
		return fail("备份期间源文件大小发生变化，未完成的副本不会作为备份使用")
	}
	if e = f.Sync(); e != nil {
		return e
	}
	if e = f.Close(); e != nil {
		return e
	}
	return windows.MoveFileEx(ptr(long(f.Name())), ptr(long(dst)), windows.MOVEFILE_REPLACE_EXISTING|windows.MOVEFILE_WRITE_THROUGH)
}
func tree(from, to string, advance func(int)) (uint64, error) {
	if to != "" && overlap(from, to) {
		return 0, fail("复制来源和目标目录不可重叠")
	}
	for _, p := range []string{from, to} {
		if p != "" {
			if err := regularPath(p); err != nil {
				return 0, err
			}
		}
	}
	var size uint64
	var buf []byte
	if to != "" {
		buf = make([]byte, 512*1024)
	}
	e := filepath.WalkDir(from, func(path string, d os.DirEntry, e error) error {
		if e != nil {
			return e
		}
		if stopping.Load() && advance != nil {
			return cancel
		}
		skip, e := pruneTree(path, d, from)
		if e != nil {
			return e
		}
		if skip {
			return filepath.SkipDir
		}
		rel, e := filepath.Rel(from, path)
		if e != nil {
			return e
		}
		if d.IsDir() {
			if to != "" {
				return os.MkdirAll(join(to, rel), 0755)
			}
			return nil
		}
		f, e := d.Info()
		if e != nil {
			return e
		}
		size += uint64(f.Size())
		if to != "" {
			return copyBuffered(path, join(to, rel), advance, buf, f.Size())
		}
		return nil
	})
	return size, e
}
func getRun() string { return regstr(registry.CURRENT_USER, runKey, runName, 0) }
func setRun(s string) error {
	k, _, e := registry.CreateKey(registry.CURRENT_USER, runKey, registry.SET_VALUE)
	if e != nil {
		return e
	}
	defer k.Close()
	if s != "" {
		return k.SetStringValue(runName, s)
	}
	if e = k.DeleteValue(runName); e == registry.ErrNotExist {
		return nil
	}
	return e
}
func setRegistration(values map[string]string, numbers map[string]uint32) error {
	if len(values) == 0 {
		err := registry.DeleteKey(registry.CURRENT_USER, arp)
		if err == registry.ErrNotExist {
			return nil
		}
		return err
	}
	k, _, e := registry.CreateKey(registry.CURRENT_USER, arp, registry.SET_VALUE)
	if e != nil {
		return e
	}
	defer k.Close()
	for _, n := range names {
		if s, ok := values[n]; ok {
			if e = k.SetStringValue(n, s); e != nil {
				return e
			}
		} else {
			k.DeleteValue(n)
		}
	}
	for _, n := range nums {
		if i, ok := numbers[n]; ok {
			if e = k.SetDWordValue(n, i); e != nil {
				return e
			}
		} else {
			k.DeleteValue(n)
		}
	}
	return nil
}
func register(o options) error {
	exe := join(o.dir, appExe)
	un := "\"" + join(o.dir, uninstallExe) + "\""
	s := map[string]string{"DisplayName": appTitle, "DisplayVersion": version, "Publisher": publisher, "DisplayIcon": "\"" + exe + "\",0", "InstallLocation": o.dir, "UninstallString": un, "QuietUninstallString": un + " /S", "InstallDate": time.Now().Format("20060102")}
	info, err := os.Stat(exe)
	if err != nil {
		return err
	}
	if e := setRegistration(s, map[string]uint32{"NoModify": 1, "NoRepair": 1, "EstimatedSize": uint32(info.Size()/1024 + 4096)}); e != nil {
		return e
	}
	command := ""
	if o.auto {
		command = "\"" + exe + "\" --background"
		if len(windows.StringToUTF16(command)) > 260 {
			return fail("Windows 启动项命令上限为 260 字符，请取消开机自启或缩短路径")
		}
	}
	if current := getRun(); current != "" && !equal(current, "\""+exe+"\" --background") {
		if o.auto {
			return fail("开机启动项已指向另一份 PureTune，请先关闭原副本的自启")
		}
		return nil
	}
	return setRun(command)
}

// Native ShellLink and IPersistFile. No scripting host or PowerShell dependency.
func shortcut(path, exe string) error {
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	if e := windows.CoInitializeEx(0, windows.COINIT_APARTMENTTHREADED); e != nil && e != windows.Errno(1) {
		return e
	}
	defer windows.CoUninitialize()
	cls, _ := windows.GUIDFromString("{00021401-0000-0000-C000-000000000046}")
	iid, _ := windows.GUIDFromString("{000214F9-0000-0000-C000-000000000046}")
	pf, _ := windows.GUIDFromString("{0000010b-0000-0000-C000-000000000046}")
	var link, file **[24]uintptr
	r, _, _ := windows.NewLazySystemDLL("ole32.dll").NewProc("CoCreateInstance").Call(uintptr(unsafe.Pointer(&cls)), 0, 1, uintptr(unsafe.Pointer(&iid)), uintptr(unsafe.Pointer(&link)))
	if int32(r) < 0 {
		return fail("无法创建快捷方式 0x%x", r)
	}
	defer comCall(link, 2)
	if len(windows.StringToUTF16(exe)) > 259 {
		// SetPath uses a MAX_PATH buffer on older versions of the shell. Pass
		// an absolute item ID list instead, without a redundant working directory.
		var pidl uintptr
		parse := windows.NewLazySystemDLL("shell32.dll").NewProc("SHParseDisplayName")
		for _, path := range []string{exe, long(exe)} {
			r, _, _ = parse.Call(uintptr(unsafe.Pointer(ptr(path))), 0, uintptr(unsafe.Pointer(&pidl)), 0, 0)
			if int32(r) >= 0 && pidl != 0 {
				break
			}
		}
		if pidl == 0 {
			return fail("系统外壳无法识别长路径，请关闭快捷方式或缩短路径")
		}
		defer windows.NewLazySystemDLL("ole32.dll").NewProc("CoTaskMemFree").Call(pidl)
		if e := comCall(link, 5, pidl); e != nil {
			return e
		}
	} else {
		if e := comCall(link, 20, uintptr(unsafe.Pointer(ptr(exe)))); e != nil {
			return e
		}
		if e := comCall(link, 9, uintptr(unsafe.Pointer(ptr(filepath.Dir(exe))))); e != nil {
			return e
		}
	}
	if e := comCall(link, 0, uintptr(unsafe.Pointer(&pf)), uintptr(unsafe.Pointer(&file))); e != nil {
		return e
	}
	defer comCall(file, 2)
	return comCall(file, 6, uintptr(unsafe.Pointer(ptr(path))), 1)
}

//go:uintptrescapes
func comCall(obj **[24]uintptr, index int, params ...uintptr) error {
	if obj == nil {
		return fail("无法初始化快捷方式接口")
	}
	r, _, _ := syscall.SyscallN((*obj)[index], append([]uintptr{uintptr(unsafe.Pointer(obj))}, params...)...)
	if int32(r) < 0 {
		return fail("无法保存快捷方式 (%d) 0x%x", index, r)
	}
	return nil
}
func snapshot(o options, j *journal) error {
	work := join(o.dir, journalName)
	if e := os.Mkdir(work, 0700); e != nil {
		return e
	}
	if e := atomicFile(join(work, "owner"), []byte(product)); e != nil {
		remove(work)
		return e
	}
	j.Strings = map[string]string{}
	j.Numbers = map[string]uint32{}
	j.Prev = map[string]bool{}
	for name, path := range targets(o.dir) {
		if !exists(path) {
			continue
		}
		if e := regularPath(path); e != nil {
			return e
		}
		if e := copyFile(path, join(work, name), func(int) {}); e != nil {
			return e
		}
		j.Prev[name] = true
	}
	if k, e := registry.OpenKey(registry.CURRENT_USER, arp, registry.QUERY_VALUE); e == nil {
		defer k.Close()
		for _, n := range names {
			if s, _, e := k.GetStringValue(n); e == nil {
				j.Strings[n] = s
			}
		}
		for _, n := range nums {
			if x, _, e := k.GetIntegerValue(n); e == nil {
				j.Numbers[n] = uint32(x)
			}
		}
	}
	if e := atomicFile(join(work, "startup"), []byte(getRun())); e != nil {
		return e
	}
	return writeJSON(join(work, "state.json"), j)
}
func backupName(d, ts string) string { return d + ".bak-" + ts }

func backupError(src string, err error) error {
	if errors.Is(err, cancel) {
		return err
	}
	if errors.Is(err, windows.ERROR_ACCESS_DENIED) || errors.Is(err, windows.ERROR_SHARING_VIOLATION) || errors.Is(err, windows.ERROR_LOCK_VIOLATION) {
		return fail("无法备份 %s。文件被占用或权限不足，请从托盘退出 PureTune，关闭正在使用该目录的程序并确认读写权限后重试。请勿删除原数据。%w", src, err)
	}
	return fail("备份 %s 失败，请检查剩余空间和目录权限。%w", src, err)
}

func restoreDir(original, dest string, had bool, ts string) error {
	backup := backupName(original, ts)
	if had && !exists(backup) {
		return nil
	}
	if exists(dest) {
		if e := os.RemoveAll(dest); e != nil {
			return e
		}
	}
	if had {
		return os.Rename(backup, original)
	}
	return nil
}
func recoverInstall(d string) error {
	w := join(d, journalName)
	if !exists(w) {
		return nil
	}
	if e := regularPath(w); e != nil {
		return e
	}
	if e := regularTree(w); e != nil {
		return e
	}
	if owner, e := os.ReadFile(join(w, "owner")); os.IsNotExist(e) && missing(join(w, "owner")) {
		return preserveLegacyProbe(d)
	} else if e != nil || string(owner) != product {
		return fail("发现未知的安装恢复目录，请检查 %s", w)
	}
	if missing(join(w, "state.json")) {
		return discardJournal(w)
	}
	var j journal
	b, e := os.ReadFile(join(w, "state.json"))
	if e != nil {
		return e
	}
	if json.Unmarshal(b, &j) != nil {
		return fail("安装恢复记录损坏，请保留 %s", w)
	}
	if _, e = time.Parse("20060102-150405.000", j.Stamp); e != nil {
		return e
	}
	// A crash before the backup rename leaves the original directory untouched.
	if j.Managed {
		if e = validateJournal(d, j); e != nil {
			return e
		}
	}
	if e = regularPath(j.DestData); e != nil {
		return e
	}
	if e = regularPath(j.SrcData); e != nil {
		return e
	}
	if exists(join(w, "done")) {
		return finishCommitted(d, j)
	}
	// Validate all rollback inputs before changing even one live file. A
	// missing map entry otherwise looks like a target that must be deleted.
	if j.Prev == nil || j.Numbers == nil || j.Strings == nil {
		return fail("安装恢复记录不完整，已保留现场：%s", w)
	}
	startup, e := os.ReadFile(join(w, "startup"))
	if e != nil {
		return fail("无法核对启动设置，已保留现场：%w", e)
	}
	for n := range targets(d) {
		info, x := os.Lstat(join(w, n))
		if (x != nil && !os.IsNotExist(x)) || (x == nil && !info.Mode().IsRegular()) || j.Prev[n] != (x == nil) {
			return fail("安装恢复文件与记录不一致，已保留现场：%s", n)
		}
	}
	if exists(join(w, "started")) && !j.InPlace {
		if j.Managed {
			if e = reverseData(d, j); e != nil {
				return e
			}
		} else if !equal(j.DestData, join(d, "Data")) || !equal(j.SrcData, join(d, "Data")) {
			if !exists(join(w, "custom")) {
				return fail("自定义数据路径需要人工核对")
			}
			// Never recursively remove an external path. Park only our marked copy.
			if exists(join(j.DestData, ".PureTune-copy-"+j.Stamp)) {
				if e = os.Rename(j.DestData, j.DestData+".interrupted-"+j.Stamp); e != nil {
					return e
				}
			}
			if exists(backupName(j.SrcData, j.Stamp)) && !exists(j.SrcData) {
				if e = os.Rename(backupName(j.SrcData, j.Stamp), j.SrcData); e != nil {
					return e
				}
			}
		} else if e = restoreDir(j.SrcData, j.DestData, j.Data, j.Stamp); e != nil {
			return e
		}
		if j.Config && !j.Managed {
			c := join(d, "Config")
			if e = restoreDir(c, c, true, j.Stamp); e != nil {
				return e
			}
		}
	}
	for n, path := range targets(d) {
		if j.Prev[n] {
			if h := checksum(join(w, n)); h != "" && equal(h, checksum(path)) {
				continue
			}
			e = copyFile(join(w, n), path, nil)
		} else {
			e = remove(path)
		}
		if e != nil {
			return e
		}
	}
	if e = setRegistration(j.Strings, j.Numbers); e != nil {
		return e
	}
	if e = setRun(string(startup)); e != nil {
		return e
	}
	return discardJournal(w)
}

// In-place updates have no recovery manifest. Retain the program and
// directory consistency checks without opening any library files.
func checkInPlace(d string, prior metadata, data string) error {
	recorded := prior.Data
	if !filepath.IsAbs(recorded) {
		recorded = join(d, recorded)
	}
	if !equal(clean(recorded), data) || !equal(dataDir(d), data) {
		return fail("原数据目录与安装记录不符，请检查 data.path，未更改程序和数据")
	}
	if info, err := os.Stat(data); err != nil || !info.IsDir() {
		return fail("无法访问原数据目录，请检查磁盘与路径，未更改程序和数据")
	}
	if prior.Version == "" || len(prior.SHA256) != 64 || !equal(checksum(join(d, appExe)), prior.SHA256) {
		return fail("旧版程序与版本记录不符，已保留原文件")
	}
	if v := fileVersion(join(d, appExe)); (v == "" && fileVersion(join(source, appExe)) != "") || (v != "" && compare(v, prior.Version) != 0) {
		return fail("旧版程序版本与安装记录不一致，已保留原文件")
	}
	return nil
}

func doInstall(o options, report func(int, string)) (err error) {
	// Also guard preflight and recovery failures in the GUI worker. Never log
	// exception text that might include the contents of a user file.
	defer func() {
		if fault := recover(); fault != nil {
			err = fail("安装程序遇到异常（%T）。请保留原目录和安装日志，重新运行安装包以恢复。", fault)
		}
	}()
	log := func(msg string) { logLine(o, msg) }
	step := func(n int, text string) error { report(n, text); log(text); return checkCancel() }
	if err = validatePath(o.dir); err != nil {
		return err
	}
	unlock, e := lockInstance(o.dir)
	if e != nil {
		return e
	}
	defer unlock()
	sid, err := ownerSID()
	if err != nil {
		return err
	}
	if o.inApp != "" {
		var installed metadata
		if !equal(clean(regstr(registry.CURRENT_USER, arp, "InstallLocation", 0)), o.dir) ||
			readMeta(o.dir, &installed) != nil || (installed.OwnerSID != "" && installed.OwnerSID != sid) {
			return fail("应用内升级须使用原安装账号，请在原账号下重试")
		}
	}
	if exists(join(o.dir, journalName)) {
		if err = closePlayer(o); err != nil {
			return err
		}
		if err = step(0, "正在处理上次未完成的安装"); err != nil {
			return err
		}
		if err = recoverInstall(o.dir); err != nil {
			return err
		}
	}
	var restore *recoveryManifest
	if o.rollback != "" {
		if !o.confirmRestore || !o.silent || !o.noLaunch {
			return fail("必须明确确认恢复数据")
		}
		c, x := loadCatalog(o.dir)
		if x != nil {
			return x
		}
		for _, r := range c.Points {
			if r.ID != o.rollback {
				continue
			}
			m, x := verifyReceipt(o.dir, r)
			if x != nil {
				return x
			}
			var meta metadata
			base := pointDir(o.dir, r)
			if x = readMeta(base, &meta); x != nil {
				return x
			}
			oldVersion, oldSource, oldHash := version, source, digest
			defer func() { version, source, digest = oldVersion, oldSource, oldHash }()
			version, source, digest = m.From, base, meta.SHA256
			o.data, o.allow, o.keep = m.DataDir, true, true
			o.desktop, o.menu, o.auto = meta.Desktop, meta.Menu, meta.AutoStart
			restore = &m
			break
		}
		if restore == nil || !exists(join(o.dir, appExe)) {
			return fail("未找到已登记的恢复点或当前程序")
		}
	}
	if err = validate(o); err != nil {
		return err
	}
	for _, dir := range []string{dataDir(o.dir), o.actualData()} {
		if err = validatePath(dir); err != nil {
			return err
		}
		if overlap(recoveryRoot(o.dir), dir) {
			return fail("备份目录不能位于数据目录中或包含数据目录")
		}
	}
	for _, p := range []string{"Config", "Logs", "version.json", "data.path", "Data", appExe, uninstallExe} {
		if err = regularPath(join(o.dir, p)); err != nil {
			return err
		}
	}
	if o.log != "" {
		for _, n := range owned {
			if equal(o.log, join(o.dir, n)) {
				return fail("日志路径与程序文件冲突")
			}
		}
	}
	if err = closePlayer(o); err != nil {
		return err
	}
	if err = os.MkdirAll(o.dir, 0755); err != nil {
		return err
	}
	prev := detect(o.dir)
	if err = policy(o, prev); err != nil {
		return err
	}
	if reg := regstr(registry.CURRENT_USER, arp, "InstallLocation", 0); reg != "" && !equal(clean(reg), o.dir) {
		return fail("已有安装位于 %s，请先在原目录升级或卸载", reg)
	}
	if prev.Version == "" {
		for _, n := range []string{"Config", "Data", uninstallExe, "version.json", "data.path"} {
			if exists(join(o.dir, n)) && !(n == "Data" && exists(join(o.dir, n, ".puretune-owned"))) {
				return fail("目标位置已有同名文件或数据，请选择独立的安装目录")
			}
		}
	}
	var prior metadata
	registered := readMeta(o.dir, &prior) == nil && prior.Product == product
	if o.inApp != "" {
		if !registered || !equal(prev.Data, o.actualData()) || !exists(prev.Data) || prev.Version == "" {
			return fail("应用内更新找不到原始安装目录或数据")
		}
		// Leave the user's current shortcuts and logon preference untouched.
		o.desktop, o.menu = prior.Desktop, prior.Menu
		o.auto = equal(getRun(), "\""+join(o.dir, appExe)+"\" --background")
	}
	for path, enabled := range map[string]bool{desktop(): o.desktop, menu(): o.menu} {
		if o.inApp != "" {
			break
		}
		if enabled && exists(path) && (!registered || equal(path, desktop()) && !prior.Desktop || equal(path, menu()) && !prior.Menu) {
			return fail("已存在同名快捷方式，请取消该快捷方式选项或先移走它：%s", path)
		}
	}
	if prev.Hive == registry.LOCAL_MACHINE {
		return fail("检测到整机安装，请先使用原安装程序卸载该版本")
	}
	if err = regularPath(prev.Data); err != nil {
		return err
	}
	if _, err = volume(prev.Data); err != nil {
		return err
	}
	if !equal(prev.Data, join(o.dir, "Data")) && exists(prev.Data) && !exists(join(prev.Data, ".puretune-owned")) {
		return fail("已有外部数据目录缺少归属标记，已停止安装")
	}
	if equal(prev.Data, o.dir) || child(prev.Data, o.dir) || child(o.dir, prev.Data) && !equal(prev.Data, join(o.dir, "Data")) {
		return fail("旧版数据路径异常")
	}
	work := join(o.dir, journalName)
	j := journal{Stamp: stamp, Managed: true, Restore: restore != nil, PendingBoot: restore != nil && compare(restore.From, "1.2.61") < 0, SrcData: prev.Data, DestData: o.actualData(), Data: exists(prev.Data), Config: exists(join(o.dir, "Config")), Fresh: o.clean, Keep: !o.clean || o.keep}
	// Same-directory upgrades and repairs must not rename live Data/Config.
	// Store the recovery mode in the journal before touching any program files.
	// A reinstall after uninstall /KEEPDATA has no previous installation
	// metadata. It must establish a new ownership token like a fresh install.
	j.InPlace = !j.Restore && !j.Fresh && equal(j.SrcData, j.DestData) && prev.Version != ""
	if !equal(j.SrcData, j.DestData) && (child(j.SrcData, j.DestData) || child(j.DestData, j.SrcData)) {
		return fail("新旧数据目录不能相互包含")
	}
	if !equal(j.SrcData, j.DestData) && exists(j.DestData) {
		return fail("自定义数据目录已存在，请使用空的新目录，避免覆盖原文件")
	}
	if err = regularPath(j.SrcData); err != nil {
		return err
	}
	if onC(j.DestData) {
		log("已确认数据保存在 C 盘")
	}
	if err = step(1, "正在校验安装文件"); err != nil {
		return err
	}
	if !equal(checksum(join(source, appExe)), digest) {
		return fail("主程序 SHA-256 校验失败")
	}
	// The in-app updater logs under Data. Keep that file stable until commit.
	unHash := uninstallDigest
	// Restores use the signed-off digest from the verified recovery point.
	if restore != nil {
		unHash = ""
		for _, entry := range restore.Files {
			if equal(entry.Path, uninstallExe) {
				unHash = entry.SHA256
			}
		}
	}
	locked, err := lockPayload(join(source, uninstallExe), unHash)
	if err != nil {
		return err
	}
	defer func() {
		if locked != nil {
			locked.Close()
		}
	}()
	originalLog := o.log
	if o.log != "" && (overlap(o.log, j.SrcData) || overlap(o.log, j.DestData) || overlap(o.log, join(o.dir, "Config"))) {
		o.log = ""
	}
	var total, done uint64
	var plan *recoveryPlan
	if prev.Version != "" && j.Keep && !registered {
		return fail("旧版本缺少可验证的版本记录，已保留原程序和数据")
	}
	// Ordinary upgrades and repairs never consult the recovery catalog.
	// Only operations that replace or move data need a new recovery point.
	if j.InPlace {
		if err = checkInPlace(o.dir, prior, j.SrcData); err != nil {
			return err
		}
	} else if prev.Version != "" && j.Keep {
		if err = step(2, "正在核对已有恢复点"); err != nil {
			return err
		}
		c, x := beginCatalogProgress(o, prior, report)
		if x != nil {
			return backupError(prev.Data, x)
		}
		plan, x = planBackup(o.dir, o.dir, j.SrcData, prior.Version, version, transactionID(), c.Last+1)
		if x != nil {
			return backupError(prev.Data, x)
		}
		total = plan.size
	}
	var copyBytes, configBytes uint64
	if !j.InPlace && j.Keep {
		dataPath, configPath := j.SrcData, join(o.dir, "Config")
		if j.Restore {
			dataPath, configPath = join(source, "Data"), join(source, "Config")
		}
		for _, path := range []string{dataPath, configPath} {
			if missing(path) {
				continue
			}
			size, x := tree(path, "", nil)
			if x != nil {
				return backupError(path, x)
			}
			if equal(path, configPath) {
				configBytes = size
			} else {
				copyBytes += size
			}
		}
		total += copyBytes + configBytes
	}
	if err = preflight(o, j, plan, copyBytes, configBytes); err != nil {
		return err
	}
	f, statErr := os.Stat(join(source, appExe))
	if statErr != nil || f.Size() <= 0 {
		return fail("无法读取安装包中的播放器，请重新打开安装包")
	}
	total += uint64(f.Size())
	if err = step(4, "正在准备程序文件"); err != nil {
		return err
	}
	defer func() {
		if fault := recover(); fault != nil {
			err = fail("安装中断（%T），请查看安装目录中 Logs 下的安装日志。", fault)
		}
		if err != nil {
			log("正在恢复安装前状态")
			report(0, "正在恢复安装前状态")
			if x := recoverInstall(o.dir); x != nil {
				err = fail("%v。恢复未完成，重试安装可继续恢复：%w", err, x)
			}
		}
	}()
	// A stale backup cannot serve as the rollback source for a new transaction.
	if !j.InPlace && (j.Data && exists(backupName(j.SrcData, stamp)) || j.Config && exists(backupName(join(o.dir, "Config"), stamp))) {
		return fail("同名备份已存在，请重新打开安装包后再试。")
	}
	if !j.InPlace {
		if j.Data {
			if j.SourceID, err = directoryID(j.SrcData); err != nil {
				return err
			}
		}
		if j.Config {
			if j.ConfigID, err = directoryID(join(o.dir, "Config")); err != nil {
				return err
			}
		}
	}
	if err = snapshot(o, &j); err != nil {
		return err
	}
	if !equal(j.SrcData, join(o.dir, "Data")) || !equal(j.SrcData, j.DestData) {
		if err = atomicFile(join(work, "custom"), nil); err != nil {
			return err
		}
	}
	if err = atomicFile(join(work, "started"), nil); err != nil {
		return err
	}
	if j.InPlace {
		if err = step(7, "正在原位更新，保留数据与配置"); err != nil {
			return err
		}
	} else if err = step(7, "正在准备数据目录"); err != nil {
		return err
	}
	progress := func(text string) func(int) {
		// Log the phase even when an external interruption prevents normal error
		// handling. Keep filenames, account information and media URLs out.
		log(text)
		last, bucket := -1, -1
		return func(n int) {
			done += uint64(n)
			percent := 12 + int(74*done/total)
			if percent != last {
				last = percent
				report(percent, text)
				if current := percent / 10; current != bucket {
					bucket = current
					log(fmt.Sprintf("%s · 总进度 %d%%", text, percent))
				}
			}
		}
	}

	if plan != nil {
		if err = stagePoint(o, &j, plan, progress("正在备份用户数据")); err != nil {
			return backupError(j.SrcData, err)
		}
	}
	if j.Data && !j.InPlace {
		if err = os.Rename(j.SrcData, backupName(j.SrcData, stamp)); err != nil {
			return backupError(j.SrcData, err)
		}
	}
	cfg := join(o.dir, "Config")
	if j.Config && !j.InPlace {
		if err = os.Rename(cfg, backupName(cfg, stamp)); err != nil {
			return backupError(cfg, err)
		}
	}
	if o.clean && prev.Version != "" {
		if err = step(12+int(74*done/total), "正在卸载旧版本"); err != nil {
			return err
		}
		if err = waitOld(prev); err != nil {
			return err
		}
	}
	if !j.InPlace {
		if err = createDestination(j.DestData, join(work, "created-data")); err != nil {
			return err
		}
	} else if err = os.MkdirAll(j.DestData, 0755); err != nil {
		return err
	}
	if j.Keep && !j.InPlace {
		dataFrom, cfgFrom := backupName(j.SrcData, stamp), backupName(cfg, stamp)
		if j.Restore {
			dataFrom, cfgFrom = join(source, "Data"), join(source, "Config")
		}
		if !missing(dataFrom) {
			if _, err = tree(dataFrom, j.DestData, progress("正在恢复用户数据")); err != nil {
				return err
			}
		}
		if !missing(cfgFrom) {
			if err = createDestination(cfg, join(work, "created-config")); err != nil {
				return err
			}
			if _, err = tree(cfgFrom, cfg, progress("正在恢复配置")); err != nil {
				return err
			}
		}
	}
	if err = step(12+int(74*done/total), "正在安装播放器"); err != nil {
		return err
	}
	if err = copyFile(join(source, appExe), join(o.dir, appExe), progress("正在复制播放器")); err != nil {
		return err
	}
	if err = copyFile(join(source, uninstallExe), join(o.dir, uninstallExe), nil); err != nil {
		return err
	}
	// The source may itself be the oldest point retired by finishCommitted.
	if err = locked.Close(); err != nil {
		return err
	}
	locked = nil
	if !equal(checksum(join(o.dir, appExe)), digest) {
		return fail("安装后的主程序校验失败")
	}
	if err = step(89, "正在写入版本和数据目录"); err != nil {
		return err
	}
	data := "Data"
	if !equal(j.DestData, join(o.dir, "Data")) {
		data = j.DestData
		err = atomicFile(join(o.dir, "data.path"), []byte(data))
	} else {
		err = remove(join(o.dir, "data.path"))
	}
	if err != nil {
		return err
	}
	if (!j.InPlace || !j.Data) && (!j.Data || exists(join(j.DestData, ".puretune-owned")) || !j.Keep || !equal(j.SrcData, j.DestData)) {
		if err = atomicFile(join(j.DestData, ".puretune-owned"), []byte(stamp)); err != nil {
			return err
		}
	}
	installedAt := stamp
	if j.InPlace && j.Data && registered && prior.InstalledAt != "" {
		// Keep the original ownership token paired with .puretune-owned.
		installedAt = prior.InstalledAt
	}
	if err = writeJSON(join(o.dir, "version.json"), metadata{product, version, digest, data, installedAt, o.desktop, o.menu, o.auto, sid}); err != nil {
		return err
	}
	if err = step(92, "正在创建快捷方式"); err != nil {
		return err
	}
	for path, enabled := range map[string]bool{desktop(): o.desktop, menu(): o.menu} {
		if o.inApp != "" {
			break
		}
		if enabled {
			err = shortcut(path, join(o.dir, appExe))
		} else if registered && (equal(path, desktop()) && prior.Desktop || equal(path, menu()) && prior.Menu) {
			err = remove(path)
		}
		if err != nil {
			return err
		}
	}
	if err = step(97, "正在登记 Windows 应用"); err != nil {
		return err
	}
	if err = register(o); err != nil {
		return err
	}
	if err = checkCancel(); err != nil {
		return err
	}
	var after metadata
	if readMeta(o.dir, &after) != nil || after.Version != version || !equal(after.SHA256, digest) || !equal(dataDir(o.dir), j.DestData) ||
		regstr(registry.CURRENT_USER, arp, "DisplayVersion", 0) != version || !equal(checksum(join(o.dir, uninstallExe)), unHash) {
		return fail("更新后版本或目录校验失败")
	}
	if o.inApp != "" && (!equal(o.actualData(), j.SrcData) || compare(fileVersion(join(o.dir, appExe)), o.inApp) != 0) {
		return fail("应用内更新后版本校验失败")
	}
	if err = step(98, "正在验证播放器启动"); err != nil {
		return err
	}
	if !j.Restore {
		if err = startupCheck(o.dir); err != nil {
			return err
		}
	} else {
		if err = checkRestored(*restore, o.dir, j.DestData); err != nil {
			return err
		}
		if compare(restore.From, "1.2.61") >= 0 {
			if err = startupCheck(o.dir); err != nil {
				return err
			}
		}
	}
	if err = checkCancel(); err != nil {
		return err
	}
	if j.Point != nil && !equal(checksum(join(work, "point", "manifest.json")), j.Point.SHA256) {
		return fail("提交前备份清单异常")
	}
	if plan != nil && !j.InPlace && !j.Restore {
		if err = checkRestored(plan.recoveryManifest, o.dir, j.DestData); err != nil {
			return err
		}
	}
	if err = atomicFile(join(work, "done"), nil); err != nil {
		return err
	}
	if j.Point != nil {
		report(99, "正在登记并核对恢复点")
	} else {
		report(99, "正在完成安装")
	}
	if err = finishCommitted(o.dir, j); err != nil {
		log("已安装，保留恢复日志，下次继续：" + err.Error())
	}
	report(100, "安装完成")
	o.log = originalLog
	log("安装完成")
	return nil
}
func logLine(o options, msg string) {
	paths := []string{o.log}
	if exists(o.dir) && !o.uninstall {
		paths = append(paths, join(o.dir, "Logs", "install-"+stamp+".log"))
	}
	for i, p := range paths {
		if p == "" || !filepath.IsAbs(p) || strings.HasPrefix(p, "\\\\") || regularPath(p) != nil {
			continue
		}
		conflict := overlap(p, recoveryRoot(o.dir)) || overlap(p, join(o.dir, journalName))
		for _, n := range owned {
			if equal(p, join(o.dir, n)) {
				conflict = true
			}
		}
		if conflict {
			continue
		}
		// /LOG may point into Data, even before preflight or during recovery.
		// Creating its parents can hide a missing library or block a rename.
		// Only the installer's own Logs directory is safe to create here.
		if i != 0 && os.MkdirAll(filepath.Dir(p), 0755) != nil {
			continue
		}
		f, e := os.OpenFile(p, os.O_APPEND|os.O_CREATE|os.O_WRONLY, 0644)
		if e == nil {
			fmt.Fprintf(f, "%s  %s\n", time.Now().Format(time.RFC3339), msg)
			f.Close()
		}
	}
}
