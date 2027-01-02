//go:build !provision

package main

import (
	"github.com/lxn/win"
	"golang.org/x/sys/windows"
	"math"
	"unsafe"
)

// One antialiased surface per paint. Keep controls in DIPs and rasterize paths
// directly at the target monitor's scale, including intermediate DPI values.
var (
	plus            = windows.NewLazySystemDLL("gdiplus.dll")
	startPlus       = plus.NewProc("GdiplusStartup")
	stopPlus        = plus.NewProc("GdiplusShutdown")
	newGraphics     = plus.NewProc("GdipCreateFromHDC")
	dropGraphics    = plus.NewProc("GdipDeleteGraphics")
	smoothing       = plus.NewProc("GdipSetSmoothingMode")
	textHint        = plus.NewProc("GdipSetTextRenderingHint")
	clearCanvas     = plus.NewProc("GdipGraphicsClear")
	newBrush        = plus.NewProc("GdipCreateSolidFill")
	newGradient     = plus.NewProc("GdipCreateLineBrushFromRect")
	dropBrush       = plus.NewProc("GdipDeleteBrush")
	newPath         = plus.NewProc("GdipCreatePath")
	addArc          = plus.NewProc("GdipAddPathArc")
	closePath       = plus.NewProc("GdipClosePathFigure")
	paintPath       = plus.NewProc("GdipFillPath")
	dropPath        = plus.NewProc("GdipDeletePath")
	newPen          = plus.NewProc("GdipCreatePen1")
	penCaps         = plus.NewProc("GdipSetPenLineCap197819")
	paintLine       = plus.NewProc("GdipDrawLine")
	dropPen         = plus.NewProc("GdipDeletePen")
	newFamily       = plus.NewProc("GdipCreateFontFamilyFromName")
	dropFamily      = plus.NewProc("GdipDeleteFontFamily")
	newFont         = plus.NewProc("GdipCreateFont")
	dropFont        = plus.NewProc("GdipDeleteFont")
	newFormat       = plus.NewProc("GdipCreateStringFormat")
	dropFormat      = plus.NewProc("GdipDeleteStringFormat")
	hAlign          = plus.NewProc("GdipSetStringFormatAlign")
	vAlign          = plus.NewProc("GdipSetStringFormatLineAlign")
	trimming        = plus.NewProc("GdipSetStringFormatTrimming")
	outlineText     = plus.NewProc("GdipAddPathString")
	paintString     = plus.NewProc("GdipDrawString")
	surface, family uintptr
)

type frameRect struct{ X, Y, W, H float32 }

