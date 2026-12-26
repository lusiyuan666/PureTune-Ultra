package main

import (
	"context"
	"errors"
	"fmt"
	"golang.org/x/sys/windows"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"
)

func directoryID(p string) (string, error) {
	if err := regularPath(p); err != nil {
		return "", err
	}
	f, e := os.Open(p)
	if e != nil {
		return "", e
	}
	defer f.Close()
	var i windows.ByHandleFileInformation
	if e = windows.GetFileInformationByHandle(windows.Handle(f.Fd()), &i); e != nil {
		return "", e
	}
	return fmt.Sprintf("%08x-%08x%08x", i.VolumeSerialNumber, i.FileIndexHigh, i.FileIndexLow), nil
}
func validateJournal(d string, j journal) error {
	for _, p := range []string{j.SrcData, j.DestData} {
		if e := validatePath(p); e != nil {
			return e
		}
		if (overlap(d, p) && !equal(p, join(d, "Data"))) || overlap(recoveryRoot(d), p) {
			return fail("事务记录中的数据目录无效")
		}
	}
	if j.Point != nil && (!validID(j.Point.ID) || j.Point.Legacy != "") {
		return fail("事务恢复点无效")
	}
	return nil
}
func sameDir(p, id string) error {
	got, e := directoryID(p)
	if e != nil {
		return e
	}
	if id == "" || got != id {
		return fail("目录归属发生变化，已保留 %s", p)
	}
	return nil
}
func undoTree(src, dst, id, ts string, created string) error {
	bak := backupName(src, ts)
	if missing(bak) && id != "" {
		return sameDir(src, id)
	}
	if id != "" {
		if e := sameDir(bak, id); e != nil {
			return e
		}
	}
	if !missing(dst) && created != "" {
		if e := sameDir(dst, created); e != nil {
			return e
		}
		if err := regularTree(dst); err != nil {
			return err
		}
		if err := os.RemoveAll(dst); err != nil {
			return err
		}
	}
	if id != "" {
		if !missing(src) {
			return fail("恢复时发现新的目录，已保留 %s", src)
		}
		return os.Rename(bak, src)
	}
	return nil
}
func createDestination(path, marker string) error {
	if e := os.MkdirAll(filepath.Dir(path), 0755); e != nil {
		return e
	}
	if e := regularPath(path); e != nil {
		return e
	}
	// Mkdir (not MkdirAll) rejects any directory created by another process.
	if e := os.Mkdir(path, 0755); e != nil {
		return e
	}
	id, e := directoryID(path)
	if e != nil {
		return e
	}
	if e = atomicFile(marker, []byte(id)); e != nil {
		remove(path)
		return e
	}
	return nil
}
func reverseData(d string, j journal) error {
	w := join(d, journalName)
	// No directory that predates this transaction is a deletion target.
	if e := undoTree(j.SrcData, j.DestData, j.SourceID, j.Stamp, fileText(join(w, "created-data"))); e != nil {
		return e
	}
	cfg := join(d, "Config")
	return undoTree(cfg, cfg, j.ConfigID, j.Stamp, fileText(join(w, "created-config")))
}

var errHistorical = errors.New("原目录含独立恢复资料")

func retireMoved(src, id, ts string) error {
	if id == "" {
		return nil
	}
	backup := backupName(src, ts)
	if missing(backup) {
		return nil
	}
	if e := sameDir(backup, id); e != nil {
		return e
	}
	// A recognised older backup embedded in the old tree was intentionally
	// excluded from the copy. It cannot be treated as a disposable duplicate.
	if e := filepath.WalkDir(backup, func(p string, de os.DirEntry, err error) error {
		if err != nil {
			return err
		}
		if err = noLink(p); err != nil {
			return err
		}
		if p != backup && de.IsDir() && historical(p) {
			return fail("%w：%s", errHistorical, backup)
		}
		return nil
	}); e != nil {
		return e
	}
	if e := removable(backup); e != nil {
		return e
	}
	return os.RemoveAll(backup)
}
func finishCommitted(d string, j journal) error {
	work := join(d, journalName)
	if !exists(join(work, "done")) {
		return fail("安装尚未提交")
	}
	if j.Managed {
		if e := validateJournal(d, j); e != nil {
			return e
		}
		if j.Point != nil {
			if err := publishPoint(d, *j.Point); err != nil {
				return err
			}
		}
		if !j.InPlace {
			for path, id := range map[string]string{j.SrcData: j.SourceID, join(d, "Config"): j.ConfigID} {
				if err := retireMoved(path, id, j.Stamp); err != nil {
					logLine(options{dir: d}, "原目录副本已保留："+err.Error())
					if !errors.Is(err, errHistorical) {
						return err
					}
				}
			}
		}
	}
	if !j.InPlace && !j.Managed {
		remove(join(j.DestData, ".PureTune-copy-"+j.Stamp))
	}
	// Invalidate rollback before recursive cleanup so a crash cannot remove
	// done first and re-activate an old, already committed transaction.
	if e := remove(join(work, "state.json")); e != nil {
		return e
	}
	if err := os.RemoveAll(work); err != nil {
		return err
	}
	if j.Managed && (j.Point != nil || j.Fresh && !j.Keep) {
		// A rollback onto a pre-probe version must keep the selected point pinned.
		// The next successfully checked upgrade can rotate it.
		if j.PendingBoot {
			return nil
		}
		if e := rotate(d, j.Fresh && !j.Keep); e != nil {
			logLine(options{dir: d}, "恢复点轮换已推迟，保留旧副本："+e.Error())
		}
	}
	return nil
}
func checkRestored(m recoveryManifest, d, data string) error {
	for _, f := range m.Files {
		if f.Path == "Data/.puretune-owned" || !(f.Path == "Data" || f.Path == "Config" || strings.HasPrefix(f.Path, "Data/") || strings.HasPrefix(f.Path, "Config/")) {
			continue
		}
		path := join(d, f.Path)
		if rel, ok := strings.CutPrefix(f.Path, "Data/"); ok {
			path = join(data, rel)
		} else if f.Path == "Data" {
			path = data
		}
		st, e := os.Stat(path)
		if e != nil {
			return e
		}
		if (f.SHA256 == "") != st.IsDir() || f.SHA256 != "" && !equal(checksum(path), f.SHA256) {
			return fail("恢复文件校验失败：%s", f.Path)
		}
	}
	return nil
}

// Start the packaged launcher and WPF runtime in an isolated data directory.
// No user settings, instance activation, network or audio during the probe.
var startupCheck = probePlayer

func probePlayer(d string) error {
	exe := join(d, appExe)
	if v := fileVersion(exe); v == "" || compare(v, version) != 0 {
		return fail("播放器版本与安装包不一致")
	}
	tmp, e := os.MkdirTemp(join(d, journalName), "probe-")
	if e != nil {
		return e
	}
	ctx, cancelProbe := context.WithTimeout(context.Background(), 45*time.Second)
	defer cancelProbe()
	c := exec.CommandContext(ctx, exe, "--setup-check", "--data-dir", tmp)
	c.Dir, _ = windows.GetSystemDirectory() // CreateProcess rejects a working directory longer than MAX_PATH.
	c.Env = append(os.Environ(), "PURETUNE_SETUP_CHECK=1")
	c.SysProcAttr = hidden(exe).SysProcAttr
	err := c.Run()
	if c.ProcessState == nil || c.ProcessState.ExitCode() != 73 {
		return fail("播放器启动自检失败，已停止升级：%v", err)
	}
	return os.RemoveAll(tmp)
}
