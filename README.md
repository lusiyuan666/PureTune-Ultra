# PureTune Ultra

把 QQ 音乐、网易云音乐和本地文件排在同一个队列里听。你可以把几张歌单合并到本机，让歌词跟着歌声逐字展开，也可以把歌词留在桌面上，只看正在唱的那一句。

[**下载 12.7.11 正式版 · Windows x64**](https://github.com/lusiyuan666/PureTune-Ultra/releases/download/v12.7.11/PureTune-12.7.11-Setup-x64.exe)　·　[发布说明与校验文件](https://github.com/lusiyuan666/PureTune-Ultra/releases/tag/v12.7.11)　·　[实机截图](docs/Gallery.md)　·　[升级与数据](#升级与数据)　·　[相比原版](#相比原版)

基于 [i-han9 的 PureTune](https://github.com/i-han9/PureTune) 独立开发，由 [@lusiyuan666](https://github.com/lusiyuan666) 维护。适用于 Windows 10 1809 及以上版本和 Windows 11。

[![PureTune Ultra 歌词页，左侧为专辑与播放控制，右侧为歌词](docs/screenshots/win-now.png)](docs/Gallery.md#歌词与翻译)

《三国恋》 · Tank 吕建忠　｜　[沉浸阅读](docs/Gallery.md#沉浸阅读)　·　[浏览 25 张实机截图和操作说明](docs/Gallery.md)

## 这版可以这样用

| 想做什么 | 从哪里开始 |
| --- | --- |
| 找回正在听的歌 | 在歌单页点「定位当前播放歌曲」。即使已经切到另一张歌单，也会优先回到这首歌所在的位置。 |
| 下载当前歌曲 | 在歌词页点播放键右侧的「＋」→「下载歌曲」。也可将鼠标移到歌单或待播清单中的歌曲上，点下载图标。可用音质和下载权限取决于音源。 |
| 解锁桌面歌词 | 主窗口收起后，将鼠标停在锁定的歌词上约一秒，点击浮现的解锁图标即可。 |
| 换歌时少调几次音量 | 在「偏好设置 → 播放与音质 → 音效与均衡器」打开智能响度平衡。十段 EQ 支持预设和自定义，每段可调 ±12 dB。 |
| 把几张歌单合成一张 | 进入本机歌单，点「合并导入」。选好来源后预览新增和重复数量，再确认导入。 |
| 给本地歌曲配上歌词 | 将同名 LRC 放在歌曲旁边，或放入 Lyrics、lrc 子目录。也能读取内嵌歌词，支持双语与逐字显示。 |
| 工作或游戏时看歌词 | 在播放栏打开桌面歌词。六种桌面布局可单独设置，游戏静态模式支持原位换句。 |

## 界面预览

[从主页找歌](docs/Gallery.md#从主页到专辑) · [跨歌单定位](docs/Gallery.md#歌单与定位) · [歌词与翻译](docs/Gallery.md#歌词与翻译) · [桌面与游戏](docs/Gallery.md#桌面与游戏) · [音质与均衡器](docs/Gallery.md#音质与均衡器) · [外观与性能](docs/Gallery.md#外观与性能) · [下载与缓存](docs/Gallery.md#下载与缓存)

### 从一首歌逛到整张专辑

在主页「新歌速递」里可以直接播放，也可以点歌手名看最新发行和歌曲排行。比如打开周杰伦的主页，往下翻到「代表专辑」，点开《最伟大的作品》。想继续翻下一张时，点左上角返回，之前浏览的那一排专辑还在原处。

| 主页 · 新歌速递 | 歌手 · 最新发行与歌曲排行 |
| --- | --- |
| ![新歌速递与悬浮播放栏](docs/screenshots/win-home.png) | ![周杰伦主页](docs/screenshots/win-artist.png) |

[![周杰伦的代表专辑，点击查看从歌手页进入专辑的步骤](docs/screenshots/win-albums.png)](docs/Gallery.md#从主页到专辑)

### 把不同平台的歌排在一起

![歌单工具栏，右侧可筛选本机附加的跨平台曲目](docs/screenshots/win-list-tools.png)

图里「仅看跨平台 · 3」表示这张歌单有 **3 首本机附加歌曲**。点一下就能单独查看它们。比如在 QQ 音乐歌单中加入网易云的歌，Ultra 会把它放进播放顺序，原平台的歌单内容保持不变。

- **整理几张旧歌单**　新建本机歌单，点「合并导入」，选择多个来源，先预览新增和重复数量再确认。换电脑前可以[导出跨平台曲目和本机排序](docs/PlaylistBackups.md)。
- **只调整接下来听什么**　打开待播清单，拖动曲目或移除不想听的歌。队列和原歌单的顺序可以各自保留。
- **找回正在听的歌**　点列表右下角的定位图标。当前列表里有歌就清除遮住它的筛选并滚到那一行。换过歌单时，先找播放来源，再找当前账号下的其他歌单。已登录时，确认都没找到才打开待播清单。同步未完成会提示重试。

### 播放栏与沉浸歌词

![播放栏，封面进入歌词页，最右侧打开待播清单](docs/screenshots/win-transport.png)

点击播放栏封面，按 `F11` 切换全屏。进度条下方依次是独占输出、音质、评论和桌面歌词。「喜欢」紧挨下一首，点一次就能收藏。

| 歌词页左上角 · 歌词选项 | 播放键右侧 · ＋ |
| --- | --- |
| ![歌词选项，包括本曲校时与匹配歌词](docs/screenshots/win-options.png) | ![添加到歌单、下载歌曲、封面律动](docs/screenshots/win-actions.png) |
| 切换逐字或逐行，调整字号。版本不对就点「匹配歌词」，播放位置保持不变。 | 把歌加到歌单、选择下载或打开封面律动。评论和桌面歌词仍可一键打开。 |

### 歌词怎么唱，桌面怎么放

主歌词和桌面歌词可以分开调。想在主屏跟唱、在桌面只看一句，可以给主歌词选「仅真实逐字」，在桌面选「极简单行」，再把「逐字时机」设为「整句」。

| 主歌词 · 换行与扫光 | 桌面歌词 · 六种布局 |
| --- | --- |
| ![逐字扫光速度设为 20%，上句唱完就换行](docs/screenshots/win-sweep.png) | ![桌面布局、对齐与长句处理](docs/screenshots/win-desktop.png) |

**20% 均速扫光** 会用满每个字的演唱时长。若上一句有结束时间，可以在唱完后先把下一句移到中间，等开唱再亮。翻译和待唱的字保留底色。[查看桌面动效与 HDR 峰值设置](docs/Gallery.md#桌面与游戏)

### 给耳机和音箱分别调音

在「偏好设置 → 播放与音质 → 音效与均衡器」先看上方的当前输出。跟随系统默认会单独保存一组，指定耳机和音箱后也能各存一组。换专辑时音量落差大，可以先开智能响度平衡。想微调音色，再选预设或拖动滑杆。

![智能响度平衡、空间音效与十段均衡器，截图中音效已旁路](docs/screenshots/win-eq.png)

### 让界面配合你的桌面

| 我的搭配 | 液态玻璃 |
| --- | --- |
| ![选择预设或保存、导出自己的外观搭配](docs/screenshots/win-skins.png) | ![玻璃透明度、模糊强度、边缘高光和染色](docs/screenshots/win-glass.png) |

想保留自己调好的字体和侧栏，只换颜色，可以点「只改主页配色」。想在另一台电脑用同一套外观，可以导出搭配，分享文件不包含本机图片或路径。

**[打开完整图集 · 25 张 Windows 实机截图](docs/Gallery.md)**　继续查看专辑曲目、音质回退、桌面逐字、性能模式、快照和歌单备份。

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

### 游戏里怎么看歌词

先在播放栏打开桌面歌词，再进入「偏好设置 → 桌面歌词」。只想看一句，可以选「极简单行」。希望玩游戏时减少动画，可以选「游戏静态」，歌词会原位换句，暂停逐字、滚动和桌面 HDR。

![桌面歌词的全屏显示与自动隐藏选项](docs/screenshots/win-game.png)

> **全屏时看不到歌词？** 请先确认播放栏的桌面歌词已打开。进入全屏时会自动置顶并穿透鼠标，切出后恢复。部分独占全屏游戏会绕过桌面合成，单屏建议改用无边框全屏，双屏可开启「全屏时临时将歌词移到另一块屏幕」。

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
