//go:build setupqa

package main

import (
	"encoding/json"
	"golang.org/x/sys/windows"
	"io"
	"os"
	"path/filepath"
	"strings"
)

// Only linked into the disposable test installer built by TestBundle.
// No Programs and Features entries, Windows Run entries or user shortcuts.
var qaRoot, qaName string

func init() {
	if !strings.HasPrefix(qaName, "PureTuneQA-") || filepath.Base(qaRoot) != qaName || !exists(join(qaRoot, "sandbox")) {
		os.Exit(1603)
	}
	arpBase = "Software\\" + qaName + "\\"
	arp = arpBase + product
	runKey = arpBase + "StartupTest"
	defaultKnown := known
	known = func(id *windows.KNOWNFOLDERID) string {
		if id == windows.FOLDERID_RoamingAppData || id == windows.FOLDERID_LocalAppData || id == windows.FOLDERID_ProgramData || id == windows.FOLDERID_Documents {
			return join(qaRoot, "Reserved")
		}
		if id == windows.FOLDERID_Desktop {
			return join(qaRoot, "desk")
		}
		if id == windows.FOLDERID_Programs {
			return join(qaRoot, "menu")
		}
		return defaultKnown(id)
	}
	// Test runners must specify a private target, never a real installation.
	if len(os.Args) < 2 {
		os.Exit(1603)
	}
	if os.Args[1] == "--remove" && len(os.Args) > 2 && child(qaRoot, os.Args[2]) {
		return
	}
	if os.Args[1] == "--install" || os.Args[1] == wizardWorker {
		o, e := parse(os.Args[2:])
		if e == nil && o.noLaunch && child(qaRoot, o.dir) && child(qaRoot, o.actualData()) {
			if !o.silent {
				if os.Args[1] != "--install" || os.Getenv("PURETUNE_TEST_WIZARD") != "1" {
					os.Exit(1603)
				}
				appTitle = qaName
			}
			// Test build only. Consume a one-shot flag in our random sandbox
			// and report the exact last stage seen before a worker interruption.
			if os.Args[1] == wizardWorker && os.Getenv("PURETUNE_TEST_WIZARD") == "1" &&
				os.Remove(join(qaRoot, "interrupt-once")) == nil {
				var b [len("20060102-150405.000")]byte
				if _, err := io.ReadFull(os.Stdin, b[:]); err != nil {
					os.Exit(1603)
				}
				if err := json.NewEncoder(os.Stdout).Encode(installEvent{Step: 2, Text: "正在核对已有恢复点"}); err != nil {
					os.Exit(1603)
				}
				os.Exit(0xc0000005)
			}
			return
		}
	}
	os.Exit(1603)
}
