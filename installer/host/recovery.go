//go:build !provision

package main

import (
	"crypto/rand"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"time"

	"golang.org/x/sys/windows"
)

// Live rollback journal and durable recovery points serve different lifetimes.
// Only the journal may own staging. A point becomes eligible for rotation after done.
type entry struct {
	Path   string
	Bytes  int64
	SHA256 string // empty only for directories
}
type recoveryManifest struct {
	Instance, Transaction, InstallDir, DataDir, From, To string
	Sequence                                             uint64
	Files                                                []entry
}
type receipt struct {
	ID, SHA256, Version, Legacy string
	Sequence                    uint64
}
type catalog struct {
	Instance  string
	Last      uint64
	Points    []receipt
	Importing bool   `json:",omitempty"`
	Retiring  string `json:",omitempty"`
}
type recoveryPlan struct {
	recoveryManifest
	size    uint64
	sources map[string]string
}

func instanceKey(dir string) string {
	sum := sha256.Sum256([]byte("PureTune/v1/" + strings.ToUpper(clean(dir))))
	return hex.EncodeToString(sum[:16])
}
func recoveryRoot(dir string) string {
	return join(filepath.Dir(dir), ".PureTune-Recovery-"+instanceKey(dir))
}
func transactionID() string {
	var b [16]byte
	if _, err := rand.Read(b[:]); err != nil {
		panic(err)
	}
	return hex.EncodeToString(b[:])
}
func validID(s string) bool {
	_, e := hex.DecodeString(s)
	return len(s) == 32 && e == nil && s == strings.ToLower(s)
}
func lockInstance(dir string) (func(), error) {
	h, err := windows.CreateMutex(nil, false, ptr("Local\\PureTune-Install-"+instanceKey(dir)))
	if err != nil || h == 0 {
		if h != 0 {
			windows.CloseHandle(h)
		}
		return nil, fail("此安装目录已有升级或恢复操作，请稍后重试")
	}
	return func() { windows.CloseHandle(h) }, nil
}
func overlap(a, b string) bool { return equal(clean(a), clean(b)) || child(a, b) || child(b, a) }
func regularTree(path string) error {
	return filepath.WalkDir(path, func(p string, d os.DirEntry, err error) error {
		if err != nil {
			return err
		}
		return noLink(p)
	})
}
func noLink(p string) error {
	attr, e := windows.GetFileAttributes(ptr(long(p)))
	if e != nil {
		return e
	}
	if attr&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0 {
		return fail("备份路径包含链接或挂载点：%s", p)
	}
	return nil
}
func missing(p string) bool { _, e := os.Lstat(p); return os.IsNotExist(e) }
func validatePath(path string) error {
	if !filepath.IsAbs(path) || clean(path) != path || strings.ContainsRune(path, 0) {
		return fail("无效的恢复路径")
	}
	if _, err := volume(path); err != nil {
		return err
	}
	if err := regularPath(path); err != nil {
		return err
	}
	// Reject 8.3 aliases and Win32 trailing-dot/space aliases before ancestry tests.
	for p := path; filepath.Dir(p) != p; p = filepath.Dir(p) {
		if strings.TrimRight(p, " .") != p {
			return fail("路径末尾不可包含空格或点")
		}
		if missing(p) {
			continue
		}
		if err := noLink(p); err != nil {
			return err
		}
		buf := make([]uint16, 32768)
		n, e := windows.GetLongPathName(ptr(long(p)), &buf[0], uint32(len(buf)))
		if e != nil || n == 0 || n >= uint32(len(buf)) || !equal(clean(stringOf(buf)), p) {
			return fail("请使用磁盘上的完整目录名：%s", p)
		}
		break
	}
	return nil
}

