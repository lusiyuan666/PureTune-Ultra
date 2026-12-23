package main

import (
	"fmt"
	"github.com/lxn/win"
	"golang.org/x/sys/windows"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"syscall"
	"unsafe"
)

// Coordinates are 96-DPI logical pixels. Standard edit controls supply IME,
// text selection and keyboard scrolling. All other surfaces are custom drawn.
var (
	window, edit, lic                            win.HWND
	icon                                         win.HICON
	instance                                     win.HINSTANCE
	gdi                                                = windows.NewLazySystemDLL("gdi32.dll")
	user                                               = windows.NewLazySystemDLL("user32.dll")
	brush                                              = gdi.NewProc("CreateSolidBrush")
	pen                                                = gdi.NewProc("CreatePen")
	dpi                                          int32 = 96
	ww, hh                                       int32 = 760, 480
	fonts                                              = map[[2]int32]win.HFONT{}
	opt                                          options
	previous                                     install
	page                                         int
	accept, doneOpen, doneData                   bool
	result                                       = 2
	hover, down                                  string
	hits                                         []button
	canvas                                       win.HDC
	checkSummary, space, access, playing, notice string
	progress                                     struct {
		sync.Mutex
		percent  int
		text     string
		err      error
		finished bool
	}
)

type button struct {
	l, t, w, h int32
	id         string
}

const (
	ink         = 0x231F29
	secondary   = 0x655F6B
	accent      = 0xEC294A
	light       = 0xFFFAFB
	gray        = 0xEFEAED
	white       = 0xFFFFFF
	msgProgress = win.WM_APP + 1
	msgDone     = win.WM_APP + 2
)

// Present a short, readable translation first. Keep every upstream notice
// accessible on this page, with no modifications apart from Win32 newlines.
const licenseChinese = `PureTune 软件许可说明

个人听歌
你可以免费安装和使用播放器。歌曲的播放、下载和会员权益由各音乐平台提供，安装播放器不会额外获得这些权益。

修改和分享代码
原作者 i-han9 的代码采用 MIT 许可证。你可以使用、复制、修改、合并、发布、分发、再许可或出售这部分代码。分享副本或其中的重要部分时，请保留原版权声明和许可文本。

第三方组件
BASS 系列音频库仅限非商业用途免费使用。用于商业项目时，需要另向 Un4seen 取得许可。字体、QRC 和其他组件各自适用原有许可。

使用前请了解
软件按现状提供，作者和版权人不承诺它适合所有用途，也不保证没有故障。责任限制以许可原文为准。升级前建议备份重要的本地歌单和设置。

点击右上方的“查看原文”，可阅读完整的许可条款和第三方声明。`

var licenseOriginal string
var showingOriginal bool

func licenseText(original bool) string {
	s := licenseChinese
	if original {
		s = licenseOriginal
	}
	return strings.ReplaceAll(strings.ReplaceAll(s, "\r\n", "\n"), "\n", "\r\n")
}

var pages = []string{"欢迎", "许可协议", "环境检测", "安装选项", "正在安装", "完成"}

