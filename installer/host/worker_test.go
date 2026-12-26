package main

import (
	"os"
	"testing"
)

func TestWizardArguments(t *testing.T) {
	o := options{dir: join(t.TempDir(), "中文 空格", "播放器"), data: join(t.TempDir(), "资料"), log: join(t.TempDir(), "安装.log"), menu: true, desktop: false, auto: true, keep: true, upgrade: true, allow: true}
	for _, fresh := range []bool{false, true} {
		o.clean, o.upgrade = fresh, !fresh
		args := workerArgs(o)
		got, e := parse(args[1:])
		expected := o
		expected.noLaunch, expected.silent = true, true
		if e != nil || got != expected || args[0] != wizardWorker {
			t.Fatal(e, got, expected)
		}
	}
}

func TestWizardRetryBoundaries(t *testing.T) {
	for _, tc := range []struct {
		kind string
		runs int
	}{
		{"recoverable", 2}, {"persistent", 2}, {"canceled", 1}, {"stopping", 1},
		{"journal", 1}, {"newInstall", 1}, {"committed", 1}, {"write", 1},
		{"hash", 1}, {"otherExit", 1}, {"missingIndex", 1}, {"corruptIndex", 1},
	} {
		t.Run(tc.kind, func(t *testing.T) {
			o := fixture(t)
			if e := os.MkdirAll(o.dir, 0700); e != nil {
				t.Fatal(e)
			}
			if tc.kind != "missingIndex" {
				c := catalog{Instance: instanceKey(o.dir), Importing: tc.kind != "committed"}
				if e := storeCatalog(o.dir, c); e != nil {
					t.Fatal(e)
				}
				if tc.kind == "corruptIndex" {
					put(t, join(recoveryRoot(o.dir), "index.json"), "{}")
				}
			}
			if tc.kind == "journal" {
				if e := os.Mkdir(join(o.dir, journalName), 0700); e != nil {
					t.Fatal(e)
				}
			}
			if tc.kind == "newInstall" {
				o.clean = true
			}
			n := 0
			e := installFromWizard(o, func(int, string) {}, func(options, reportStep) error {
				n++
				if n > 1 && tc.kind == "recoverable" {
					return nil
				}
				crash := &workerExit{status: 0xc0000005, stage: 2}
				switch tc.kind {
				case "canceled":
					return cancel
				case "stopping":
					stopping.Store(true)
				case "hash":
					return fail("checksum mismatch")
				case "write":
					crash.stage = 12
				case "otherExit":
					crash.status = 1603
				}
				return crash
			})
			if n != tc.runs || (e == nil) != (tc.kind == "recoverable") {
				t.Fatalf("runs=%d err=%v", n, e)
			}
		})
	}
}
