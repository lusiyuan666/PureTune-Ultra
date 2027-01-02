//go:build !provision

package main

import (
	"errors"
	"os"
	"strings"
	"time"

	"golang.org/x/sys/windows"
)

func probeName(name string) bool {
	suffix, ok := strings.CutPrefix(name, "probe-")
	return ok && len(suffix) > 0 && len(suffix) <= 10 && strings.Trim(suffix, "0123456789") == ""
}

// Only retry cleanup of disposable --setup-check data, never installation,
// validation, user data or rollback operations.
func removeProbe(path string) error {
	for _, delay := range []time.Duration{0, 40, 80, 160, 320, 480} {
		time.Sleep(delay * time.Millisecond)
		err := os.RemoveAll(path)
		if err == nil {
			return nil
		}
		if !errors.Is(err, windows.ERROR_SHARING_VIOLATION) && !errors.Is(err, windows.ERROR_LOCK_VIOLATION) &&
			!errors.Is(err, windows.ERROR_ACCESS_DENIED) && !errors.Is(err, windows.ERROR_DIR_NOT_EMPTY) {
			return err
		}
	}
	return fail("临时自检文件仍被占用或没有清理权限。请稍后在原目录重新运行安装包，无需删除用户数据。")
}

// Called only after commit, completed rollback or recovery of a journal
// with no state. Invalidate rollback first. Never lose the ownership marker
// while an executable is locked; the next install can then finish cleanup.
func discardJournal(work string) error {
	if err := remove(join(work, "state.json")); err != nil {
		return err
	}
	entries, err := os.ReadDir(work)
	if err != nil {
		return err
	}
	for _, entry := range entries {
		if entry.Name() == "owner" {
			continue
		}
		path := join(work, entry.Name())
		if entry.IsDir() && probeName(entry.Name()) {
			err = removeProbe(path)
		} else {
			err = os.RemoveAll(path)
		}
		if err != nil {
			return err
		}
	}
	if err = remove(join(work, "owner")); err != nil {
		return err
	}
	if err = remove(work); err != nil {
		// A new entry or directory handle may have appeared during cleanup.
		if f, e := os.OpenFile(join(work, "owner"), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600); e == nil {
			_, _ = f.WriteString(product)
			_ = f.Close()
		}
	}
	return err
}

// Earlier versions could unlink owner before hitting a locked probe EXE.
// An unowned directory must never be deleted or trusted for rollback.
// After regularTree has excluded links, preserve only this exact legacy
// shape by moving it intact to a unique sibling. Reject any extra entries.
func preserveLegacyProbe(d string) error {
	work := join(d, journalName)
	dir := work
	for depth := 0; depth < 4; depth++ {
		entries, err := os.ReadDir(dir)
		if err != nil || len(entries) != 1 {
			return fail("发现未知的安装恢复目录，请检查 %s", work)
		}
		item := entries[0]
		name := item.Name()
		if (depth < 3) != item.IsDir() ||
			(depth == 0 && !probeName(name)) ||
			(depth == 1 && name != "Runtime") ||
			(depth == 2 && name != "Standard" && name != "Compatible") ||
			(depth == 3 && (name != appExe || !item.Type().IsRegular())) {
			return fail("发现未知的安装恢复目录，请检查 %s", work)
		}
		dir = join(dir, name)
	}
	dest := ".PureTune-probe-residue-" + transactionID()
	if err := os.Rename(work, join(d, dest)); err != nil {
		return fail("无法移开旧版安装器的临时自检目录，请稍后在原目录重试。已保留原文件。%w", err)
	}
	logLine(options{dir: d}, "已单独保留旧版安装器遗留的临时自检目录："+dest)
	return nil
}