func px(n int32) int32      { return (n*dpi + 48) / 96 }
func logical(n int32) int32 { return n * 96 / dpi }
func rgb(n int) uintptr     { return uintptr(((n & 255) << 16) | (n & 0xff00) | ((n >> 16) & 255)) }
func blend(a, b int, f float64) int {
	if f < 0 {
		f = 0
	}
	if f > 1 {
		f = 1
	}
	c := 0
	for k := 0; k < 24; k += 8 {
		c |= int(float64((a>>k)&255)*(1-f)+float64((b>>k)&255)*f) << k
	}
	return c
}
func font(size, weight int32) win.HFONT {
	key := [2]int32{size, weight}
	if fonts[key] != 0 {
		return fonts[key]
	}
	lf := win.LOGFONT{LfHeight: -px(size), LfWeight: weight, LfQuality: 5, LfCharSet: 1}
	copy(lf.LfFaceName[:], syscall.StringToUTF16("Microsoft YaHei UI"))
	fonts[key] = win.CreateFontIndirect(&lf)
	return fonts[key]
}
func label(x, y, w, h, size, weight int32, c int, s string, align uint32) {
	old := win.SelectObject(canvas, win.HGDIOBJ(font(size, weight)))
	win.SetTextColor(canvas, win.COLORREF(rgb(c)))
	win.SetBkMode(canvas, 1)
	r := win.RECT{Left: px(x), Top: px(y), Right: px(x + w), Bottom: px(y + h)}
	win.DrawTextEx(canvas, ptr(s), -1, &r, win.DT_SINGLELINE|win.DT_VCENTER|win.DT_NOPREFIX|win.DT_END_ELLIPSIS|align, nil)
	win.SelectObject(canvas, old)
}
func text(x, y, w, h, size int32, c int, s string) { label(x, y, w, h, size, 400, c, s, 0) }
func box(x, y, w, h, r int32, fill, line int) {
	if w <= 0 || h <= 0 {
		return
	}
	b, _, _ := brush.Call(rgb(fill))
	p, _, _ := pen.Call(0, 1, rgb(line))
	ob := win.SelectObject(canvas, win.HGDIOBJ(b))
	op := win.SelectObject(canvas, win.HGDIOBJ(p))
	win.RoundRect(canvas, px(x), px(y), px(x+w)+1, px(y+h)+1, px(2*r), px(2*r))
	win.SelectObject(canvas, ob)
	win.SelectObject(canvas, op)
	win.DeleteObject(win.HGDIOBJ(b))
	win.DeleteObject(win.HGDIOBJ(p))
}
func target(id string, x, y, w, h int32) { hits = append(hits, button{x, y, w, h, id}) }
func pill(id, s string, x, y, w int32, primary, enabled bool) {
	bg, fg := gray, ink
	if primary {
		bg = accent
		fg = white
	}
	if !enabled {
		bg = 0xF0EDF0
		fg = 0xA39BA4
	} else {
		target(id, x, y, w, 36)
		if hover == id {
			if primary {
				bg = 0xD9173B
			} else {
				bg = 0xE4DDE3
			}
		}
		if down == id {
			bg = blend(bg, ink, .10)
		}
	}
	box(x, y, w, 36, 18, bg, bg)
	label(x, y, w, 36, 14, 600, fg, s, win.DT_CENTER)
}
func tick(id, s string, x, y, w int32, checked bool) {
	target(id, x, y, w, 30)
	bg, edge := white, 0xC7BCC6
	if hover == id {
		edge = accent
	}
	if checked {
		bg = accent
		edge = accent
	}
	box(x, y+6, 18, 18, 5, bg, edge)
	if checked {
		label(x, y+4, 19, 21, 14, 700, white, "✓", win.DT_CENTER)
	}
	text(x+27, y, w-27, 30, 14, ink, s)
}
func radio(id, s string, x, y, w int32, active bool) {
	target(id, x, y, w, 36)
	bg, edge := white, 0xE7E1E6
	if active {
		bg = 0xFFF1F3
		edge = 0xF9A6B4
	}
	if hover == id {
		edge = accent
	}
	box(x, y, w, 36, 11, bg, edge)
	box(x+13, y+10, 16, 16, 8, white, edge)
	if active {
		box(x+17, y+14, 8, 8, 4, accent, accent)
	}
	text(x+39, y, w-49, 36, 13, ink, s)
}
func paint() {
	var ps win.PAINTSTRUCT
	dc := win.BeginPaint(window, &ps)
	defer win.EndPaint(window, &ps)
	var r win.RECT
	win.GetClientRect(window, &r)
	if r.Right == 0 || r.Bottom == 0 {
		return
	}
	canvas = win.CreateCompatibleDC(dc)
	bmp := win.CreateCompatibleBitmap(dc, r.Right, r.Bottom)
	old := win.SelectObject(canvas, win.HGDIOBJ(bmp))
	hits = hits[:0]
	// Soft album-inspired colour field and the white inset panel.
	for y := int32(0); y < hh+3; y += 3 {
		f := float64(y) / float64(hh)
		col := blend(0xFFE0E0, 0xFBECDA, 2*f)
		if f > .5 {
			col = blend(0xFBECDA, 0xDEDFFB, 2*f-1)
		}
		box(0, y, ww+2, 3, 0, col, col)
	}
	box(207, 9, ww-217, hh-18, 22, light, white)
	win.DrawIconEx(canvas, px(25), px(24), icon, px(32), px(32), 0, 0, win.DI_NORMAL)
	label(67, 19, 133, 40, 20, 700, ink, product, 0)
	for i, s := range pages {
		y := int32(93+i*48) + (hh-480)/3
		col, weight := secondary, int32(400)
		if i == page {
			box(15, y-5, 177, 42, 17, 0xFFF8F7, white)
			col = ink
			weight = 700
		}
		mark := fmt.Sprintf("%d", i+1)
		bg, fg := 0xFFFFFF, secondary
		if i <= page {
			bg = accent
			fg = white
		}
		if i < page {
			mark = "✓"
		}
		box(29, y+4, 23, 23, 12, bg, bg)
		label(29, y+3, 24, 25, 12, 600, fg, mark, win.DT_CENTER)
		label(64, y, 122, 32, 14, weight, col, s, 0)
	}
	text(29, hh-55, 160, 30, 12, secondary, "v"+version+"  ·  Windows x64")
	for i, s := range []string{"−", "×"} {
		x := ww - 91 + int32(i)*38
		id := "min"
		if i == 1 {
			id = "close"
		}
		target(id, x, 18, 32, 30)
		if hover == id {
			box(x, 18, 32, 30, 15, gray, gray)
		}
		label(x, 16, 32, 32, 20, 500, ink, s, win.DT_CENTER)
	}
	x, w, b := int32(241), ww-284, hh-73
	title := func(s string) { label(x, 49, w, 44, 25, 700, ink, s, 0) }
	switch page {
	case 0:
		cy := hh/2 - 46
		win.DrawIconEx(canvas, px(x+w/2-48), px(cy-85), icon, px(96), px(96), 0, 0, win.DI_NORMAL)
		label(x, cy+28, w, 55, 36, 700, ink, "PureTune", win.DT_CENTER)
		label(x, cy+87, w, 30, 16, 500, ink, "听音乐，跟着歌词走。", win.DT_CENTER)
		label(x, cy+126, w, 27, 13, 400, secondary, "QQ 音乐   ·   网易云音乐   ·   本地音乐", win.DT_CENTER)
		pill("next", "开始安装", ww-177, b, 134, true, true)
	case 1:
		title("软件许可协议")
		caption := "查看原文"
		if showingOriginal {
			caption = "中文说明"
		}
		pill("licenseText", caption, x+w-104, 53, 104, false, true)
		box(x-2, 104, w+4, b-160, 13, white, 0xEDE6E8)
		tick("accept", "我已阅读并接受许可协议", x, b-45, w, accept)
	case 2:
		title("环境检测")
		for i, s := range []string{checkSummary, space, access, playing} {
			y := int32(99 + i*31)
			text(x, y, 90, 27, 13, secondary, []string{"当前版本", "磁盘空间", "写入权限", "运行状态"}[i])
			text(x+91, y, w-91, 27, 13, ink, s)
		}
		if previous.Version != "" {
			cmp := compare(previous.Version, version)
			if cmp == 0 {
				radio("upgrade", "修复当前版本，保留数据与配置", x, 242, w, true)
			} else if cmp > 0 && !opt.allow {
				text(x, 240, w, 34, 14, accent, "已有更新版本。请退出或使用 /allow-downgrade。")
			} else {
				radio("upgrade", "覆盖安装，保留数据与配置（推荐）", x, 232, w, !opt.clean)
				radio("clean", "卸载旧版后全新安装", x, 275, w, opt.clean)
				if opt.clean {
					tick("keep", "保留数据和设置", x+11, 315, w-15, opt.keep)
				}
			}
		} else {
			text(x, 246, w, 28, 14, secondary, "将安装 PureTune "+version+"，可在下一步更改目录。")
		}
		pill("cancel", "取消", x, b, 72, false, true)
	case 3:
		title("安装选项")
		text(x, 97, w, 25, 13, secondary, "安装目录")
		box(x, 127, w-84, 36, 12, white, 0xDED6DB)
		pill("browse", "浏览", x+w-76, 127, 76, false, true)
		text(x, 175, w, 24, 13, secondary, "数据目录  ·  随安装位置更新")
		label(x, 201, w, 26, 13, 500, ink, opt.actualData(), win.DT_PATH_ELLIPSIS)
		if onC(opt.actualData()) {
			text(x, 230, w, 25, 12, 0xB55826, "数据将随安装目录放在 C 盘，建议换到其它分区")
		}
		tick("desktop", "创建桌面快捷方式", x, 263, w/2, opt.desktop)
		tick("menu", "添加到开始菜单", x+w/2, 263, w/2, opt.menu)
		tick("auto", "登录 Windows 后在后台自动启动", x, 301, w, opt.auto)
	case 4:
		title("正在安装 PureTune")
		progress.Lock()
		n, s := progress.percent, progress.text
		progress.Unlock()
		cy := hh/2 - 31
		label(x, cy-42, w, 65, 37, 700, ink, fmt.Sprintf("%d%%", n), 0)
		box(x, cy+42, w, 10, 5, gray, gray)
		v := w * int32(n) / 100
		if v > 0 {
			box(x, cy+42, v, 10, 5, accent, accent)
		}
		text(x, cy+70, w, 26, 14, secondary, s)
		pill("cancel", "取消安装", ww-160, b, 117, false, !stopping.Load())
	case 5:
		title("安装完成")
		text(x, 97, w, 25, 15, secondary, appTitle+" "+version+" 已经可以使用了。")
		if edition == "ultra" {
			y := int32(251)
			if badgePlacement == "Header" {
				y = 126
			}
			label(x, y, w, 23, 13, 600, accent, badge, 0)
			text(x, 279, w, 20, 12, ink, signatureLine)
			text(x, 301, w, 20, 12, secondary, homeLine)
			text(x, 323, w, 20, 12, secondary, copyrightLine)
		}
		text(x, 349, w, 20, 11, secondary, buildLabel)
		tick("launch", "启动 "+appTitle, x, 153, w, !opt.noLaunch)
		tick("folder", "打开安装目录", x, 187, w, doneOpen)
		tick("data", "打开数据目录", x, 221, w, doneData)
		pill("finish", "完成", ww-160, b, 117, true, true)
	}
	if page >= 1 && page <= 3 {
		pill("back", "上一步", ww-281, b, 96, false, true)
		s := "下一步"
		if page == 3 {
			s = "安装"
		}
		pill("next", s, ww-175, b, 132, true, page != 1 || accept)
	}
	if notice != "" {
		text(x, b-53, w, 33, 12, accent, notice)
	}
	win.BitBlt(dc, 0, 0, r.Right, r.Bottom, canvas, 0, 0, win.SRCCOPY)
	win.SelectObject(canvas, old)
	win.DeleteObject(win.HGDIOBJ(bmp))
	win.DeleteDC(canvas)
}

