package main

import (
	"context"
	"fmt"
	"github.com/lxn/win"
	"golang.org/x/sys/windows/registry"
	"os"
	"os/exec"
	"strings"
	"testing"
	"time"
)

func TestWizardUpgrade(t *testing.T) {
	if os.Getenv("PURETUNE_QA_LAUNCHERS") == "" || os.Getenv("PURETUNE_TEST_WIZARD") != "1" {
		t.Skip("opt-in windowed upgrade test")
	}
	testBundle(t, true)
}

// Boot a real NSIS package on a throwaway installation with QA-only registry,
// menu and desktop locations. The packaged host receives no silent switch.
func checkWindowedUpgrade(t *testing.T, setup, target, log, name, key, cfg string) {
	dir := os.Getenv("PURETUNE_QA_LAUNCHERS")
	var m metadata
	if err := readMeta(target, &m); err != nil {
		t.Fatal(err)
	}
	old := join(dir, "1.2.60.exe")
	stageLegacyLauncher(t, old, target)
	m.Version, m.SHA256 = "1.2.60", checksum(old)
	if err := writeJSON(join(target, "version.json"), m); err != nil {
		t.Fatal(err)
	}
	k, err := registry.OpenKey(registry.CURRENT_USER, key+"\\"+product, registry.SET_VALUE)
	if err != nil {
		t.Fatal(err)
	}
	err = k.SetStringValue("DisplayVersion", m.Version)
	k.Close()
	if err != nil {
		t.Fatal(err)
	}
	paths := []string{}
	for i, v := range []string{"1.2.55", "1.2.56"} {
		p := join(legacyDirs(target)[i], "PureTune-"+v+"-backup")
		paths = append(paths, p)
		if e := os.MkdirAll(join(p, "Data"), 0700); e != nil {
			t.Fatal(e)
		}
		if e := copyFile(join(dir, v+".exe"), join(p, appExe), nil); e != nil {
			t.Fatal(e)
		}
		put(t, join(p, uninstallExe), "test-only")
		put(t, join(p, "Data", "settings.json"), v)
		meta := m
		meta.Version, meta.SHA256 = v, checksum(join(p, appExe))
		if e := writeJSON(join(p, "version.json"), meta); e != nil {
			t.Fatal(e)
		}
		count, size := 36, int64(256*1024)
		if os.Getenv("PURETUNE_QA_LARGE") == "1" {
			count = []int{2892, 3397}[i]
			size = ([]int64{6398986536, 7987307680}[i] - 185359872) / int64(count)
		}
		for j := 0; j < count; j++ {
			fp := join(p, "Data", fmt.Sprintf("校验样本-%04d.bin", j))
			put(t, fp, "qa")
			if e := os.Truncate(fp, size); e != nil {
				t.Fatal(e)
			}
		}
	}
	if os.Getenv("PURETUNE_QA_RESUME") == "1" {
		p := paths[0]
		c := catalog{Instance: instanceKey(target), Last: 1, Importing: true}
		if err := storeCatalog(target, c); err != nil {
			t.Fatal(err)
		}
		id := transactionID()
		plan, err := planBackup(target, p, join(target, "Data"), "1.2.55", m.Version, id, 1)
		if err != nil {
			t.Fatal(err)
		}
		if err = plan.materialize("", nil); err != nil {
			t.Fatal(err)
		}
		path := join(recoveryRoot(target), "legacy-"+id+".json")
		if err = writeJSON(path, plan.recoveryManifest); err != nil {
			t.Fatal(err)
		}
		c.Points = []receipt{{id, checksum(path), plan.From, p, 1}}
		if err = storeCatalog(target, c); err != nil {
			t.Fatal(err)
		}
	}
	// Even a partially imported legacy catalog must not slow a normal update.
	before := logicalSize(t, recoveryRoot(target))
	put(t, log, "")
	ctx, cancel := context.WithTimeout(context.Background(), 150*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, setup, "/DIR="+target, "/LOG="+log, "/NOLAUNCH")
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	done := make(chan error, 1)
	go func() { done <- cmd.Wait() }()
	t.Log("interactive QA package started")
	var h win.HWND
	var pid uint32
	last := ""
	clicks := 0
	tick := time.NewTicker(180 * time.Millisecond)
	defer tick.Stop()
	for {
		select {
		case err := <-done:
			if err != nil || clicks == 0 {
				t.Fatal("windowed installation", err, read(t, log))
			}
			if read(t, cfg) != "test" || !strings.Contains(read(t, log), "安装完成") {
				t.Fatal("live data or commit missing")
			}
			if logicalSize(t, recoveryRoot(target)) != before || exists(join(target, journalName)) {
				t.Fatal("direct upgrade changed catalog or left a journal")
			}
			for _, p := range paths {
				if !exists(join(p, appExe)) {
					t.Fatal("legacy source changed")
				}
			}
			logs := read(t, log)
			if strings.Count(logs, "正在安装播放器") != 1 || strings.Contains(logs, "恢复点") || strings.Contains(logs, "备份用户数据") ||
				!strings.Contains(logs, "正在原位更新") {
				t.Fatal("upgrade touched the library", logs)
			}
			if os.Getenv("PURETUNE_QA_RESUME") == "1" {
				c, e := loadCatalog(target)
				if e != nil || !c.Importing || c.Last != 1 || len(c.Points) != 1 {
					t.Fatal("incomplete import changed", e)
				}
			}
			t.Log("successful upgrade without data copies or legacy import")
			return
		case <-tick.C:
			if h == 0 {
				h = win.FindWindow(ptr("PureTune.Installer"), ptr(name+" 安装程序"))
				if h == 0 || !win.IsWindowVisible(h) || win.GetWindowThreadProcessId(h, &pid) == 0 {
					h = 0
					continue
				}
				win.SetWindowPos(h, 0, -12000, -12000, 0, 0, win.SWP_NOSIZE|win.SWP_NOZORDER|win.SWP_NOACTIVATE)
				for _, k := range []uintptr{13, 32, 13, 13, 13} {
					time.Sleep(170 * time.Millisecond)
					win.PostMessage(h, win.WM_KEYDOWN, k, 0)
				}
			}
			var current uint32
			if win.GetWindowThreadProcessId(h, &current) == 0 || current != pid {
				continue
			}
			b, _ := os.ReadFile(log)
			s := strings.TrimSpace(string(b))
			if s != last {
				last = s
				t.Log(s[strings.LastIndex(s, "\n")+1:])
			}
			if strings.Contains(s, "安装完成") && clicks < 10 {
				clicks++
				win.PostMessage(h, win.WM_KEYDOWN, 13, 0)
			}
			win.InvalidateRect(h, nil, false)
		}
	}
}
