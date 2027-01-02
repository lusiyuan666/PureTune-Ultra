//go:build setupqa && !provision

package main

import (
	"golang.org/x/sys/windows"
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
			return
		}
	}
	os.Exit(1603)
}
