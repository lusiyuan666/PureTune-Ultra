//go:build !provision

package main

import (
	"crypto/sha256"
	"encoding/hex"
	"io"
	"os"

	"golang.org/x/sys/windows"
)

var provisionDigest, uninstallDigest string

func ownerSID() (string, error) {
	user, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		return "", err
	}
	return user.User.Sid.String(), nil
}

func lockPayload(path, expected string) (*os.File, error) {
	if err := regularPath(path); err != nil {
		return nil, err
	}
	h, err := windows.CreateFile(ptr(long(path)), windows.GENERIC_READ, windows.FILE_SHARE_READ, nil, windows.OPEN_EXISTING, windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return nil, err
	}
	file := os.NewFile(uintptr(h), path)
	final := make([]uint16, 32768)
	n, err := windows.GetFinalPathNameByHandle(h, &final[0], uint32(len(final)), 0)
	if err != nil || n == 0 || n >= uint32(len(final)) || !equal(clean(stringOf(final)), clean(path)) {
		file.Close()
		return nil, fail("安装组件的实际路径不符")
	}
	hash := sha256.New()
	if _, err = io.Copy(hash, file); err != nil || !equal(hex.EncodeToString(hash.Sum(nil)), expected) {
		file.Close()
		return nil, fail("安装组件 SHA-256 校验失败")
	}
	return file, nil
}