func loadCatalog(d string) (catalog, error) {
	root := recoveryRoot(d)
	var c catalog
	if e := validatePath(root); e != nil {
		return c, e
	}
	if missing(root) {
		c.Instance = instanceKey(d)
		return c, nil
	}
	path := join(root, "index.json")
	if e := noLink(path); e != nil {
		return c, fail("备份索引缺失或不可读，请保留 %s：%w", root, e)
	}
	b, e := os.ReadFile(path)
	if e != nil {
		return c, e
	}
	// A missing field must not inherit defaults for a new installation.
	// Points may be JSON null before the first receipt, but must be present.
	var disk struct {
		catalog
		Last   *uint64
		Points json.RawMessage
	}
	if json.Unmarshal(b, &disk) != nil || disk.Instance != instanceKey(d) ||
		disk.Last == nil || json.Unmarshal(disk.Points, &c.Points) != nil {
		return c, fail("备份索引不完整或不属于此安装目录，已保留原件")
	}
	c.Instance, c.Last, c.Importing, c.Retiring = disk.Instance, *disk.Last, disk.Importing, disk.Retiring
	var last uint64
	ids := map[string]bool{}
	for _, r := range c.Points {
		if !validID(r.ID) || ids[r.ID] || r.Sequence <= last || r.Sequence > c.Last || len(r.SHA256) != 64 {
			return c, fail("备份索引记录无效")
		}
		last = r.Sequence
		ids[r.ID] = true
	}
	if c.Retiring != "" && (len(c.Points) == 0 || c.Retiring != c.Points[0].ID) {
		return c, fail("恢复点清理记录异常")
	}
	return c, nil
}
func storeCatalog(d string, c catalog) error {
	root := recoveryRoot(d)
	if e := validatePath(root); e != nil {
		return e
	}
	if missing(root) {
		sid, err := ownerSID()
		if err != nil {
			return err
		}
		if e := privateDirectory(long(root), sid, "FA"); e != nil {
			return e
		}
	}
	return writeJSON(join(root, "index.json"), c)
}

// Recognise historical containers by evidence, never by a generic directory name.
func historical(p string) bool {
	name := filepath.Base(p)
	if name == journalName && fileText(join(p, "owner")) == product {
		return true
	}
	if strings.HasPrefix(name, ".PureTune-Recovery-") && exists(join(p, "index.json")) {
		var index catalog
		return json.Unmarshal([]byte(fileText(join(p, "index.json"))), &index) == nil && validID(index.Instance) && name == ".PureTune-Recovery-"+index.Instance
	}
	if strings.HasPrefix(name, ".pt-backup-") && exists(join(p, ".puretune-owned")) {
		return true
	}
	for _, prefix := range []string{"Data.bak-", "Config.bak-"} {
		if strings.HasPrefix(name, prefix) {
			_, e := time.Parse("20060102-150405.000", strings.TrimPrefix(name, prefix))
			if e == nil && exists(join(p, ".puretune-owned")) {
				return true
			}
		}
	}
	if exists(join(p, "manifest.json")) && validID(name) {
		var m recoveryManifest
		if json.Unmarshal([]byte(fileText(join(p, "manifest.json"))), &m) == nil && m.Transaction == name && validID(m.Instance) {
			return true
		}
	}
	if exists(join(p, appExe)) && exists(join(p, "version.json")) {
		var meta metadata
		if json.Unmarshal([]byte(fileText(join(p, "version.json"))), &meta) == nil && meta.Product == product && exists(join(p, "Data")) {
			return true
		}
	}
	return false
}
func fileText(p string) string {
	if noLink(p) != nil {
		return ""
	}
	b, _ := os.ReadFile(p)
	return string(b)
}
func pruneTree(p string, d os.DirEntry, base string) (bool, error) {
	if e := noLink(p); e != nil {
		return false, e
	}
	return d.IsDir() && !equal(base, p) && historical(p), nil
}

