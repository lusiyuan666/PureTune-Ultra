# PureTune Ultra

> Windows 原生桌面音乐播放器 · .NET 10 WPF · BASS · **12.7.5 正式版**
>
> 原作 [i-han9 / PureTune](https://github.com/i-han9/PureTune)　·　Ultra 维护 [@lusiyuan666](https://github.com/lusiyuan666)

把 **QQ 音乐、网易云音乐和本地文件** 放进同一张歌单，按喜欢的顺序连着听。跨平台添加的歌曲只留在这台电脑上，原平台的歌单不会因此改变。

[**下载 Windows x64 正式版**](https://github.com/lusiyuan666/PureTune-Ultra/releases/tag/v12.7.5) · [界面预览](#界面预览) · [相比原版](#相比原版) · [更新说明](#更新说明) · [问题修复](#问题修复) · [从源码构建](#从源码构建)

## 界面预览

播放界面取自 v1.2.59，示例歌曲为周杰伦《七里香》。[自动缓存提醒与会员设置](#更新说明)取自 v1.2.60。账号、歌单、评论和缓存状态均为演示数据。点击图片可查看高清原图。

<a href="docs/screenshots/ultra-home.png?raw=true"><img src="docs/screenshots/preview/home.jpg" alt="首页每日推荐、精选歌单和正在播放周杰伦《七里香》的悬浮播放栏" width="100%"></a>

### 沉浸歌词

按 `F11` 进入全屏。左侧封面可以切换成待播清单或歌曲评论，右侧歌词继续跟唱。点击封面可切换到[专注封面模式](docs/screenshots/cover-focus.jpg)。

<table>
  <tr>
    <td width="66%" align="center" valign="middle">
      <a href="docs/screenshots/ultra-lyrics.png?raw=true"><img src="docs/screenshots/preview/lyrics.jpg" alt="《七里香》沉浸歌词，左侧封面和播放控制，右侧逐字高亮" width="100%"></a>
    </td>
    <td width="34%" align="center" valign="middle">
      <a href="docs/screenshots/ultra-queue.jpg?raw=true"><img src="docs/screenshots/preview/queue.jpg" alt="待播清单在封面位置展开，右侧仍显示当前歌词" width="100%"></a><br>
      <a href="docs/screenshots/ultra-comments.jpg?raw=true"><img src="docs/screenshots/preview/comments.jpg" alt="歌词页的歌曲评论，支持切换热门和最新" width="100%"></a>
    </td>
  </tr>
</table>

### 找歌、整理与个性化

<table>
  <tr>
    <td width="50%" valign="top">
      <a href="docs/screenshots/ultra-playlist.jpg?raw=true"><img src="docs/screenshots/preview/playlist.jpg" alt="QQ 音乐歌单中带有网易云和本地标识的歌曲，以及仅看跨平台筛选按钮" width="100%"></a><br>
      <strong>混合歌单</strong>　一键筛选本机附加的歌曲
    </td>
    <td width="50%" valign="top">
      <a href="docs/screenshots/ultra-search.jpg?raw=true"><img src="docs/screenshots/preview/search.jpg" alt="搜索周杰伦，在 QQ 音乐和网易云音乐之间切换结果" width="100%"></a><br>
      <strong>双平台搜索</strong>　同一个关键词，分开看两边的结果
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <a href="docs/screenshots/ultra-albums.jpg?raw=true"><img src="docs/screenshots/preview/albums.jpg" alt="深色模式下的本地音乐专辑墙，顶部可切换歌曲、专辑或歌手" width="100%"></a><br>
      <strong>本地曲库</strong>　按专辑封面找歌
    </td>
    <td width="50%" valign="top">
      <a href="docs/screenshots/ultra-quality.jpg?raw=true"><img src="docs/screenshots/preview/quality.jpg" alt="QQ 音质菜单，臻品母带、臻品音质和全景声可分别选择" width="100%"></a><br>
      <strong>音质选择</strong>　臻品母带、臻品音质和全景声可分别选择
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <a href="docs/screenshots/ultra-glass.jpg?raw=true"><img src="docs/screenshots/preview/glass.jpg" alt="液态玻璃预览与透明度、模糊强度、边缘高光调节" width="100%"></a><br>
      <strong>液态玻璃</strong>　预览透明度、模糊和边缘高光
    </td>
    <td width="50%" valign="top">
      <a href="docs/screenshots/ultra-settings.jpg?raw=true"><img src="docs/screenshots/preview/settings.jpg" alt="四种性能模式及智能自适应的游戏识别选项" width="100%"></a><br>
      <strong>性能模式</strong>　为指定游戏自动切换模式
    </td>
  </tr>
</table>

### 下载与缓存

在「偏好设置 → 下载与缓存」点 **查看缓存**，选一首歌即可从这里开始播放。「普通缓存」显示这类文件的数量和占用，「全部离线歌曲」还包括当前账号的快照，按歌曲去重。缓存速度可以单独调节，不用改变界面动画设置。

<table>
  <tr>
    <td width="58%" align="center" valign="top">
      <a href="docs/screenshots/ultra-offline.jpg?raw=true"><img src="docs/screenshots/preview/offline.jpg" alt="离线列表中靠左排列的歌名和歌手以及靠右对齐的时长" width="100%"></a>
      <strong>离线列表</strong>　从单曲开始，或播放全部
    </td>
    <td width="42%" align="center" valign="top">
      <a href="docs/screenshots/ultra-cache.jpg?raw=true"><img src="docs/screenshots/preview/cache.jpg" alt="缓存性能的三个并发上限以及选择 32 并发时的确认提示" width="100%"></a>
      <strong>缓存性能</strong>　默认自适应，高并发需确认
    </td>
  </tr>
</table>

## 相比原版

下表保留两版对照时的源码链接，比较的是[原作 PureTune v1.2.4](https://github.com/i-han9/PureTune/releases/tag/v1.2.4) 和 [PureTune Ultra v1.2.59](https://github.com/lusiyuan666/PureTune-Ultra/releases/tag/v1.2.59)。

两版都支持双平台登录、本地音乐、逐字歌词、桌面歌词、设备切换和一键更新。原作 v1.2.4 还改进了歌词滚动和多屏节能，增加了高透水晶玻璃和 QQ 私人雷达心动模式。

### 一张歌单里听三个来源

以图中的 **「夏天的风」** 为例，QQ 音乐歌单有 10 首歌。在 Ultra 里再加 3 首网易云歌曲和 1 首本地歌曲，就能连续播放 14 首。点「仅看跨平台」可以单独找出这 4 首，回到 QQ 音乐仍是原来的 10 首。

| 使用场景 | 原版 v1.2.4 | Ultra v1.2.59 |
| :--- | :--- | :--- |
| 双平台搜索 | 在当前平台搜索歌曲和歌手 | 输入一次关键词，在结果页切换 QQ 和网易云。切回来时保留已加载的结果和滚动位置。 |
| 跨平台添加 | 在歌曲所属平台的个人歌单间添加、移动和移除 | 可把 QQ 的歌放进网易云个人歌单，反过来也可以。本地文件也能加入，附加项带来源图标，只在本机保存。 |
| 独立建单 | 可新建平台歌单，也能整理待播清单 | 还可以建立不绑定平台的「本机歌单」，混排三个来源，单独导入、导出。移除本地歌曲只删除引用。 |
| 拖动排序 | 可以拖动调整待播队列 | 网易云可编辑的普通自建歌单只同步原生歌曲的顺序。QQ 歌单、喜欢列表的排序以及跨平台曲目的位置只存本机。 |
| 备份与恢复 | 登录后可从平台重新加载个人歌单 | [导出跨平台曲目与本机排序](docs/PlaylistBackups.md)，只有排序的歌单也能备份。导入时核对账号、预览冲突，确认后只补缺项，不写云端。 |
| 本地曲库 | 导入文件和文件夹，读取标签、内嵌封面和同名 LRC | 可按歌曲、专辑、歌手浏览，记住上次分类。还能监听指定文件夹，自动导入新增歌曲。 |
| 最近播放 | 本机保留最近 100 首 | 保留本机 100 首，还能切到「云端全部」看当前平台返回的记录。两家平台的收听同步可分别开关。 |

**哪些操作会同步？** 给平台歌曲点喜欢，或在同平台歌单中添加、移除、移动原生歌曲，仍会按账号权限修改云端。「恢复官方歌单顺序」只把平台顺序读回本机，保留跨平台歌曲。备份不含音频和本地文件路径，换电脑后需要重新添加本地文件。

### 播放与歌词

| 使用场景 | 原版 v1.2.4 | Ultra v1.2.59 |
| :--- | :--- | :--- |
| 原曲播不了 | 根据当前平台能提供的音质回退 | 可开启「智能音源补全」，按歌名、歌手、时长等在另一平台匹配同一录音。也可为单曲锁定原音源，歌单保持原样。 |
| QQ 音质 | 可选臻品母带、臻品全景声、SQ 等档位，显示实际音质 | 单独列出「臻品音质」，与臻品母带、臻品全景声分别可选。菜单同时标明首选和实际播放档位。全景声音源目前混合为立体声输出。 |
| 音频输出 | 可在播放中切换输出设备 | 在播放栏和歌词页直接控制 WASAPI 独占。暂停时释放设备，继续播放时重新申请，悬停可看输出格式。 |
| 歌词版本不对 | 可校时，支持逐字高亮、译文和音译 | 点「匹配歌词」从两家平台重选，按歌曲记住选择，音频和进度不变。缺少逐字时间时可按行估算。 |
| 跳到副歌 | 可点击网易云的副歌标记 | QQ 歌曲也可参考另一平台的同一录音，或根据重复歌词估算。标记会区分「同录音参考」与「歌词估算」。 |
| 边听边看 | 沉浸页可在封面与播放列表间切换 | 还能在封面位置打开热门、最新评论，右侧继续跟唱。主页播放栏也有评论入口。 |
| 下载与离线 | 提供播放所需的临时音频缓冲 | 支持下载或缓存允许保存的歌曲，歌单和待播清单都能批量缓存，在「下载与缓存」里集中查看、播放和清理。 |
| 双平台免费听 | 识别会员身份及平台返回的试听限制 | QQ 音乐与网易云分别检测原曲播放权限，可按平台选择提醒范围，独立管理缓存与空间上限。 |

### 外观、性能与更新

| 使用场景 | 原版 v1.2.4 | Ultra v1.2.59 |
| :--- | :--- | :--- |
| 自定义皮肤 | 6 套预设、三档玻璃、透明度调节和高透水晶开关 | 主页与歌词页可分别选深浅、背景与动效。可调整歌词高亮、玻璃模糊和边缘高光，预览后保存或导出搭配。 |
| 字体与导航 | 支持高分屏适配、歌词字号调节和收起侧栏 | 可选内置思源黑体、系统字体，或导入 TTF、OTF、TTC。侧栏常用入口可逐个显示或隐藏。 |
| 游戏与后台 | 支持刷新率上限、全屏检测和托盘节能 | 可选极致性能、智能自适应、均衡、游戏极省。智能自适应支持指定游戏程序，也能设置退出游戏后是否恢复。 |
| 应用内更新 | 从 GitHub 检查新版本并下载更新，支持镜像 | 稳定版、测试版可选，支持跳过版本、断点续传、SHA-256 和项目签名校验。应用内更新后能记住播放或暂停状态。 |

实际音质、跨平台匹配、云端记录和可保存范围取决于歌曲、账号权益及平台返回结果。以上对照依据两版公开源码和发布说明，未进行同机性能或音质测试。

<details>
<summary>查看两个版本的源码依据</summary>

链接固定到这次对照的版本。原作保留了 WASAPI 独占相关代码，在 v1.2.4 的主窗口和播放引擎中未找到对应的开关调用。上表按用户可操作的功能区分。

| 范围 | 原作 v1.2.4 | Ultra v1.2.59 |
| :--- | :--- | :--- |
| 检索与补全 | [当前平台搜索](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.xaml.cs#L4844-L4886) | [结果切换](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.xaml.cs) · [跨平台候选](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.xaml.cs) · [录音匹配](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/Services/RecordingMatcher.cs) |
| 歌单与顺序 | [歌单编辑](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.PlaylistEditing.cs#L15-L65) · [队列拖动](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.RowOrdering.cs#L175-L194) | [跨平台曲目](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.CrossPlaylists.cs) · [同步条件](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.RowOrdering.cs) · [本机歌单](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.DeviceLists.cs) |
| 本地与备份 | [本地音乐](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/Services/LocalMusicService.cs) | [曲库分类](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.LocalCatalog.cs) · [文件夹监听](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.LibraryTools.cs) · [恢复时核对](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/Services/CrossPlaylistBackup.cs) |
| 最近播放 | [本机记录](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.xaml.cs#L2948-L3001) · [网易云收听](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.xaml.cs#L11764-L11805) | [云端记录](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.Recent.cs) · [分平台同步](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.Listening.cs) |
| 歌词与评论 | [封面与队列](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.ImmersiveQueue.cs) · [副歌](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.xaml.cs#L7105-L7130) | [匹配歌词](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.LocalLyrics.cs) · [副歌参考](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.xaml.cs) · [评论面板](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.Comments.cs) |
| 音质与输出 | [音质菜单](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.xaml.cs#L8423-L8460) · [设备切换](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/Services/BassGaplessEngine.cs#L290-L332) · [独占相关代码](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/Services/BassOutput.cs) | [音质状态](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.xaml.cs) · [独占开关](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.ImmersiveQueue.cs) · [暂停释放](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/Services/BassGaplessEngine.cs) |
| 外观与性能 | [玻璃设置](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.xaml#L4281-L4348) · [全屏判断](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/MainWindow.xaml.cs#L9229-L9298) | [搭配管理](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.Appearance.cs) · [字体](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.Fonts.cs) · [模式切换](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.Performance.cs) |
| 双平台免费听 | [试听判断](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/Services/NeteaseApiClient.cs#L2147-L2156) | [生效提示](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.FreeListening.cs) · [开关与倒计时](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.xaml) |
| 离线与升级 | [缓冲说明](https://github.com/i-han9/PureTune/blob/v1.2.4/README.md#L60-L62) · [更新服务](https://github.com/i-han9/PureTune/blob/v1.2.4/CloudLitePlayer/Services/AppUpdateService.cs) | [批量缓存](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/MainWindow.OfflineCache.cs) · [通道](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/Services/UpdateFeed.cs) · [安装包校验](https://github.com/lusiyuan666/PureTune-Ultra/blob/v1.2.59/CloudLitePlayer/Services/UpdatePackage.cs) |

</details>

## 更新说明

**12.7.5 正式版**　游戏桌面歌词、当前歌曲定位、网易云加歌及逐字换行

- **游戏里的桌面歌词**　改善全屏游戏识别和切回游戏后的置顶与鼠标穿透，支持《永劫无间》。普通布局可在设置中开启「游戏中显示桌面歌词」。升级保留原先的隐藏偏好。「游戏静态」自动尝试显示，双屏可临时移到副屏。
- **定位正在播放的歌曲**　按播放来源、队列位置和重复次数找回当前行。当前歌单被筛选时可清除筛选，歌曲不在当前列表时转到待播队列。避免定位后被底部播放栏挡住。
- **网易云歌单**　修复搜索页添加歌曲时，歌单内其他歌曲详情缺失导致核对失败的问题。添加后按曲目编号核对，网络延迟只重查结果，避免重复提交。移动歌曲时先确认目标歌单已收到歌曲。
- **歌词换行**　进出焦点时逐渐改变模糊程度。已唱过的行、待唱行和当前行未刷亮的字使用一致的背景取色与亮度，调整 HDR 高光与字形的同步。

部分独占全屏会绕过桌面合成，可能遮住歌词。单屏遇到这种情况请在游戏中选无边框全屏，双屏可在桌面歌词「显隐」中选择临时移屏。

[下载 Windows x64 安装包](https://github.com/lusiyuan666/PureTune-Ultra/releases/download/v12.7.5/PureTune-12.7.5-Setup-x64.exe)　可在原安装目录保留数据与配置升级。

**12.7.4 正式版**　改善 4K 全屏流畅度、HDR 歌词同步、系统封面和登录恢复

- **4K 全屏流畅度**　主屏像素量达到 4K 或启动缩放达到 150% 时优先使用标准窗口。显示器唤醒后仍在软件渲染时，重新激活或切换全屏会复查显示状态。保留流光、玻璃和歌词动画参数。

- **歌词高光**　逐行换句和逐字上浮时，普通字形与高光共用位置和缩放。减少短暂卡顿、回拖或遮挡恢复后的错位与重影。
- **系统封面**　Windows 媒体控件使用最长边 400 像素的封面，任务栏保持 200 像素。保留原图比例，不放大小图。
- **登录恢复**　修复 QQ 扫码切换账号时旧资料回写的问题，改善 QQ 音乐和网易云音乐在弱网恢复后的状态检查。

[下载 Windows x64 安装包](https://github.com/lusiyuan666/PureTune-Ultra/releases/download/v12.7.4/PureTune-12.7.4-Setup-x64.exe)　旧版用户可在播放器内检查更新，也可选择原安装目录并保留数据与配置。

**12.7.2 正式版**　自适应 HDR、歌词笔画与背景亮度

在 Windows 开启 HDR 后，到「偏好设置 → HDR 高亮（实验性）」选择「自适应」。按住歌词页的 HDR 按钮可对比普通亮度，松开恢复。

- **显示器适配**　修复部分 HDR 屏幕因驱动上报的峰值为零而无法高亮的问题。使用估算值时会在设置中注明。切回 SDR 屏幕后恢复普通亮度。
- **文字与封面**　主歌词和桌面歌词减少笔画边缘过亮，保留原有字重。根据封面亮部面积调节增益，避免白底封面整片过亮。
- **独立调光**　背景亮度支持 50% 至 150%，可随时还原到 100%。保留原有歌词和封面设置，手动档位指定的是输出信号，屏幕实际亮度取决于系统和显示器。

**12.7.1 正式版**　修复队列续播、云盘翻页和账号切换

- **待播清单**　同一首歌出现多次时，按选中的那一行续播、高亮和定位。清空队列后再启动，不再从旧记录恢复歌曲。
- **音乐云盘**　加载下一页时保留滚动位置和筛选结果。网易云同一首歌在云盘和普通歌单中的红心同步更新。
- **账号状态**　QQ 音乐切号后丢弃旧账号迟到的资料和歌单响应。网易云返回的资料暂不完整时，保留当前登录状态。
- **播放缓冲**　切歌取消、解码失败或会话失效时及时回收临时文件，保留其他播放条目仍在使用的文件。

**12.7 正式版**　桌面歌词、HDR 高亮与列表流畅性

- **桌面歌词**　左键点击播放栏的字幕图标即可开关，右键打开设置。极简单行在原位换句，逐字效果可以独立选择。锁定后鼠标穿透，可在偏好设置或托盘中解锁。
- **游戏静态**　只在换句时更新文字，长句缩小显示，暂停动画、逐字和桌面 HDR。无边框全屏游戏可临时置顶，独占全屏游戏可能无法显示。
- **歌单与搜索**　减少长歌单切换时的重复布局，修复快速反向滚动偶尔出现的空白。切换搜索平台时分别恢复浏览位置。
- **全屏歌词**　减少进入歌词页、切换全屏及后台运行时的重复绘制。HDR 高光随歌词入场，改善高亮文字边缘显粗的问题。支持自动亮度和 800 至 3000 尼特的多档信号，实际亮度由系统和显示器决定。

**v1.2.64**　HDR 高亮、流光与歌单滚动优化

- **歌词与封面高亮**　使用 HDR 显示器时，先在 Windows 中开启 HDR，再到「偏好设置」打开「HDR 高亮（实验性）」。当前歌词和封面亮部的亮度可以分别调整。此功能默认关闭，切回 SDR 屏幕时恢复常规显示。
- **流光与全屏歌词**　改善流光渐变和暗色背景的色带，修正进入歌词页时背景突然跳动的问题。底部波形边缘渐隐，去掉贯穿全宽的亮线。
- **歌单与歌手页**　调整歌单切换的缓动，优化高刷新率下的滚轮滚动。歌手页的代表专辑会随可用宽度排列，减少整列留白。
- **原目录升级**　歌单、设置和缓存留在原处。普通覆盖更新和同版修复跳过整库复制与旧恢复点核验，保留已有恢复点，不再自动新建完整恢复点。

升级时请选择原安装目录并保留数据与配置。需要单独备份时，请先退出播放器，再复制数据目录。

**v1.2.61 历史版本**　逐字歌词、背景律动与升级恢复

- **歌词换行**　当前行先上移，下方各行依次跟上。常规间隔约 50 毫秒，密集歌词会缩短间隔。手动拖动进度条仍快速定位。
- **逐字上浮**　有逐字时间的歌词会在高亮经过时缓缓上浮，唱过的字保持高度。支持同一时间标签中的连续汉字。
- **背景流动**　开启后根据低频和中频的强弱平滑调整漂移速度，暂停时停留。纯色背景保持静止。
- **音质菜单**　会员状态单独显示，当前播放音质和首选音质并排显示。
- **安装与恢复**　优化向导的字体、圆角和高分屏缩放。覆盖安装会先备份，自检和校验通过后通常保留最近两个完整恢复点。历史备份核对意外中断后可以重试，遇到残缺记录时保留现场。详见[备份与回滚说明](installer/RECOVERY.md)。

**v1.2.60 正式版**　自动缓存由你决定，换成会员账号也能管理缓存。

- **开启缓存**　只对当前平台的当前账号生效。普通自动缓存和自动快照可以分别在设置里调整。
- **稍后决定**　保持关闭，右上角保留「缓存提醒」。按 Esc 也可以收起卡片。
- **不开启**　记住选择，不再弹窗。仍可手动缓存单曲或列表。
- **会员登录**　免费听歌自动关闭，设置入口保留。历史账号只显示快照数量和大小，清理前需再次确认。

<table>
<tr>
<td width="55%" align="center">
<strong>首次询问</strong><br>
<img src="docs/screenshots/cache-invite.png" width="340" alt="网易云音乐自动缓存确认卡片"><br><br>
<strong>稍后决定</strong><br>
<img src="docs/screenshots/cache-badge.png" width="255" alt="窗口右上角的缓存提醒">
</td>
<td width="45%" align="center">
<a href="docs/screenshots/member-storage.png"><img src="docs/screenshots/member-storage.png" width="272" alt="会员登录后仍可清理历史缓存"></a>
</td>
</tr>
</table>

升级会保留原有缓存和容量上限。旧版默认开启的开关需要按账号重新确认。[查看完整更新日志](CHANGELOG.md)

使用同一账号在官方 App 领取免费时长后，播放器依据原曲播放权限判断是否生效。提醒范围可选仅本平台、全局或关闭。只有可靠的剩余时长才显示倒计时。[缓存设置与文件说明](docs/FreeSnapshotCache.md)

从 v1.2.13 起，在更新窗口点击「立即更新」即可自动下载、验签、保留数据安装并重启。v1.2.12 及更早版本请先从 [Releases](https://github.com/lusiyuan666/PureTune-Ultra/releases/latest) 下载一次 EXE，在原目录覆盖安装。[更新与签名说明](installer/UPDATES.md)

<details>
<summary>收听记录、歌词匹配与离线文件存放位置</summary>

- **收听记录**　QQ 音乐和网易云的同步开关默认开启。实际收听满 15 秒后向提供音源的平台发送记录，结束时提交收听时长。本地音乐只记在本机。QQ 音乐电脑版有时需要重启才能显示新顺序。
- **本地歌词**　优先读取同名 LRC。开启自动在线匹配会发送歌名和歌手，可在偏好设置中关闭。手动匹配结果按歌曲保存在本机，可以恢复。
- **队列和多选**　主页和歌词页都能指定下一首、拖动排序、移除和清空，改待播队列不会改云端歌单。在列表中多选后可批量加入队列、整理歌单或移出本地曲库，移出曲库会保留原文件。
- **离线文件**　下载文件默认在 `Data/Downloads`，普通缓存放在 `Data/AudioCache`，双平台的加密快照文件位于 `Data` 目录。普通缓存默认上限 2 GB，保留 24 小时。清理普通缓存会保留下载文件和快照。可在「偏好设置 → 下载与缓存 → 查看缓存」中查看离线歌曲。

</details>

<details>
<summary>展开近期版本变化</summary>

**v1.2.58**　本次正式版汇总了 1.2.54 之后的更新。建议先使用默认的「智能自适应」，需要手动调速时再打开「偏好设置 → 下载与缓存 → 缓存性能」。

- **缓存性能**　新增节省资源、标准、智能自适应、高速缓存和自定义。总并发、单平台和后台自动任务可以分别设置。选择 16 或 32 并发需要确认，可能增加带宽、磁盘和内存占用，也可能触发平台限流。
- **离线列表**　修复从「查看缓存」点歌后播放栏和歌词页缺少封面的问题。旧记录优先从当前账号的本地歌单补图。歌名、歌手靠左，长标题自动省略，缓存标记和时长靠右对齐。
- **双平台管理**　QQ 音乐和网易云音乐分别设置免费听提醒和空间上限。自动缓存按账号确认，会员也能查看和清理缓存。会员和身份未确认的账号不会收到对应平台的领取提醒。歌曲可用范围以平台实际返回为准。已缓存的快照有圆形勾标记，未成功时可右键查看原因。
- **重启和登录**　复用本地索引，减少重复读取。可在「账号与音源管理」开启自动保持登录，断网恢复或唤醒后重新检查账号状态。
- **安装更新**　改进覆盖安装时的数据备份和出错恢复，安装许可页增加中文说明。使用 Windows x64 安装包，在原目录选择保留数据升级。

**v1.2.53**　切歌后立即点进度条，播放器会等到选定位置再出声。快速改点时以最后一次为准。QQ 的「臻品母带」和「臻品音质」也可以分别选择了。

**v1.2.51**　修复部分网易云歌词缺少词曲作者和制作名单的问题。逐字歌词保留原来的高亮时间，署名重复时只显示一次。

**v1.2.50**　改善 1080p 等屏幕上大字边缘的锯齿，覆盖主页、歌手页、播放栏和桌面歌词等位置。使用自动字体时，桌面歌词会根据所在显示器的缩放比例选用字体，手动选择的字体保持不变。

**v1.2.49**　修复重启后第一次续播时，反复点击播放键会重复加载音源的问题。主页和歌词页增加缓冲提示，可以在等待时暂停或继续，拖动进度条也会保留最后选定的位置。慢速加载不再被误判为断流。

**v1.2.48**　修复 QQ 音乐专辑跳错平台、切换账号后部分红心和歌单未更新、取消添加后本机歌单仍带入上次选择等问题。改进部分显示器断开后的窗口恢复、设置快捷键和本地曲库刷新。

**v1.2.47**　此版引入 QQ 音乐母带优先的播放顺序，1.2.53 起也可单独选择臻品音质。菜单保留方形 Hi-Res 金标，播放栏和歌词页根据当前音源切换图标。「臻品全景声」可单独选择，当前将多声道音源混合为立体声输出。可用音质取决于曲库和账号权限。

**v1.2.46**　从播放栏打开歌词页时，封面和背景先淡入，歌词再依次跟上。切回播放器时直接定位当前句，切歌时音质图标不再短暂变成滑杆。

**v1.2.45**　底部播放栏在宽窗口并排显示歌名和歌手，小窗口自动切换为两行。长名字悬停可看全。播放栏、歌词页和音质菜单统一使用扁平矢量图标。HQ、SQ 和 HR 采用透明底、直立字母和短声波，随所在界面切换深浅色。QQ 音乐的臻品母带用方形 Hi-Res 金标，网易云的超清母带用黑胶唱片图标。旧版 QQ Hi-Res 首选会转为臻品母带，网易云有独立高解析文件的歌曲会额外显示普通 HR 选项。打开「偏好设置 → 侧栏显示」可以隐藏不常用的入口，也可一键恢复默认。

从 v1.2.31 升级的用户还可以在侧栏建立本机歌单、浏览网易云音乐云盘，在偏好设置中选择性能模式。[本机歌单与曲库管理](docs/1.2.32.md) · [本次更新详情](CHANGELOG.md)

</details>

[所有版本](https://github.com/lusiyuan666/PureTune-Ultra/releases) · [完整更新日志](CHANGELOG.md)

## 问题修复

以下为 Ultra 分支的历史修复记录。

<details>
<summary>查看播放、界面、歌单与网络修复记录</summary>

| 原来的问题 | 现在的表现 |
| :--- | :--- |
| 切进度时歌词先跳错位置，再反向滚回 | 整列歌词一起滚动，连续跳转从当前画面接续，正常播放保留逐行跟随 |
| 从歌曲中段打开歌词页，先看到别的行 | 按实际行高定位后再淡入，快速收起重开也能对齐当前句 |
| 偏好设置和皮肤页滚动卡顿 | 分组缓存卡片内容，滚轮经过调节滑杆时也能滚动页面 |
| 没有跨平台曲目时，备份会漏掉歌单的本机排序 | 即使跨平台曲目数为 0，也能导出和恢复已有排序 |
| 部分屏幕上小号文字出现彩边 | 缩放低于 150% 时使用灰阶抗锯齿，切换屏幕时随 DPI 调整 |
| Alt + Tab 只显示专辑封面 | 恢复 Windows 窗口预览，保留任务栏播放控制 |
| QQ 音乐登录失效时难以判断无法播放的原因 | 分别提示登录状态与播放权限 |
| 部分本机代理环境下网易云音乐无法播放 | 改进官方音频地址的代理连接处理 |
| 检查更新时，通道按钮背后闪白、开关上下移动 | 检查期间保持圆角背景，进度条和结果显示在同一位置 |
| 暂停后退出，重开时进度偶尔归零 | 设备释放时保留同一首歌的有效进度，手动回到开头仍会保存 |
| 收起侧栏后，菜单图标和歌单封面向上移 | 开合时图标留在原位，文字淡入淡出，歌单保留原来的滚动位置 |
| 收起歌词时，封面和歌词在主页上闪一下 | 歌词完全淡出后再释放缓存，快速开合时从当前亮度和位置继续过渡 |
| 侧栏开合时播放栏变成纯色，展开后偶有窄栏残影 | 高强度玻璃模式下，播放栏按当前位置实时取景，侧栏裁剪跟随宽度变化 |
| 微信截图结束后窗口变黑，移动鼠标才恢复 | 截图遮挡期间保留界面、封面和歌词，最小化或收进托盘时才释放这些资源 |
| 退出重开又切回网易云音乐 | 记住上次选中的音源 |
| 随机播放预加载和实际切歌不一致 | 预加载和切歌使用同一顺序，上一首按播放历史回退 |
| 暂停或最小化后偶发无响应 | 移除了可能阻塞界面的强制内存整理 |
| 拖动窗口时歌词停顿，慢滚列表时跳动 | 拖动时继续跟唱，滚动时减少重复布局 |
| 待播清单缺少歌手名，歌词页封面模糊、音量条拉不满 | 补齐歌手名，优先加载高清封面，修正音量条右端位置 |
| QQ 音乐实际音质与首选不一致，部分电脑无法播放 FLAC | 显示实际播放档位，臻品母带回落后可重试。修正解码库加载，实际音质取决于曲库与账号权限 |

</details>

## 快捷键

| 快捷键 | 功能 |
| :--- | :--- |
| `Space` | 播放或暂停 |
| `←` / `→` | 后退或前进 5 秒 |
| `Ctrl + ←` / `Ctrl + →` | 上一首或下一首 |
| `Ctrl + ↑` / `Ctrl + ↓` | 调节音量 |
| `F11` / `Esc` | 在歌词页切换全屏 / 退出全屏 |

---

## 从源码构建

在 Windows 10 1809 及以上或 Windows 11（x64）安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，然后在 PowerShell 中运行以下命令。

```powershell
git clone --branch PureTune-Ultra https://github.com/lusiyuan666/PureTune-Ultra.git
cd PureTune-Ultra
dotnet run --project CloudLitePlayer/CloudLitePlayer.csproj -c Release
```

需要生成单文件 EXE 时，请参阅[便携版构建说明](Launcher/README.md)或 [Windows 安装包构建说明](installer/README.md)。[测试清单](installer/TESTS.md)列出了安装、回滚和播放回归检查。

**保留数据升级**　原目录更新或同版修复时，歌单、设置和缓存留在原处，跳过全库备份和旧恢复点核验。已有恢复点继续保留。更换数据目录、保留数据重装和手动恢复仍先保护当前数据。详见[安装与恢复说明](installer/RECOVERY.md)。

> **升级与分享**　登录信息、设置、队列和缓存默认保存在程序旁的 `Data` 文件夹。升级请保留它，分享时请只发送程序或安装包。

## 使用说明与致谢

- 本项目是独立维护的社区分支，供学习交流和非商业使用。请使用本人账号，遵守[QQ 音乐用户许可协议](https://y.qq.com/i/user_terms.html)及相应平台对第三方使用、播放和保存的授权要求。音乐、歌词、封面及商标归各自权利人所有。
- 感谢 [i-han9](https://github.com/i-han9/PureTune) 开源原作，感谢 [ShenFengDev](https://github.com/ShenFengDev/PureTune) 和社区贡献者提供本地音乐、任务栏与兼容性改进。详见[历史版本对比与验证记录（2026-12-13）](docs/版本对比与验证-20261213.md)。
- 请参阅[原作声明](https://github.com/i-han9/PureTune/blob/v1.2.4/README.md#L124-L158)和 [LICENSE](LICENSE)。QRC 适配代码参考 [Jixun Wu 的 qrc](https://github.com/jixunmoe-go/qrc)，见 [LICENSE.qrc](LICENSE.qrc)。BASS 系列原生库遵循 [Un4seen 的独立许可](https://www.un4seen.com/bass.html)。
