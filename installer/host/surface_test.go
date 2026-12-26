package main

import (
	"fmt"
	"github.com/lxn/win"
	"image"
	"image/png"
	"os"
	"runtime"
	"testing"
	"unsafe"
)

func TestInPlaceUpdateHint(t *testing.T) {
	prev := install{Version: "1.2.60", Data: "D:\\音乐\\Data"}
	if updateHint(options{}, prev) == "" || updateHint(options{data: prev.Data}, prev) == "" {
		t.Fatal("missing hint for a normal update")
	}
	for _, o := range []options{{clean: true}, {clean: true, keep: true}, {data: "E:\\迁移"}} {
		if updateHint(o, prev) != "" {
			t.Fatal("unexpected in-place hint for a reinstall or data migration")
		}
	}
	if updateHint(options{}, install{}) != "" {
		t.Fatal("unexpected in-place hint on first install")
	}
}

// Exercise the actual paint path at physical client sizes without changing
// Windows display settings, the user's install, or global font smoothing.
func TestSetupSurface(t *testing.T) {
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	shutdown, e := openSurface()
	if e != nil {
		t.Fatal(e)
	}
	defer shutdown()
	prevPage, prevDpi, prevVer, prevTitle, prevEdition, prevOpt, prevInst := page, dpi, version, appTitle, edition, opt, previous
	oldAccept, oldHits := accept, hits
	oldSummary, oldSpace, oldAccess, oldPlaying := checkSummary, space, access, playing
	defer func() {
		page, dpi, version, appTitle, edition, opt, previous = prevPage, prevDpi, prevVer, prevTitle, prevEdition, prevOpt, prevInst
		accept, hits = oldAccept, oldHits
		checkSummary, space, access, playing = oldSummary, oldSpace, oldAccess, oldPlaying
	}()
	version, appTitle, edition = "1.2.61", "PureTune Ultra", "ultra"
	opt = options{dir: "D:\\音乐\\PureTune", desktop: true, menu: true}
	previous = install{Version: "1.2.60", Data: join(opt.dir, "Data")}
	checkSummary, space, access, playing = "已安装 1.2.60   →   1.2.61", "剩余 128040 MB    程序需要至少 116 MB", "可写", "未运行"
	progress.percent, progress.text = 64, "正在复制播放器"
	accept = true
	out := os.Getenv("PURETUNE_PREVIEWS")
	for _, d := range []int32{96, 120, 144, 168, 192} {
		dpi = d
		width, height := px(ww), px(hh)
		dc := win.CreateCompatibleDC(0)
		info := win.BITMAPINFOHEADER{BiWidth: width, BiHeight: -height, BiPlanes: 1, BiBitCount: 32}
		info.BiSize = uint32(unsafe.Sizeof(info))
		var ptr unsafe.Pointer
		bmp := win.CreateDIBSection(dc, &info, 0, &ptr, 0, 0)
		if bmp == 0 || ptr == nil {
			t.Fatal("no bitmap")
		}
		previousBmp := win.SelectObject(dc, win.HGDIOBJ(bmp))
		for page = 0; page < len(pages); page++ {
			if !beginFrame(dc) {
				t.Fatal("no graphics")
			}
			drawPage()
			endFrame()
			bits := unsafe.Slice((*uint32)(ptr), int(width*height))
			for _, h := range hits {
				if h.l < 0 || h.t < 0 || h.l+h.w > ww || h.t+h.h > hh {
					t.Fatal("clipped", page, h.id)
				}
				center := uintptr(px(h.l+h.w/2)) | uintptr(px(h.t+h.h/2))<<16
				if hit(center) != h.id {
					t.Fatal("DPI hit", d, page, h.id)
				}
			}
			if page == 0 {
				// Anti-aliasing creates graded coverage across the top-left corner of the action button.
				shades := map[uint32]bool{}
				for y := px(hh - 97); y < px(hh-79); y++ {
					for x := px(404); x < px(422); x++ {
						pixel := bits[y*width+x]
						if (pixel>>8)&255 >= 56 && (pixel>>8)&255 < 200 {
							shades[pixel&0xffffff] = true
						}
					}
				}
				if len(shades) < 5 {
					t.Fatal("binary corner", dpi, len(shades))
				}
				t.Logf("%d DPI, %d edge colours", d, len(shades))
			}
			if out != "" {
				img := image.NewNRGBA(image.Rect(0, 0, int(width), int(height)))
				for i, b := range bits {
					img.Pix[4*i], img.Pix[4*i+1], img.Pix[4*i+2], img.Pix[4*i+3] = byte(b>>16), byte(b>>8), byte(b), 255
				}
				f, err := os.Create(join(out, fmt.Sprintf("setup-%d-%d.png", d, page)))
				if err != nil {
					t.Fatal(err)
				}
				err = png.Encode(f, img)
				f.Close()
				if err != nil {
					t.Fatal(err)
				}
			}
		}
		win.SelectObject(dc, previousBmp)
		win.DeleteObject(win.HGDIOBJ(bmp))
		win.DeleteDC(dc)
	}
}