// Runtime is part of Data, including any locally owned files. The launcher also
// carries its own signed-release payload and verifies it on extraction.
func planBackup(d, base, data, from, to, id string, seq uint64) (*recoveryPlan, error) {
	m := &recoveryPlan{recoveryManifest: recoveryManifest{Instance: instanceKey(d), Transaction: id, InstallDir: d, DataDir: data, From: from, To: to, Sequence: seq}, sources: map[string]string{}}
	root := recoveryRoot(d)
	if overlap(root, base) || overlap(root, data) || overlap(join(d, journalName), data) {
		return nil, fail("备份、安装与数据目录不可相互包含")
	}
	for _, p := range []string{base, data, root} {
		if e := validatePath(p); e != nil {
			return nil, e
		}
	}
	paths := append(append([]string{}, owned...), "Data", "Config")
	for _, name := range paths {
		path := join(base, name)
		if name == "Data" && equal(base, d) {
			path = data
		}
		if missing(path) {
			if name == appExe || name == "version.json" || name == uninstallExe {
				return nil, fail("旧程序缺少 %s，无法建立完整恢复点", name)
			}
			continue
		}
		e := filepath.WalkDir(path, func(p string, de os.DirEntry, e error) error {
			if e != nil {
				return e
			}
			if e = checkCancel(); e != nil {
				return e
			}
			if name == "Data" && equal(base, d) && !de.IsDir() {
				switch strings.ToLower(de.Name()) {
				case "session.json", "session.json.tmp", "qq_cookie.txt", "qq_cookie.txt.tmp", "qq_renewal.bin", "qq_renewal.dat":
					return nil
				}
			}
			skip, e := pruneTree(p, de, path)
			if e != nil {
				return e
			}
			if skip {
				return filepath.SkipDir
			}
			if p == path && (name == "Data" || name == "Config") != de.IsDir() {
				return fail("备份项目类型异常：%s", name)
			}
			rel, e := filepath.Rel(base, p)
			if name == "Data" {
				rel, e = filepath.Rel(path, p)
				rel = join(name, rel)
			}
			if e != nil || !filepath.IsLocal(rel) {
				return fail("无法生成备份相对路径")
			}
			info, e := de.Info()
			if e != nil {
				return e
			}
			f := entry{Path: filepath.ToSlash(rel)}
			if !de.IsDir() {
				if !info.Mode().IsRegular() {
					return fail("无法备份特殊文件：%s", p)
				}
				f.Bytes = info.Size()
				f.SHA256 = "pending"
				m.size += uint64(f.Bytes)
			}
			m.Files = append(m.Files, f)
			m.sources[f.Path] = p
			return nil
		})
		if e != nil {
			return nil, e
		}
	}
	return m, nil
}
func sumFile(name string, buf []byte, canCancel bool) (string, error) {
	if e := noLink(name); e != nil {
		return "", e
	}
	f, e := os.Open(name)
	if e != nil {
		return "", e
	}
	defer f.Close()
	h := sha256.New()
	for {
		if canCancel {
			if e := checkCancel(); e != nil {
				return "", e
			}
		}
		n, err := f.Read(buf)
		if n > 0 {
			h.Write(buf[:n])
		}
		if err == io.EOF {
			break
		}
		if err != nil {
			return "", err
		}
	}
	return hex.EncodeToString(h.Sum(nil)), nil
}

func (m *recoveryPlan) materialize(stage string, advance func(int)) error {
	if stage != "" {
		// A same-volume move into the catalog can retain the staging DACL.
		sid, err := ownerSID()
		if err != nil {
			return err
		}
		if e := privateDirectory(long(stage), sid, "FA"); e != nil {
			return e
		}
	}
	buf := make([]byte, 512*1024)
	for i := range m.Files {
		if e := checkCancel(); e != nil {
			return e
		}
		f := &m.Files[i]
		src := m.sources[f.Path]
		if e := regularPath(src); e != nil {
			return e
		}
		if f.SHA256 == "" {
			if stage != "" {
				if e := os.Mkdir(join(stage, f.Path), 0700); e != nil {
					return e
				}
			}
			continue
		}
		if stage == "" {
			h, e := sumFile(src, buf, true)
			if e != nil {
				return e
			}
			f.SHA256 = h
		} else {
			h := sha256.New()
			if e := copyAndHash(src, join(stage, f.Path), advance, buf, f.Bytes, h); e != nil {
				return e
			}
			f.SHA256 = hex.EncodeToString(h.Sum(nil))
		}
	}
	return nil
}

