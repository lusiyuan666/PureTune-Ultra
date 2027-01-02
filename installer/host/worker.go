//go:build windows && !provision

package main

import (
	"encoding/json"
	"errors"
	"golang.org/x/sys/windows"
	"io"
	"os"
	"path/filepath"
	"time"
)

// Keep rendering and the install transaction in separate processes. The child
// owns the instance lock, journal and all writes. It never prompts or launches
// the player. The parent owns the dialog and remains responsive to cancellation.
const wizardWorker = "--wizard-worker"

type installEvent struct {
	Step     int
	Text     string
	End      bool
	Canceled bool
}

type reportStep func(int, string)

func workerArgs(o options) []string {
	args := []string{wizardWorker, "/S", "/NOLAUNCH", "/DIR=" + o.dir}
	if o.data != "" {
		args = append(args, "/DATA="+o.data)
	}
	if o.log != "" {
		args = append(args, "/LOG="+o.log)
	}
	for _, f := range []struct {
		on  bool
		arg string
	}{
		{o.clean, "/CLEAN"}, {o.keep, "/KEEPDATA"}, {o.upgrade, "/UPGRADE"},
		{o.allow, "/ALLOW-DOWNGRADE"}, {!o.desktop, "/NODESKTOP"},
		{!o.menu, "/NOMENU"}, {o.auto, "/AUTOSTART"},
	} {
		if f.on {
			args = append(args, f.arg)
		}
	}
	return args
}

func serveWorker(o options) int {
	if !o.silent || !o.noLaunch || o.dir == "" || o.rollback != "" || o.inApp != "" || o.uninstall {
		return 1603
	}
	for _, f := range []*os.File{os.Stdin, os.Stdout} {
		kind, e := windows.GetFileType(windows.Handle(f.Fd()))
		if e != nil || kind != windows.FILE_TYPE_PIPE {
			return 1603
		}
	}
	var ready [len("20060102-150405.000")]byte
	if _, e := io.ReadFull(os.Stdin, ready[:]); e != nil {
		return 1603
	}
	if _, e := time.Parse("20060102-150405.000", string(ready[:])); e != nil {
		return 1603
	}
	stamp = string(ready[:])
	// EOF also covers a wizard terminated while verification is in progress.
	go func() { _, _ = os.Stdin.Read(ready[:]); stopping.Store(true) }()
	enc := json.NewEncoder(os.Stdout)
	err := doInstall(o, func(n int, s string) {
		if enc.Encode(installEvent{Step: n, Text: s}) != nil {
			stopping.Store(true)
		}
	})
	end := installEvent{End: true, Canceled: errors.Is(err, cancel)}
	if err != nil {
		end.Text = err.Error()
	}
	_ = enc.Encode(end)
	return code(o, err)
}

type workerExit struct {
	status uint32
	stage  int
	label  string
}

func (e *workerExit) Error() string {
	return fail("安装进程在“%s”时中断（0x%08X）。请保留原目录和恢复点，查看安装日志。", e.label, e.status).Error()
}

// Use only the current packaged executable and anonymous pipes. Do not parse
// unbounded stderr or copy runtime memory, paths or credentials into the log.
func runWorker(o options, report reportStep) error {
	exe, err := os.Executable()
	if err != nil {
		return err
	}
	cmd := hidden(exe, workerArgs(o)...)
	cmd.Dir, _ = windows.GetSystemDirectory()
	events, err := cmd.StdoutPipe()
	if err != nil {
		return err
	}
	defer events.Close()
	signal, err := cmd.StdinPipe()
	if err != nil {
		return err
	}
	defer signal.Close()
	if err = cmd.Start(); err != nil {
		return err
	}
	if _, err = io.WriteString(signal, stamp); err != nil {
		signal.Close()
		_ = cmd.Wait()
		return err
	}
	stop := make(chan struct{})
	defer close(stop)
	go func() {
		timer := time.NewTicker(75 * time.Millisecond)
		defer timer.Stop()
		for {
			select {
			case <-stop:
				return
			case <-timer.C:
				if stopping.Load() {
					signal.Close()
					return
				}
			}
		}
	}()
	last := installEvent{Step: -1, Text: "准备安装"}
	var end installEvent
	dec := json.NewDecoder(events)
	for {
		var ev installEvent
		if err = dec.Decode(&ev); err != nil {
			break
		}
		if ev.End {
			end = ev
			break
		}
		last = ev
		report(ev.Step, ev.Text)
	}
	if !end.End {
		signal.Close()
		events.Close()
	}
	waitErr := cmd.Wait()
	if end.End && end.Canceled {
		return cancel
	}
	if end.End && end.Text != "" {
		return errors.New(end.Text)
	}
	if waitErr != nil || !end.End {
		if cmd.ProcessState == nil {
			return fail("安装进程未能返回结果：%v", waitErr)
		}
		return &workerExit{uint32(cmd.ProcessState.ExitCode()), last.Step, last.Text}
	}
	return nil
}

func installFromWizard(o options, report reportStep, run func(options, reportStep) error) error {
	err := run(o, report)
	var exit *workerExit
	// Retry exactly once, only while enumerating old, independent references.
	// Never retry on cancellation, a normal validation error or a committed install.
	if errors.As(err, &exit) && exit.status == 0xc0000005 && exit.stage == 2 &&
		!stopping.Load() && !o.clean && missing(filepath.Join(o.dir, journalName)) {
		c, e := loadCatalog(o.dir)
		if e == nil && c.Importing {
			logLine(o, "核验历史恢复点时进程中断（0xC0000005），尚未替换程序，按索引重试一次")
			report(2, "正在从上次核验的位置继续")
			if stopping.Load() {
				return cancel
			}
			return run(o, report)
		}
	}
	return err
}