func refresh() {
	previous = detect(opt.dir)
	checkSummary = "未安装"
	if previous.Version != "" {
		checkSummary = "已安装 " + previous.Version + "   →   " + version
		if compare(previous.Version, version) == 0 {
			opt.clean = false
		}
	}
	avail, e := volume(opt.dir)
	space = fmt.Sprintf("可用 %d MB    需要至少 %d MB", avail/mib, required()/mib+1)
	if e != nil {
		space = e.Error()
	}
	access = "可写"
	if e != nil || !writable(opt.dir) {
		access = "请更换目录或授权写入"
	}
	playing = "未运行"
	if len(running(opt)) != 0 {
		playing = "正在运行，继续安装前将请求关闭"
	}
}
func draw() {
	if window != 0 {
		win.InvalidateRect(window, nil, false)
	}
}
func layout() {
	if window == 0 {
		return
	}
	var r win.RECT
	win.GetClientRect(window, &r)
	if r.Right == 0 {
		return
	}
	ww = logical(r.Right)
	hh = logical(r.Bottom)
	region, _, _ := gdi.NewProc("CreateRoundRectRgn").Call(0, 0, uintptr(r.Right+1), uintptr(r.Bottom+1), uintptr(px(36)), uintptr(px(36)))
	user.NewProc("SetWindowRgn").Call(uintptr(window), region, 1)
	if edit == 0 {
		return
	}
	for _, c := range []win.HWND{lic, edit} {
		win.SendMessage(c, win.WM_SETFONT, uintptr(font(14, 400)), 1)
	}
	win.SetWindowPos(lic, 0, px(249), px(112), px(ww-300), px(hh-249), win.SWP_NOZORDER)
	win.SetWindowPos(edit, 0, px(251), px(131), px(ww-390), px(28), win.SWP_NOZORDER)
	win.ShowWindow(lic, win.SW_HIDE)
	win.ShowWindow(edit, win.SW_HIDE)
	if page == 1 {
		win.ShowWindow(lic, win.SW_SHOW)
	}
	if page == 3 {
		win.ShowWindow(edit, win.SW_SHOW)
	}
	draw()
}
func show(n int) {
	notice = ""
	page = n
	hover = ""
	down = ""
	hits = nil
	if n == 2 {
		refresh()
	}
	layout()
}
func hit(l uintptr) string {
	x, y := logical(int32(int16(l))), logical(int32(int16(l>>16)))
	for _, b := range hits {
		if x >= b.l && y >= b.t && x < b.l+b.w && y < b.t+b.h {
			return b.id
		}
	}
	return ""
}
func browse() {
	bi := win.BROWSEINFO{HwndOwner: window, LpszTitle: ptr("选择 PureTune 安装目录"), UlFlags: 0x51}
	id := win.SHBrowseForFolder(&bi)
	if id == 0 {
		return
	}
	defer win.CoTaskMemFree(id)
	var buf [32768]uint16
	if win.SHGetPathFromIDList(id, &buf[0]) {
		d := stringOf(buf[:])
		if !equal(filepath.Base(d), product) && !exists(join(d, appExe)) {
			d = join(d, product)
		}
		win.SendMessage(edit, win.WM_SETTEXT, 0, uintptr(unsafe.Pointer(ptr(d))))
	}
}
func begin() {
	if _, e := volume(opt.dir); e != nil {
		alert(e.Error())
		return
	}
	if !equal(opt.dir, previous.Dir) {
		opt.clean = false
		refresh()
		if previous.Version != "" {
			show(2)
			return
		}
	}
	if e := policy(opt, previous); e != nil {
		alert(e.Error())
		return
	}
	if e := ensureAccess(opt); e != nil {
		if e != cancel {
			alert(e.Error())
		}
		return
	}
	if e := validate(opt); e != nil {
		alert(e.Error())
		return
	}
	if opt.clean && !opt.keep && previous.Version != "" && !question("全新安装将移除该版本的用户数据，确定继续吗？") {
		return
	}
	progress.Lock()
	progress.finished, progress.err = false, nil
	progress.percent, progress.text = 0, "正在准备安装"
	progress.Unlock()
	show(4)
	go func(o options) {
		last := -1
		e := doInstall(o, func(n int, s string) {
			progress.Lock()
			progress.percent = n
			progress.text = s
			progress.Unlock()
			if n != last {
				win.PostMessage(window, msgProgress, 0, 0)
				last = n
			}
		})
		progress.Lock()
		progress.err = e
		progress.finished = true
		progress.Unlock()
		win.PostMessage(window, msgDone, 0, 0)
	}(opt)
}
func act(id string) {
	switch id {
	case "min":
		win.ShowWindow(window, win.SW_MINIMIZE)
	case "close", "cancel":
		if page == 4 {
			if !stopping.Load() && question("确定要取消安装并恢复之前的文件吗？") {
				stopping.Store(true)
				notice = "正在取消，请稍候…"
			}
			break
		}
		win.DestroyWindow(window)
	case "licenseText":
		if page == 1 {
			showingOriginal = !showingOriginal
			win.SendMessage(lic, win.WM_SETTEXT, 0, uintptr(unsafe.Pointer(ptr(licenseText(showingOriginal)))))
		}
	case "accept":
		accept = !accept
	case "next":
		if page == 1 && !accept {
			return
		}
		if page == 2 {
			if e := policy(opt, previous); e != nil {
				alert(e.Error())
				return
			}
		}
		if page == 3 {
			begin()
		} else if page < 3 {
			show(page + 1)
		}
	case "back":
		if page >= 1 && page <= 3 {
			show(page - 1)
		}
	case "upgrade":
		opt.clean = false
	case "clean":
		opt.clean = true
		opt.keep = true
	case "keep":
		opt.keep = !opt.keep
	case "browse":
		browse()
	case "desktop":
		opt.desktop = !opt.desktop
	case "menu":
		opt.menu = !opt.menu
	case "auto":
		opt.auto = !opt.auto
	case "launch":
		opt.noLaunch = !opt.noLaunch
	case "folder":
		doneOpen = !doneOpen
	case "data":
		doneData = !doneData
	case "finish":
		if !opt.noLaunch && !launch(join(opt.dir, appExe), nil) {
			alert("启动失败，请从安装目录手动打开 PureTune。")
		}
		if doneOpen {
			launch(opt.dir, nil)
		}
		if doneData {
			launch(opt.actualData(), nil)
		}
		win.DestroyWindow(window)
	}
	draw()
}
func wndProc(h win.HWND, m uint32, w, l uintptr) uintptr {
	switch m {
	case win.WM_NCCALCSIZE:
		return 0
	case win.WM_GETMINMAXINFO:
		a := (*[10]int32)(unsafe.Pointer(l))
		a[6] = px(760)
		a[7] = px(480)
		return 0
	case win.WM_NCHITTEST:
		var r win.RECT
		win.GetWindowRect(h, &r)
		x, y := logical(int32(int16(l))-r.Left), logical(int32(int16(l>>16))-r.Top)
		if x < 5 {
			if y < 8 {
				return 13
			}
			if y >= hh-8 {
				return 16
			}
			return 10
		}
		if x >= ww-5 {
			if y < 8 {
				return 14
			}
			if y >= hh-8 {
				return 17
			}
			return 11
		}
		if y < 5 {
			return 12
		}
		if y >= hh-5 {
			return 15
		}
		if y < 50 && x < ww-96 {
			return 2
		}
		return 1
	case 0x02e0: // WM_DPICHANGED
		dpi = int32(w & 65535)
		r := (*win.RECT)(unsafe.Pointer(l))
		old := fonts
		fonts = map[[2]int32]win.HFONT{}
		win.SetWindowPos(h, 0, r.Left, r.Top, r.Right-r.Left, r.Bottom-r.Top, win.SWP_NOZORDER)
		layout()
		for _, f := range old {
			win.DeleteObject(win.HGDIOBJ(f))
		}
		return 0
	case win.WM_SIZE:
		layout()
		return 0
	case win.WM_PAINT:
		if window != 0 {
			paint()
			return 0
		}
	case win.WM_ERASEBKGND:
		return 1
	case win.WM_COMMAND:
		if edit != 0 && l == uintptr(edit) && w>>16 == 0x300 {
			var b [32768]uint16
			win.SendMessage(edit, win.WM_GETTEXT, uintptr(len(b)), uintptr(unsafe.Pointer(&b[0])))
			opt.dir = clean(stringOf(b[:]))
			draw()
		}
	case win.WM_MOUSEMOVE:
		if id := hit(l); hover != id {
			hover = id
			draw()
		}
		return 0
	case win.WM_LBUTTONDOWN:
		down = hit(l)
		win.SetCapture(h)
		draw()
		return 0
	case win.WM_LBUTTONUP:
		win.ReleaseCapture()
		id := down
		down = ""
		if id != "" && id == hit(l) {
			act(id)
		} else {
			draw()
		}
		return 0
	case win.WM_CLOSE:
		act("close")
		return 0
	case win.WM_DESTROY:
		win.PostQuitMessage(int32(result))
		return 0
	case msgProgress:
		draw()
		return 0
	case msgDone:
		progress.Lock()
		if page != 4 || !progress.finished {
			progress.Unlock()
			return 0
		}
		progress.finished = false
		e := progress.err
		progress.Unlock()
		result = code(opt, e)
		if e == nil {
			show(5)
		} else {
			win.DestroyWindow(h)
		}
		return 0
	}
	return win.DefWindowProc(h, m, w, l)
}
func wizard(o options) int {
	opt = o
	instance = win.GetModuleHandle(nil)
	windows.CoInitializeEx(0, windows.COINIT_APARTMENTTHREADED)
	defer windows.CoUninitialize()
	d, _, _ := user.NewProc("GetDpiForSystem").Call()
	if d >= 96 {
		dpi = int32(d)
	}
	exe, _ := os.Executable()
	user.NewProc("PrivateExtractIconsW").Call(uintptr(unsafe.Pointer(ptr(exe))), 0, uintptr(px(96)), uintptr(px(96)), uintptr(unsafe.Pointer(&icon)), 0, 1, 0)
	if icon == 0 {
		icon = win.LoadIcon(instance, win.MAKEINTRESOURCE(1))
	}
	name := ptr("PureTune.Installer")
	wc := win.WNDCLASSEX{HInstance: instance, HIcon: icon, HCursor: win.LoadCursor(0, win.MAKEINTRESOURCE(win.IDC_ARROW)), LpszClassName: name, LpfnWndProc: syscall.NewCallback(wndProc)}
	wc.CbSize = uint32(unsafe.Sizeof(wc))
	if win.RegisterClassEx(&wc) == 0 {
		return code(opt, fail("无法创建安装界面"))
	}
	window = win.CreateWindowEx(0, name, ptr(appTitle+" 安装程序"), win.WS_POPUP|win.WS_MINIMIZEBOX|win.WS_SYSMENU|win.WS_THICKFRAME|win.WS_CLIPCHILDREN,
		(win.GetSystemMetrics(0)-px(760))/2, (win.GetSystemMetrics(1)-px(480))/2, px(760), px(480), 0, 0, instance, nil)
	if window == 0 {
		return code(opt, fail("无法打开安装窗口"))
	}
	license, e := os.ReadFile(filepath.Join(source, "LICENSE.txt"))
	if e != nil {
		return code(opt, e)
	}
	licenseOriginal = string(license)
	lic = win.CreateWindowEx(0, ptr("EDIT"), ptr(licenseText(false)), win.WS_CHILD|win.WS_VSCROLL|win.ES_READONLY|win.ES_MULTILINE|win.ES_AUTOVSCROLL, 0, 0, 0, 0, window, 0, instance, nil)
	edit = win.CreateWindowEx(0, ptr("EDIT"), ptr(opt.dir), win.WS_CHILD|win.ES_AUTOHSCROLL, 0, 0, 0, 0, window, 0, instance, nil)
	if lic == 0 || edit == 0 {
		return code(opt, fail("无法初始化协议或目录输入框"))
	}
	if free, err := volume(opt.dir); err != nil {
		notice = err.Error()
	} else if free < required() {
		notice = "默认位置磁盘空间不足，请在安装选项中更换目录"
	}
	layout()
	win.ShowWindow(window, win.SW_SHOWNORMAL)
	win.UpdateWindow(window)
	var msg win.MSG
	for win.GetMessage(&msg, 0, 0, 0) > 0 {
		if msg.Message == win.WM_KEYDOWN {
			switch msg.WParam {
			case 27:
				act("close")
				continue
			case 13:
				if page == 5 {
					act("finish")
				} else {
					act("next")
				}
				continue
			case 32:
				if page == 1 {
					act("accept")
					continue
				}
			}
		}
		win.TranslateMessage(&msg)
		win.DispatchMessage(&msg)
	}
	return result
}