func pointDir(d string, r receipt) string {
	if r.Legacy != "" {
		return r.Legacy
	}
	return join(recoveryRoot(d), r.ID)
}
func validatePoint(d string, m recoveryManifest, base string, external, canCancel bool) error {
	if m.Instance != instanceKey(d) || !equal(m.InstallDir, d) || !validID(m.Transaction) || m.From == "" || m.Sequence == 0 {
		return fail("恢复点与安装实例不符")
	}
	if e := validatePath(base); e != nil {
		return e
	}
	if e := validatePath(m.DataDir); e != nil {
		return e
	}
	var meta metadata
	if regularPath(join(base, "version.json")) != nil || readMeta(base, &meta) != nil || meta.Product != product || meta.Version != m.From || len(meta.SHA256) != 64 {
		return fail("恢复点版本元数据不一致")
	}
	actualData := meta.Data
	if !filepath.IsAbs(actualData) {
		actualData = join(d, actualData)
	}
	if !equal(clean(actualData), m.DataDir) {
		return fail("恢复点数据路径异常")
	}
	fileMap := make(map[string]entry, len(m.Files))
	for _, f := range m.Files {
		if !filepath.IsLocal(f.Path) || filepath.ToSlash(filepath.Clean(f.Path)) != f.Path || strings.ContainsAny(f.Path, ":\\") || f.Path == "." || fileMap[f.Path].Path != "" {
			return fail("恢复点中含有无效路径")
		}
		fileMap[f.Path] = f
	}
	if fileMap[appExe].Bytes <= 0 || !equal(fileMap[appExe].SHA256, meta.SHA256) || fileMap[uninstallExe].Bytes <= 0 || fileMap["version.json"].Bytes <= 0 {
		return fail("旧版程序与记录的 SHA-256 不一致，已保留原文件")
	}
	if e := regularPath(join(base, appExe)); e != nil {
		return e
	}
	if v := fileVersion(join(base, appExe)); (v == "" && fileVersion(join(source, appExe)) != "") || (v != "" && compare(v, m.From) != 0) {
		return fail("恢复点播放器版本不一致")
	}
	if !equal(m.DataDir, join(d, "Data")) && (fileMap["data.path"].Bytes == 0 || !equal(clean(fileText(join(base, "data.path"))), m.DataDir)) {
		return fail("缺少原始数据目录记录")
	}
	buf := make([]byte, 512*1024)
	inspect := func(p string, de os.DirEntry, e error) error {
		if e != nil {
			return e
		}
		if e = noLink(p); e != nil {
			return e
		}
		if equal(base, p) {
			return nil
		}
		rel, e := filepath.Rel(base, p)
		if e != nil {
			return e
		}
		rel = filepath.ToSlash(rel)
		if rel == "manifest.json" && !de.IsDir() {
			return nil
		}
		if external && de.IsDir() && (strings.HasPrefix(rel, "Data/") || strings.HasPrefix(rel, "Config/")) && historical(p) {
			return filepath.SkipDir
		}
		f, ok := fileMap[rel]
		if !ok || de.IsDir() != (f.SHA256 == "") {
			return fail("恢复点文件集合异常：%s", rel)
		}
		delete(fileMap, rel)
		if de.IsDir() {
			return nil
		}
		info, e := de.Info()
		if e != nil {
			return e
		}
		if f.Bytes != info.Size() {
			return fail("恢复点文件大小不一致：%s", rel)
		}
		h, e := sumFile(p, buf, canCancel)
		if e != nil {
			return e
		}
		if h != f.SHA256 {
			return fail("恢复点内容不一致：%s", rel)
		}
		return nil
	}
	if external {
		for _, n := range append(append([]string{}, owned...), "Data", "Config") {
			p := join(base, n)
			if !missing(p) {
				if e := filepath.WalkDir(p, inspect); e != nil {
					return e
				}
			}
		}
	} else if e := filepath.WalkDir(base, inspect); e != nil {
		return e
	}
	if len(fileMap) != 0 {
		return fail("恢复点文件缺失")
	}
	return nil
}

func verifyReceipt(d string, r receipt) (recoveryManifest, error) {
	var m recoveryManifest
	if !validID(r.ID) {
		return m, fail("无效的恢复点编号")
	}
	p := join(recoveryRoot(d), r.ID, "manifest.json")
	if r.Legacy != "" {
		valid := false
		for _, parent := range legacyDirs(d) {
			if equal(filepath.Dir(r.Legacy), parent) {
				valid = true
			}
		}
		if !valid {
			return m, fail("旧备份不在登记来源中")
		}
		p = join(recoveryRoot(d), "legacy-"+r.ID+".json")
	}
	if e := regularPath(p); e != nil {
		return m, e
	}
	b, e := os.ReadFile(p)
	if e != nil {
		return m, e
	}
	if fmt.Sprintf("%x", sha256.Sum256(b)) != r.SHA256 || json.Unmarshal(b, &m) != nil || m.Transaction != r.ID || m.Sequence != r.Sequence || m.From != r.Version {
		return m, fail("恢复点清单校验失败")
	}
	return m, validatePoint(d, m, pointDir(d, r), r.Legacy != "", false)
}