func real(n float64) uintptr  { return uintptr(math.Float32bits(float32(n))) }
func scale(n float64) float64 { return n * float64(dpi) / 96 }
func argb(c int) uintptr      { return uintptr(uint32(c) | 0xff000000) }
func openSurface() (func(), error) {
	var token uintptr
	inputs := struct {
		Version            uint32
		Callback           uintptr
		Background, Codecs int32
	}{Version: 1, Codecs: 1}
	if r, _, _ := startPlus.Call(uintptr(unsafe.Pointer(&token)), uintptr(unsafe.Pointer(&inputs)), 0); r != 0 {
		return nil, fail("Windows 图形组件初始化失败")
	}
	for _, name := range []string{"Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI"} {
		if r, _, _ := newFamily.Call(uintptr(unsafe.Pointer(ptr(name))), 0, uintptr(unsafe.Pointer(&family))); r == 0 {
			break
		}
	}
	if family == 0 {
		stopPlus.Call(token)
		return nil, fail("无法加载 Windows 界面字体")
	}
	return func() { dropFamily.Call(family); family = 0; stopPlus.Call(token) }, nil
}
func beginFrame(dc win.HDC) bool {
	if r, _, _ := newGraphics.Call(uintptr(dc), uintptr(unsafe.Pointer(&surface))); r != 0 {
		return false
	}
	smoothing.Call(surface, 4)
	textHint.Call(surface, 3) // AntiAliasGridFit; the underlying glass is already composited.
	clearCanvas.Call(surface, argb(0xF6E8EA))
	return true
}
func endFrame() { dropGraphics.Call(surface); surface = 0 }
func label(x, y, w, h, size, weight int32, c int, s string, align uint32) {
	if s == "" || w < 1 || h < 1 {
		return
	}
	var f, b, fmt uintptr
	style := uintptr(0)
	if weight >= 600 {
		style = 1
	}
	if r, _, _ := newFont.Call(family, real(scale(float64(size))), style, 2, uintptr(unsafe.Pointer(&f))); r != 0 {
		return
	}
	defer dropFont.Call(f)
	newBrush.Call(argb(c), uintptr(unsafe.Pointer(&b)))
	defer dropBrush.Call(b)
	newFormat.Call(0x1000, 0, uintptr(unsafe.Pointer(&fmt)))
	defer dropFormat.Call(fmt)
	vAlign.Call(fmt, 1)
	if align&win.DT_CENTER != 0 {
		hAlign.Call(fmt, 1)
	}
	if align&win.DT_PATH_ELLIPSIS != 0 {
		trimming.Call(fmt, 5)
	} else {
		trimming.Call(fmt, 3)
	}
	r := frameRect{float32(px(x)), float32(px(y)), float32(px(x+w) - px(x)), float32(px(y+h) - px(y))}
	// Use outlines for small bold glyphs: embedded CJK bitmap strikes
	// can otherwise override the text rendering hint at 96 DPI.
	if weight >= 600 && size <= 16 {
		var path uintptr
		newPath.Call(0, uintptr(unsafe.Pointer(&path)))
		defer dropPath.Call(path)
		if status, _, _ := outlineText.Call(path, uintptr(unsafe.Pointer(ptr(s))), ^uintptr(0), family, style, real(scale(float64(size))), uintptr(unsafe.Pointer(&r)), fmt); status == 0 {
			paintPath.Call(surface, b, path)
			return
		}
	}
	paintString.Call(surface, uintptr(unsafe.Pointer(ptr(s))), ^uintptr(0), f, uintptr(unsafe.Pointer(&r)), fmt, b)
}
func shape(x, y, w, h, r float64, a, b uintptr) {
	if w <= 0 || h <= 0 {
		return
	}
	x, y, w, h = scale(x), scale(y), scale(w), scale(h)
	diam := min(scale(2*r), w, h)
	var path, fill uintptr
	newPath.Call(0, uintptr(unsafe.Pointer(&path)))
	defer dropPath.Call(path)
	if diam < 1 {
		plus.NewProc("GdipAddPathRectangle").Call(path, real(x), real(y), real(w), real(h))
	} else {
		for i, pos := range [][2]float64{{x, y}, {x + w - diam, y}, {x + w - diam, y + h - diam}, {x, y + h - diam}} {
			addArc.Call(path, real(pos[0]), real(pos[1]), real(diam), real(diam), real(float64(180+i*90)), real(90))
		}
		closePath.Call(path)
	}
	if a == b {
		newBrush.Call(a, uintptr(unsafe.Pointer(&fill)))
	} else {
		rect := frameRect{float32(x), float32(y), float32(w), float32(h)}
		newGradient.Call(uintptr(unsafe.Pointer(&rect)), a, b, 2, 3, uintptr(unsafe.Pointer(&fill)))
	}
	paintPath.Call(surface, fill, path)
	dropBrush.Call(fill)
}
func box(x, y, w, h, r int32, fill, line int) {
	if w <= 0 || h <= 0 {
		return
	}
	a, b, c, d, e := float64(x), float64(y), float64(w), float64(h), float64(r)
	if line != fill {
		shape(a, b, c, d, e, argb(line), argb(line))
		a, b, c, d, e = a+1, b+1, c-2, d-2, e-1
	}
	shape(a, b, c, d, e, argb(fill), argb(fill))
}
func stroke(x1, y1, x2, y2, thickness float64, c int) {
	var p uintptr
	newPen.Call(argb(c), real(scale(thickness)), 2, uintptr(unsafe.Pointer(&p)))
	penCaps.Call(p, 2, 2, 0)
	paintLine.Call(surface, p, real(scale(x1)), real(scale(y1)), real(scale(x2)), real(scale(y2)))
	dropPen.Call(p)
}
func checkmark(x, y float64, c int) {
	stroke(x-4.2, y, x-1.2, y+3, 1.8, c)
	stroke(x-1.2, y+3, x+4.6, y-3.4, 1.8, c)
}
func appMark(cx, cy, size float64) {
	shape(cx-size/2, cy-size/2, size, size, size*.29, argb(0xFF4660), argb(0xF52045))
	for i, v := range []float64{.19, .37, .56, .36, .19} {
		x := cx + float64(i-2)*size*.116
		shape(x-size*.036, cy-size*v/2, size*.072, size*v, size*.036, argb(white), argb(white))
	}
}
func glass(x, y, w, h, r int32, top, bottom uintptr) {
	a, b, c, d, e := float64(x), float64(y), float64(w), float64(h), float64(r)
	shape(a, b, c, d, e, 0xDFFFFFFF, 0x70FFFFFF)
	shape(a+1, b+1, c-2, d-2, e-1, top, bottom)
}
