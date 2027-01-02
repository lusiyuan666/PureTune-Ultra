//go:build windows && provision

package main

import (
	"os"
	"path/filepath"
	"strings"

	"golang.org/x/sys/windows"
)

func main() {
	if len(os.Args) != 4 || os.Args[1] != "--prepare" || !windows.GetCurrentProcessToken().IsElevated() {
		os.Exit(1603)
	}
	root, err := windows.KnownFolderPath(windows.FOLDERID_ProgramFiles, 0)
	target := filepath.Join(root, "PureTune")
	if err != nil || root == "" || !strings.EqualFold(os.Args[2], target) {
		os.Exit(1603)
	}
	parent, err := windows.UTF16PtrFromString(root)
	if err != nil {
		os.Exit(1603)
	}
	attr, err := windows.GetFileAttributes(parent)
	if err != nil || attr&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0 {
		os.Exit(1603)
	}
	sid, err := windows.StringToSid(os.Args[3])
	if err != nil || !strings.HasPrefix(sid.String(), "S-1-5-21-") {
		os.Exit(1603)
	}
	if privateDirectory(target, sid.String(), "0x1301bf") != nil {
		os.Exit(1603)
	}
}