// The only legacy locations ever read. Never rename, prune or write inside them.
func legacyDirs(d string) []string {
	return []string{join(d, "版本备份"), join(filepath.Dir(d), "安装前独立备份"), join(filepath.Dir(d), "更新备份")}
}
func discoverLegacy(d string, prior metadata) []string {
	var result []string
	for _, parent := range legacyDirs(d) {
		if regularPath(parent) != nil {
			continue
		}
		folders, _ := os.ReadDir(parent)
		for _, f := range folders {
			p := join(parent, f.Name())
			if !f.IsDir() || regularPath(p) != nil || regularPath(join(p, "version.json")) != nil {
				continue
			}
			var m metadata
			if readMeta(p, &m) != nil || m.Product != product || m.InstalledAt == "" || m.InstalledAt != prior.InstalledAt || !equal(m.Data, "Data") || !strings.Contains(f.Name(), m.Version) || !exists(join(p, "Data", "settings.json")) {
				continue
			}
			if regularPath(join(p, appExe)) != nil {
				continue
			}
			if v := fileVersion(join(p, appExe)); v == "" || compare(m.Version, v) != 0 {
				continue
			}
			result = append(result, p)
		}
	}
	sort.Slice(result, func(i, j int) bool {
		return compare(fileVersion(join(result[i], appExe)), fileVersion(join(result[j], appExe))) < 0
	})
	if len(result) > 2 {
		result = result[len(result)-2:]
	}
	return result
}
func beginCatalog(o options, prior metadata) (catalog, error) {
	return beginCatalogProgress(o, prior, func(int, string) {})
}
func beginCatalogProgress(o options, prior metadata, report reportStep) (catalog, error) {
	d := o.dir
	c, e := loadCatalog(d)
	if e != nil || !missing(recoveryRoot(d)) && !c.Importing {
		return c, e
	}
	// Keep the import resumable if the user cancels a multi-GB legacy scan.
	if c.Importing {
		logLine(o, fmt.Sprintf("继续核对历史恢复点，已登记 %d 份", len(c.Points)))
	}
	c.Importing = true
	if e = storeCatalog(d, c); e != nil {
		return c, fail("无法在程序目录旁登记恢复点，请检查父目录写入权限：%w", e)
	}
	candidates := discoverLegacy(d, prior)
	for i, p := range candidates {
		seen := false
		for _, r := range c.Points {
			if r.Legacy != "" && equal(r.Legacy, p) {
				seen = true
				break
			}
		}
		if seen {
			continue
		}
		var meta metadata
		if readMeta(p, &meta) != nil {
			continue
		}
		describe := func(text string) {
			s := fmt.Sprintf("%s（%d/%d）", text, i+1, len(candidates))
			logLine(o, s)
			report(2, s)
		}
		describe("正在核对历史文件清单")
		m, x := planBackup(d, p, join(d, "Data"), meta.Version, prior.Version, transactionID(), c.Last+1)
		if x == nil {
			describe("正在读取历史备份")
			x = m.materialize("", nil)
		}
		if x == nil {
			describe("正在校验历史恢复点")
			x = validatePoint(d, m.recoveryManifest, p, true, true)
		}
		if x != nil {
			if errors.Is(x, cancel) {
				return c, x
			}
			logLine(o, "保留未能校验的旧恢复目录："+x.Error())
			continue
		}
		describe("正在登记历史恢复点")
		path := join(recoveryRoot(d), "legacy-"+m.Transaction+".json")
		if e = writeJSON(path, m.recoveryManifest); e != nil {
			return c, e
		}
		h := checksum(path)
		if h == "" {
			return c, fail("无法登记旧备份")
		}
		c.Last = m.Sequence
		c.Points = append(c.Points, receipt{m.Transaction, h, m.From, p, c.Last})
		if e = storeCatalog(d, c); e != nil {
			return c, e
		}
	}
	c.Importing = false
	return c, storeCatalog(d, c)
}
func stagePoint(o options, j *journal, m *recoveryPlan, advance func(int)) error {
	work := join(o.dir, journalName)
	stage := join(work, "point")
	if e := m.materialize(stage, advance); e != nil {
		return e
	}
	// Re-enumerate source files to catch additions, removals and type changes mid-copy.
	current, e := planBackup(o.dir, o.dir, j.SrcData, m.From, m.To, m.Transaction, m.Sequence)
	if e != nil {
		return e
	}
	if len(current.Files) != len(m.Files) {
		return fail("备份期间文件数量发生变化")
	}
	for i, f := range current.Files {
		p := m.Files[i]
		if f.Path != p.Path || f.Bytes != p.Bytes || (f.SHA256 == "") != (p.SHA256 == "") {
			return fail("备份期间文件集合发生变化")
		}
	}
	path := join(stage, "manifest.json")
	if e = writeJSON(path, m.recoveryManifest); e != nil {
		return e
	}
	if e = validatePoint(o.dir, m.recoveryManifest, stage, false, true); e != nil {
		return e
	}
	h := checksum(path)
	if h == "" {
		return fail("无法校验恢复清单")
	}
	j.Point = &receipt{m.Transaction, h, m.From, "", m.Sequence}
	return writeJSON(join(work, "state.json"), j)
}

