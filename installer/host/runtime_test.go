//go:build windows

package main

import (
	"debug/pe"
	"golang.org/x/sys/windows"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

// The background entry point exits early when the player mutex exists.
// Holding our own handle avoids toggling the user's session or playing audio.
func TestRuntime(t *testing.T) {
	if os.Getenv("PURETUNE_TEST_BUNDLE") != "1" {
		t.Skip("enable packaged runtime tests")
	}
	mutex, err := windows.CreateMutex(nil, false, ptr("Local\\PureTune_SingleInstance_Mutex_v1"))
	if mutex == 0 {
		t.Fatal(err)
	}
	defer windows.CloseHandle(mutex)
	dir, _ := os.Getwd()
	native, _ := filepath.Glob(join(dir, "..", "..", "CloudLitePlayer", "Native", "*.dll"))
	files := append(native, join(dir, "..", "build", appExe), join(dir, "..", "build", "SetupHost.exe"))
	for _, file := range files {
		f, e := pe.Open(file)
		if e != nil {
			t.Fatal(e)
		}
		if f.Machine != pe.IMAGE_FILE_MACHINE_AMD64 {
			t.Fatal(file)
		}
		imports, e := f.ImportedSymbols()
		f.Close()
		if e != nil {
			t.Fatal(e)
		}
		for _, s := range imports {
			if file == join(dir, "..", "build", appExe) && strings.HasSuffix(strings.ToLower(s), ":bcrypt.dll") {
				t.Fatal("static bcrypt import")
			}
			if strings.Contains(strings.ToLower(s), "vcruntime") || strings.Contains(strings.ToLower(s), "msvcp1") {
				t.Fatal(s)
			}
		}
	}
	root := join(t.TempDir(), "用户 甲", "播放器")
	player := join(root, appExe)
	if e := copyFile(join(dir, "..", "build", appExe), player, nil); e != nil {
		t.Fatal(e)
	}
	put(t, join(root, "data.path"), "\xef\xbb\xbf  "+join(root, "Data")+" \r\n")
	for _, compat := range []bool{false, true} {
		data := join(root, "Data")
		mode := "Standard"
		args := []string{"--background"}
		if compat {
			mode = "Compatible"
			data = join(filepath.Dir(root), "独立 资料")
			args = append(args, "--compat", "--data-dir", data)
		}
		cmd := exec.Command(player, args...)
		cmd.Dir = filepath.Dir(root)
		if e := cmd.Run(); e != nil {
			t.Fatal(e)
		}
		host := join(data, "Runtime", mode, appExe)
		if !exists(host) {
			t.Fatal("missing extracted host", mode)
		}
		t.Log(mode, checksum(host))
		deadline := time.Now().Add(10 * time.Second)
		for len(running(options{dir: root, data: data})) != 0 && time.Now().Before(deadline) {
			time.Sleep(80 * time.Millisecond)
		}
		if len(running(options{dir: root, data: data})) != 0 {
			t.Fatal("second instance did not exit")
		}
		if exists(join(data, "settings.json")) {
			t.Fatal("existing player state changed")
		}
	}
}
