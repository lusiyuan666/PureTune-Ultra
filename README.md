# PureTune Ultra

**一个播放队列，听 QQ 音乐、网易云音乐和本地收藏。** 把散在几处的歌排进同一张歌单，点开封面看逐字歌词，收起主窗口也能留一句在桌面上。

[**下载 Windows x64 正式版 · 12.7.11**](https://github.com/lusiyuan666/PureTune-Ultra/releases/download/v12.7.11/PureTune-12.7.11-Setup-x64.exe)　·　[发布说明与校验](https://github.com/lusiyuan666/PureTune-Ultra/releases/tag/v12.7.11)　·　[界面图集](docs/Gallery.md)　·　[升级与数据](#升级与数据)

Windows 10 1809 及以上版本、Windows 11　｜　.NET 10 · WPF · BASS　｜　原作 [i-han9 / PureTune](https://github.com/i-han9/PureTune)　·　Ultra 维护 [@lusiyuan666](https://github.com/lusiyuan666)

<a href="docs/screenshots/jay/lyrics.png?raw=true"><img src="docs/screenshots/jay/lyrics.jpg" alt="周杰伦《东风破》的流光背景，右侧歌词扫光停在句中，左侧是《叶惠美》封面和播放控制" width="100%"></a>

<p align="center">周杰伦《东风破》 · 《叶惠美》　｜　流光背景与逐字扫光　｜　<a href="docs/screenshots/jay/lyrics.png?raw=true">查看无损原图</a></p>

[主要功能](#主要功能)　·　[Ultra 特色功能](#ultra-特色功能)　·　[更新说明](#更新说明)　·　[相比原版](#相比原版)　·　[常用设置](#常用设置)　·　[快捷键](#快捷键)　·　[从源码构建](#从源码构建)

## 主要功能

### 01　发现音乐与浏览专辑

从主页的精选歌单和榜单挑一首，或直接搜「周杰伦」。搜索结果上方能切换 QQ 音乐和网易云音乐，保留刚才的关键词。点歌手名进入主页，可以从排行里找单曲，也能沿着发行年份翻专辑。

<table>
  <tr>
    <td width="66%" valign="middle"><a href="docs/screenshots/jay/home.jpg?raw=true"><img src="docs/screenshots/jay/home.jpg" alt="浅色主页的歌单推荐、官方排行榜和左侧收藏列表，播放栏为周杰伦《东风破》" width="100%"></a></td>
    <td width="34%" valign="middle"><a href="docs/screenshots/jay/artist.jpg?raw=true"><img src="docs/screenshots/jay/artist.jpg" alt="周杰伦歌手页的最新发行、歌曲排行和代表专辑" width="100%"></a><br><a href="docs/screenshots/jay/albums.jpg?raw=true"><img src="docs/screenshots/jay/albums.jpg" alt="深色流光下展开的周杰伦代表专辑墙" width="100%"></a></td>
  </tr>
</table>

展开「代表专辑」，选中[《七里香》](docs/screenshots/jay/album.jpg?raw=true)查看完整曲序。返回歌手主页时，展开状态和浏览位置都会保留，可以接着翻下一张。[查看找歌和浏览步骤](docs/Gallery.md#从主页到专辑)

### 02　歌单、收藏与本地曲库

左侧把自己创建和收藏的歌单分开列出。以「耳机里的夏天」为例，原歌单有 12 首歌，又在电脑上加了 4 首 QQ 音乐的歌。《东风破》排在第五首，歌名旁的小图标标出了来源。

<a href="docs/screenshots/jay/collection.png?raw=true"><img src="docs/screenshots/jay/collection.jpg" alt="正在听周杰伦《东风破》，左侧展开两张自建歌单和三张收藏歌单，右侧是含四首跨平台歌曲的混合歌单" width="100%"></a>

**给现有歌单加歌**　把鼠标移到歌曲上，点「＋」选择目标。同平台的可编辑歌单可以同步到云端。跨平台加入的歌保存在本机，点「仅看跨平台」可以单独查看。

**把几张歌单合成一张**　在「本机歌单」选择「合并导入」，勾选多个来源，预览新增和重复数量后再保存。原歌单保留。[查看合并、筛选与备份](docs/Gallery.md#歌单与定位)

**整理硬盘里的唱片**　按歌曲、专辑或歌手浏览本地音乐，开启目录监听后可以自动发现新文件。播放器能读取内嵌封面与歌词，也能识别歌曲旁边以及 `Lyrics`、`lrc` 子目录中的同名 LRC。

### 03　播放控制与沉浸歌词

点底部播放栏的封面进入歌词页，按 `F11` 切换全屏。换一张唱片，流光会随封面变色。《搁浅》的背景偏暖，《东风破》则以墨绿色为主。左侧展开待播清单时，右侧歌词依然可见。

<table>
  <tr>
    <td width="66%" valign="middle"><a href="docs/screenshots/jay/sweep.jpg?raw=true"><img src="docs/screenshots/jay/sweep.jpg" alt="周杰伦《搁浅》的暖色流光背景与逐字扫光" width="100%"></a></td>
    <td width="34%" valign="middle"><a href="docs/screenshots/jay/next.jpg?raw=true"><img src="docs/screenshots/jay/next.jpg" alt="歌词页在封面位置展开五首歌的待播清单，旁边保留逐字歌词" width="100%"></a><br><a href="docs/screenshots/jay/actions.jpg?raw=true"><img src="docs/screenshots/jay/actions.jpg" alt="播放控制区加号菜单中的添加到歌单、下载歌曲和封面律动" width="100%"></a></td>
  </tr>
</table>

进度条下方依次是独占输出、音质、评论和桌面歌词。点爱心收藏当前曲目，点「＋」添加到歌单、下载歌曲或打开封面律动。想换歌词版本、调整字号或校时，打开左上角的「歌词选项」。[查看歌词页操作](docs/Gallery.md#歌词与翻译)

### 04　音质、音效与外观

QQ 音乐和网易云音乐可以分别选择首选音质。换专辑时音量忽大忽小，可以先开智能响度平衡。想让人声更突出，就从「温暖人声」开始调十段均衡器。耳机、音箱和跟随系统默认各自保存设置。

<table>
  <tr>
    <td width="66%" valign="middle"><a href="docs/screenshots/jay/eq.jpg?raw=true"><img src="docs/screenshots/jay/eq.jpg" alt="开启智能响度平衡，十段均衡器使用温暖人声预设" width="100%"></a></td>
    <td width="34%" valign="middle"><a href="docs/screenshots/jay/quality.jpg?raw=true"><img src="docs/screenshots/jay/quality.jpg" alt="QQ 音乐音质选择，首选、当前音质和本曲原音源开关" width="100%"></a><br><a href="docs/screenshots/jay/theme.jpg?raw=true"><img src="docs/screenshots/jay/theme.jpg" alt="深色流光预览和我的搭配保存、导入、导出入口" width="100%"></a></td>
  </tr>
</table>

在「外观与界面」里搭配明暗主题、强调色、主页背景和液态玻璃。先看预览，满意后再应用。喜欢的组合可以命名保存，导出搭配时只保留名称和外观参数。[查看音质与均衡器](docs/Gallery.md#音质与均衡器) · [查看外观与性能](docs/Gallery.md#外观与性能)

## Ultra 特色功能

### 跨平台听歌，随时回到原来的位置

| 使用场景 | 播放器会怎么做 |
| --- | --- |
| 切到另一张歌单，想找回刚才听的歌 | 点列表右下角的定位图标。先找当前列表和播放来源，再查当前账号的其他歌单。同步未完成会提示重试，确认都没有时才转到待播清单。未登录时可直接在待播清单里找。 |
| 只想调换接下来几首的顺序 | 在[待播清单](docs/screenshots/jay/queue.jpg?raw=true)里拖动、移除或清空，保留原歌单。重新打开播放器还能接着用上次的队列。 |
| 只想听原专辑里的录音 | 音质菜单里打开「本曲只播放原音源」。允许智能补全时，原曲不可播会尝试用歌名、歌手和时长匹配其他平台的录音。 |
| 准备换电脑 | [导出跨平台曲目和本机排序](docs/PlaylistBackups.md)，在新电脑登录对应账号后预览恢复。备份不包含音频或本地文件路径。 |

### 歌词跟着演唱走，桌面可以只留一句

- **逐字扫光和提前换行**　速度调至 20% 时，扫光用满每个字的演唱时间。有结束时间的歌词可以唱完就换行，下一句先到位，开唱再亮。翻译保留未唱部分的底色。
- **独立的桌面歌词**　主窗口可以逐字跟唱，桌面单独选「极简单行」和「整句」。锁定后将鼠标停在歌词上约一秒，点浮现的解锁图标即可。游戏静态模式原位换句，部分独占全屏游戏可能限制显示。[六种布局与全屏说明](docs/Gallery.md#桌面与游戏)
- **流光与 HDR**　背景流光、封面律动和底部律动可以分开选择。在支持 HDR 的屏幕上可尝试自适应高亮。手动档最高 3000 尼特，实际亮度取决于系统和显示器。[查看换行、扫光和 HDR 设置](docs/Gallery.md#歌词与翻译)

### 管好下载、缓存和后台占用

- **下载与播放缓存**　歌单和待播清单的歌曲行都能直接下载。播放缓存可以设容量上限，不按时间清理。清理播放缓存会保留下载文件和快照。
- **免费听歌与缓存快照**　在官方 App 用同一账号领取免费听权益，回到 Ultra 保存平台允许缓存的歌曲。已成功保存的快照仍在时，同一账号可以在本机继续听。两平台独立管理容量、提醒和自动保存。[查看适用条件](docs/FreeSnapshotCache.md)
- **按使用场景调性能**　动画刷新率与性能模式分别设置。日常用智能自适应，切到游戏时可以选游戏极省。缓存总并发与后台自动并发也能分别调节。

**[浏览全部 28 张 Windows 界面截图与操作说明 →](docs/Gallery.md)**

<sub>截图取自 12.7.11 的 Windows 播放器，在隔离环境中载入周杰伦曲目和示例歌单。左侧的自建与收藏列表为演示数据。静态截图展示扫光位置与背景颜色，无法呈现 HDR 的实际亮度。</sub>

## 更新说明

**12.7.11 · 2027 年 1 月 2 日**　[完整更新日志](CHANGELOG.md) · [所有版本](https://github.com/lusiyuan666/PureTune-Ultra/releases)

本版界面显示 **1.4.2 · U3**，Windows 安装包和自动更新使用 **12.7.11**。

- **升级后找回原资料**　修复部分 Windows 启动路径带扩展前缀时，播放器误用空数据目录的问题。标准和兼容模式均识别原目录，安装自检也会确认这一点。
- **封面和头像**　修复使用本机代理和虚拟 DNS 时，新图片加载失败、列表显示黑白占位块的问题。恢复图片加载无需关闭代理或清空缓存。
- **侧栏缩略图**　QQ 歌单可从相同地址已缓存的原图重新生成缩略图，减少重复下载。

如果曾在空白资料下新增歌单或播放记录，请先保留整个 `Data` 文件夹。修复版优先读取原资料，不自动合并两处数据。

### 12.7.10 的主要变化

- **桌面歌词**　开启后默认在游戏和其他全屏窗口中保持显示。锁定或鼠标穿透时，将鼠标停在歌词上约一秒即可看到解锁按钮。部分独占全屏游戏仍会限制桌面叠加显示。
- **歌词与播放控制**　顶栏集中管理歌词选项，喜欢、评论和桌面歌词保留独立入口。点「＋」可下载歌曲、添加到歌单或切换封面律动。移除了迷你播放窗口。
- **歌曲定位与封面**　改进跨歌单定位和封面回退，减少列表有图、播放栏或歌词页空白的情况。
- **播放稳定性**　修复切歌、拖动进度和退出时的音频资源竞争，改善输出设备切换、音效处理和队列恢复。
- **登录与本机数据**　使用 Windows 当前用户保护登录文件，兼容旧登录态迁移。加强图片、媒体请求和本地文件解析检查，修复快照和本机歌单并发写入问题。
- **安装与更新**　校验安装组件、启动路径和更新清单。新建托管恢复点不再收录登录凭据，恢复后可能需要重新登录。已有恢复点保持原样。

## 相比原版

当前 Windows 版为 **12.7.11（1.4.2 · U3）**。常用差异可以直接查看 [跨歌单定位](CloudLitePlayer/MainWindow.TrackLocator.cs)、[悬停解锁](CloudLitePlayer/DesktopLyricsWindow.Unlock.cs) 和 [播放页控件](CloudLitePlayer/MainWindow.xaml)。下方折叠表保留早期版本的逐项源码对照。

<details>
<summary>历史对照 · 原版 1.4.1 与 Ultra 12.7.5</summary>

本表对照原作者 [PureTune v1.4.1](https://github.com/i-han9/PureTune/releases/tag/v1.4.1) 与本仓库 [Ultra v12.7.5](https://github.com/lusiyuan666/PureTune-Ultra/releases/tag/v12.7.5) 的正式发布源码。两边独立编号。**两版都支持** QQ 音乐、网易云音乐、本地文件、逐字与桌面歌词、队列拖动、WASAPI 独占和应用内更新。

**新版变化**　以下为历史版本对照。自 [Ultra 12.7.8](https://github.com/lusiyuan666/PureTune-Ultra/releases/tag/v12.7.8) 起，Ultra 也支持内嵌歌词、按设备保存均衡器和响度设置，以及多歌单合并导入。

| 使用场景 | 原版 1.4.1 | Ultra 12.7.5 |
| --- | --- | --- |
| 搜索歌曲 | 在当前平台查歌曲、歌手、专辑和歌单 | 搜一次关键词，在结果页切换 QQ 与网易云，返回时保留已加载的歌曲和滚动位置 |
| 整理歌单 | QQ 与网易云各自在可编辑歌单里加歌、移除歌曲 | 支持同平台编辑，也能给歌单附加其他来源的本机记录，或创建独立的本机混合歌单 |
| 排序与备份 | 队列可拖动排序、移除单曲、确认清空，重启后保留顺序 | 除了整理队列，还可拖动歌单曲目，跨平台条目与本机顺序可[导出、预览和恢复](docs/PlaylistBackups.md) |
| 歌曲定位 | 匹配当前可见列表中首个来源和编号相同的条目，滚动到该行 | 区分队列中的重复项，必要时清除筛选或跳到待播清单，定位时避开底部播放栏 |
| 本地音乐 | 读取内嵌封面、内嵌歌词和多种编码的 LRC，支持双语及增强 LRC | 按歌曲、专辑、歌手浏览，可监听目录并导入新文件。同名 LRC 优先，也能在线匹配歌词 |
| 音源与音质 | QQ 可选臻品母带 2.0、臻品全景声、Hi-Res 等档位 | 臻品母带、臻品音质、臻品全景声分列。可自动查找另一平台的同一录音，也可单曲锁定原音源 |
| 音频输出 | 音效中心集成 10 段均衡器、3D 丽音、智能响度平衡，支持设备配置记忆 | 播放栏和歌词页都能切换独占。暂停时释放设备，继续播放时重新申请 |
| 歌词页 | 逐词高亮、翻译、罗马音、景深模糊和底部律动，可打开队列 | 可重选歌词版本、叠加全局和单曲校时，按行估算逐字进度。在封面区域看队列或评论 |
| 桌面歌词 | 多行滚动和传统单行，支持置顶与鼠标穿透 | 六种布局，桌面逐字可独立设置。游戏静态原位换句，全屏时可临时移到副屏 |
| 界面与性能 | WebView2 渲染主界面，托盘后台尝试挂起网页。提供磨砂和水晶玻璃 | 原生 WPF 界面，主页与歌词页可分别搭配。四档性能模式，可调液态玻璃和实验性 HDR 高亮 |
| 缓存与提醒 | 按平台隔离临时音频缓冲，支持清理封面和闲置缓冲 | 可批量缓存允许保存的歌曲，独立调节缓存并发。两平台分别管理免费听提醒、自动缓存和容量 |
| 升级 | 支持应用内覆盖更新，提供 ZIP 校验、镜像切换与进度显示 | 可选稳定或测试通道。安装前核对 SHA-256 与项目签名，支持保留数据升级 |

**哪些操作会改动云端？** 给同一平台的原生歌曲点喜欢，或在可编辑歌单中添加、移动、移除歌曲，会按账号权限写回平台。网易云支持排序的自建歌单可以同步原生歌曲顺序。QQ 歌单、喜欢列表的本机排序，以及跨平台记录的位置，只保存在电脑上。

<details>
<summary>查看两版源码依据与比较范围</summary>

原版 [1c57cae](https://github.com/i-han9/PureTune/tree/1c57cae36763d64dc51c20b5ae6d42dfd2c13ae4) 发布于 2026 年 12 月 29 日，Ultra [1545d65](https://github.com/lusiyuan666/PureTune-Ultra/tree/1545d65031235d2554b56c9b1c12093b832fc736) 发布于 12 月 31 日。表格按使用场景列举功能，未列出的功能可能也受支持。本次未比较两版的帧率、内存占用或听感。

| 核对项 | 原版源码 | Ultra 源码 |
| --- | --- | --- |
| 搜索与歌单 | [平台搜索](https://github.com/i-han9/PureTune/blob/v1.4.1/PureTune/Bridge/PureTuneBridge.cs#L1666-L1682) · [编辑](https://github.com/i-han9/PureTune/blob/v1.4.1/PureTune/Bridge/PureTuneBridge.cs#L1342-L1400) | [搜索切换](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.xaml.cs#L4132-L4223) · [跨平台](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.CrossPlaylists.cs) · [排序](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.RowOrdering.cs) · [写入核对](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/Services/PlaylistSongEditor.cs) |
| 定位与队列 | [当前行定位](https://github.com/i-han9/PureTune/blob/v1.4.1/web/src/App.tsx#L1077-L1090) · [队列](https://github.com/i-han9/PureTune/blob/v1.4.1/web/src/components/QueueDrawer.tsx) | [定位与筛选](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.TrackLocator.cs) · [队列编辑](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.QueueEditing.cs) |
| 曲库与歌词 | [内嵌标签](https://github.com/i-han9/PureTune/blob/v1.4.1/PureTune/Services/LocalMusicMetadataReader.cs) · [LRC](https://github.com/i-han9/PureTune/blob/v1.4.1/PureTune/Services/LrcParser.cs) · [歌词页](https://github.com/i-han9/PureTune/blob/v1.4.1/web/src/components/LyricsOverlay.tsx) | [本地曲库](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.LocalCatalog.cs) · [匹配](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.LocalLyrics.cs) · [校时](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.LyricsTiming.cs) · [评论](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.Comments.cs) |
| 桌面与游戏 | [布局和穿透](https://github.com/i-han9/PureTune/blob/v1.4.1/PureTune/DesktopLyricsWindow.xaml#L134-L150) · [桌面歌词](https://github.com/i-han9/PureTune/blob/v1.4.1/PureTune/DesktopLyricsWindow.xaml.cs) | [六种布局与动效](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/DesktopLyricsEditor.xaml.cs#L147-L272) · [游戏显隐](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/DesktopLyricsWindow.GameDisplay.cs) |
| 音质与输出 | [音质选项](https://github.com/i-han9/PureTune/blob/v1.4.1/web/src/components/SettingControls.tsx#L4-L24) · [设备设置](https://github.com/i-han9/PureTune/blob/v1.4.1/web/src/components/SettingsModal.tsx#L635-L651) | [录音匹配](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/Services/RecordingMatcher.cs) · [独占输出](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.ImmersiveQueue.cs#L146-L172) |
| 显示与后台 | [设置](https://github.com/i-han9/PureTune/blob/v1.4.1/web/src/components/SettingsModal.tsx) · [后台挂起](https://github.com/i-han9/PureTune/blob/v1.4.1/PureTune/MainWindow.xaml.cs#L661-L708) | [HDR](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.HdrSettings.cs) · [外观](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.Skins.cs) · [性能](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/Services/PerformancePolicy.cs) |
| 缓存与升级 | [缓存管理](https://github.com/i-han9/PureTune/blob/v1.4.1/web/src/components/SettingsModal.tsx#L714-L749) · [更新](https://github.com/i-han9/PureTune/blob/v1.4.1/PureTune/Services/AppUpdateService.cs) | [免费听](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.FreeListening.cs) · [缓存性能](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/MainWindow.CachePerformance.cs) · [更新清单](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/Services/UpdateFeed.cs) · [安装包校验](https://github.com/lusiyuan666/PureTune-Ultra/blob/v12.7.5/CloudLitePlayer/Services/UpdatePackage.cs) |

</details>

</details>

## 常用设置

- **想听原来那个版本**　在音质菜单勾选「本曲只播放原音源」，下次播放起生效。如果开启了「智能音源补全」，原曲不可用时播放器会按歌名、歌手和时长尝试匹配另一平台的同一录音。菜单分别显示首选和当前音质，臻品全景声目前以立体声输出。
- **想调整歌词快慢**　歌词页点「歌词选项 → 本曲校时」。所有歌都偏慢就调全局，只有一首不准就调本曲，两项相加生效。没有原始逐字时间的歌曲可以按行估算，也能直接选逐行。
- **想看 HDR 高亮**　先为当前显示器开启 Windows HDR，再打开「偏好设置 → 歌词页 → HDR 高亮」。建议从自适应开始，可在「歌词选项」中开关 HDR 高亮来对比。手动最高 3000 尼特是信号目标，实际亮度取决于系统和屏幕。
- **想减少后台开销**　日常可选智能自适应或均衡，玩游戏时可选游戏极省，追求前台流畅度可选极致性能。缓存并发可单独设置。如果缓存时影响游戏或播放，先降低总并发和后台自动并发。
- **想管理免费听和缓存**　在官方 App 用同一账号领取权益。Ultra 按平台检查原曲是否可播，只有剩余时间可靠时才显示倒计时。非会员开启自动缓存前会收到询问。会员的免费听提醒自动关闭，仍可查看和清理本机缓存。[分平台设置说明](docs/FreeSnapshotCache.md)

实际可播音源、音质和可保存范围取决于曲库、账号权限及平台返回结果。

## 升级与数据

在应用内检查更新，或下载上方的安装包，选原安装目录和「更新程序，保留数据和设置」。原位升级沿用数据目录，保留已有恢复点，跳过全库复制。更换数据位置或保留数据重装时仍会先建恢复点。v1.2.12 及更早版本请先手动覆盖安装一次。

**分享时只发送安装包。** 程序旁的 `Data` 目录可能包含登录信息、设置、队列和缓存。迁移歌单前可[导出本机记录](docs/PlaylistBackups.md)，备份不含音频和本地文件路径。

<details>
<summary>收听记录、在线匹配和文件位置</summary>

- QQ 音乐和网易云的收听同步默认开启，可分别关闭。开启后，实际收听满 15 秒时向提供音源的平台发送记录，结束时提交时长。本地音乐只记在本机。
- 本地音乐优先使用同名 LRC。开启自动在线匹配时会发送歌名和歌手，可在偏好设置中关闭。手动匹配的版本保存在本机。
- 下载文件默认保存在 `Data/Downloads`，普通播放缓存保存在 `Data/AudioCache`。播放缓存不按时间清理，手动清理时保留下载文件和快照。在「偏好设置 → 下载与缓存 → 下载与播放缓存 → 查看缓存」中可按歌曲管理。
- 调整待播队列不影响云端歌单。从本地曲库移除条目会保留原文件。

</details>

[安装与恢复](installer/RECOVERY.md) · [更新与签名](installer/UPDATES.md) · [反馈问题](https://github.com/lusiyuan666/PureTune-Ultra/issues)

## 快捷键

| 快捷键 | 功能 |
| :--- | :--- |
| `Space` | 播放或暂停 |
| `←` / `→` | 后退或前进 5 秒 |
| `Ctrl + ←` / `Ctrl + →` | 上一首或下一首 |
| `Ctrl + ↑` / `Ctrl + ↓` | 调节音量 |
| `F11` / `Esc` | 在歌词页切换全屏 / 退出全屏 |


## 从源码构建

在 Windows 10 1809 及以上或 Windows 11（x64）安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，然后在 PowerShell 中运行以下命令。

```powershell
git clone --branch PureTune-Ultra https://github.com/lusiyuan666/PureTune-Ultra.git
cd PureTune-Ultra
dotnet run --project CloudLitePlayer/CloudLitePlayer.csproj -c Release
```

需要生成单文件 EXE 时，请参阅[便携版构建说明](Launcher/README.md)或 [Windows 安装包构建说明](installer/README.md)。[测试清单](installer/TESTS.md)列出了安装、回滚和播放回归检查。

## 使用说明与致谢

- 本项目是独立维护的社区分支，供学习交流和非商业使用。请使用本人账号，遵守[QQ 音乐用户许可协议](https://y.qq.com/i/user_terms.html)及相应平台对第三方使用、播放和保存的授权要求。音乐、歌词、封面及商标归各自权利人所有。
- 感谢 [i-han9](https://github.com/i-han9/PureTune) 开源原作，感谢 [ShenFengDev](https://github.com/ShenFengDev/PureTune) 和社区贡献者提供本地音乐、任务栏与兼容性改进。详见[历史版本对比与验证记录（2026-12-13）](docs/版本对比与验证-20261213.md)。
- 请参阅[原作声明](https://github.com/i-han9/PureTune/blob/v1.4.1/README.md#L156-L194)和 [LICENSE](LICENSE)。QRC 适配代码参考 [Jixun Wu 的 qrc](https://github.com/jixunmoe-go/qrc)，见 [LICENSE.qrc](LICENSE.qrc)。HDR 组件许可见 [LICENSE.hdr](LICENSE.hdr)。BASS 系列原生库遵循 [Un4seen 的独立许可](https://www.un4seen.com/bass.html)。