// The atomic catalog write is the publication boundary. A crash after the
// directory move, or after the catalog write, resumes the same transaction.
func publishPoint(d string, r receipt) error {
	if !validID(r.ID) || r.Legacy != "" {
		return fail("非法恢复事务")
	}
	c, e := loadCatalog(d)
	if e != nil {
		return e
	}
	for _, q := range c.Points {
		if q == r {
			return nil
		}
	}
	if c.Last+1 != r.Sequence {
		return fail("恢复点顺序异常，已保留事务")
	}
	stage := join(d, journalName, "point")
	dest := pointDir(d, r)
	if !missing(stage) {
		if e = regularPath(stage); e != nil {
			return e
		}
		if e = windows.MoveFileEx(ptr(long(stage)), ptr(long(dest)), windows.MOVEFILE_WRITE_THROUGH); e != nil {
			return e
		}
	}
	if _, e = verifyReceipt(d, r); e != nil {
		return e
	}
	c.Last = r.Sequence
	c.Points = append(c.Points, r)
	return storeCatalog(d, c)
}

// Probe DELETE sharing on the entire, already authenticated tree before
// touching anything. A busy file never triggers a partial best-effort wipe.
func removable(root string) error {
	return filepath.WalkDir(root, func(p string, de os.DirEntry, e error) error {
		if e != nil {
			return e
		}
		if e = noLink(p); e != nil {
			return e
		}
		h, e := windows.CreateFile(ptr(long(p)), windows.DELETE|windows.GENERIC_READ, 0, nil, windows.OPEN_EXISTING, windows.FILE_FLAG_BACKUP_SEMANTICS|windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
		if e != nil {
			return e
		}
		return windows.CloseHandle(h)
	})
}
func rotate(d string, purge bool) error {
	c, e := loadCatalog(d)
	if e != nil {
		return e
	}
	keep := 2
	if purge {
		keep = 0
		if c.Importing {
			c.Importing = false
			if e = storeCatalog(d, c); e != nil {
				return e
			}
		}
	}
	if len(c.Points) <= keep {
		return nil
	}
	if !purge {
		for _, r := range c.Points[len(c.Points)-keep:] {
			if _, e = verifyReceipt(d, r); e != nil {
				return e
			}
		}
	}
	for len(c.Points) > keep {
		r := c.Points[0]
		path := pointDir(d, r)
		if r.Legacy != "" {
			path = join(recoveryRoot(d), "legacy-"+r.ID+".json")
		}
		// A crash after verified removal but before the final index update
		// can only acknowledge that exact receipt. Unknown gaps stay visible.
		if c.Retiring != r.ID || !missing(path) {
			if _, e = verifyReceipt(d, r); e != nil {
				return e
			}
			if e = removable(path); e != nil {
				return e
			}
			c.Retiring = r.ID
			if e = storeCatalog(d, c); e != nil {
				return e
			}
			if r.Legacy != "" {
				e = remove(path) // never remove a legacy source directory
			} else {
				e = os.RemoveAll(path)
			}
			if e != nil {
				return e
			}
		}
		c.Retiring = ""
		c.Points = c.Points[1:]
		if e = storeCatalog(d, c); e != nil {
			return e
		}
	}
	return nil
}
func preflight(o options, j journal, m *recoveryPlan, copyBytes, configBytes uint64) error {
	need := map[string]uint64{}
	paths := map[string]string{}
	add := func(path string, bytes uint64) {
		v := strings.ToUpper(filepath.VolumeName(path))
		paths[v] = path
		need[v] += bytes
	}
	add(o.dir, required()+16*mib)
	for _, n := range owned {
		if st, e := os.Stat(join(o.dir, n)); e == nil {
			add(o.dir, uint64(st.Size()))
		}
	}
	if m != nil {
		add(recoveryRoot(o.dir), m.size+uint64(len(m.Files))*4608)
	}
	if !j.InPlace && j.Keep {
		add(j.DestData, copyBytes)
		add(o.dir, configBytes)
	}
	if fileVersion(join(source, appExe)) != "" {
		add(o.dir, 320*mib)
	}
	for v, n := range need {
		free, e := freeSpace(paths[v])
		if e != nil {
			return e
		}
		if free < n {
			return fail("%s 可用空间不足，本次安装需要约 %d MB，当前剩余 %d MB", v, n/mib+1, free/mib)
		}
	}
	return nil
}

var freeSpace = volume
