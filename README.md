# PureTune Ultra

> Windows 原生桌面音乐播放器 · .NET 10 WPF · BASS · **源码 v1.2.13**
>
> 原作 [i-han9 / PureTune](https://github.com/i-han9/PureTune)　·　Ultra 维护 [@lusiyuan666](https://github.com/lusiyuan666)

PureTune Ultra 支持 **QQ 音乐、网易云音乐和本地音乐**。在歌词页按 `F11` 进入全屏，打开待播清单时，封面会缩到左上方，右侧歌词继续跟唱。

[**下载 Windows x64 安装包**](https://github.com/lusiyuan666/PureTune-Ultra/releases/latest) · [相对原版的改动](#相比原版) · [问题修复](#问题修复) · [从源码构建](#从源码构建) · [完整更新日志](CHANGELOG.md)

---

## 界面预览

### 主页 · 每日推荐与悬浮播放栏

![PureTune Ultra 主页，左上角为 PureTune ULTRA 标识，左侧为导航栏，底部为悬浮播放栏](docs/screenshots/ultra-home.png)

### 沉浸歌词 · 逐字高亮

![播放五月天《少年他的奇幻漂流》，左侧为《自传》专辑封面，右侧歌词随演唱逐字高亮](docs/screenshots/ultra-lyrics.png)

---

## 相比原版

以下改动以 [PureTune v1.1.0（f417a86）](https://github.com/i-han9/PureTune/tree/f417a86e6b09d7d5941a9b64bdce5054c241f0a8) 为基准。

- **沉浸歌词**　按逐字时间从左到右高亮，唱到的字轻轻上浮，再缓慢回落。自动跟唱时突出当前句，手动滚动时所有歌词恢复清晰。
- **歌词设置**　译文和音译可以同时显示。字号和模糊强度可调，单曲和全局校时每次可调 0.1 秒。只有逐行时间时，可选择估算高亮进度。
- **待播清单**　主页和歌词页都能指定下一首、插歌、拖动排序、移除、清空和定位当前歌曲。编辑队列不会改动云端歌单。
- **歌单管理**　支持新建歌单、添加、移动和移除歌曲。网易云普通自建歌单还可拖动排序并同步到云端。
- **本地音乐**　按歌曲、专辑或歌手浏览，记住上次的分类。支持内嵌封面和同名 LRC，也可以自动匹配在线歌词或手动选择版本。
- **批量操作**　在原列表勾选歌曲，从底部操作栏加入待播清单、整理歌单或移出本地曲库。移出曲库会保留原文件。
- **音频输出**　支持 WASAPI 独占输出，暂停时释放设备，续播时重新申请。
- **界面与安装**　侧栏选中项使用透明玻璃高光，列表和播放控件采用缓动过渡。标准版和兼容版共用一个启动器，支持覆盖升级并保留数据。
- **版本与更新**　在偏好设置顶部手动检查更新，或开启每天一次的启动检查。可选稳定版与测试版，也可在独立窗口查看更新内容、稍后再看或跳过该版本。

从 v1.2.13 起，在更新窗口点击「立即更新」即可自动下载、验签、保留数据安装并重启。v1.2.12 及更早版本请先从 [Releases](https://github.com/lusiyuan666/PureTune-Ultra/releases/latest) 下载一次 EXE，在原目录覆盖安装。[更新与签名说明](installer/UPDATES.md)

## 问题修复

| 原来的问题 | 现在的表现 |
| :--- | :--- |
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
| 部分 QQ 音乐曲目误判 Hi-Res，部分电脑无法播放 FLAC | 修正音质判断和解码库加载。实际音质仍取决于曲库与账号权限 |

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

> **升级与分享**　登录信息、设置、队列和缓存默认保存在程序旁的 `Data` 文件夹。升级请保留它，分享时请只发送程序或安装包。

## 使用说明与致谢

- 本项目是独立维护的社区分支，供学习交流和非商业使用。请使用本人账号及已有播放权限，音乐、歌词、封面及商标归各自权利人所有。
- 感谢 [i-han9](https://github.com/i-han9/PureTune) 开源原作，感谢 [ShenFengDev](https://github.com/ShenFengDev/PureTune) 和社区贡献者提供本地音乐、任务栏与兼容性改进。详见[版本对比与验证记录](docs/版本对比与验证-20261213.md)。
- 请参阅[原作声明](https://github.com/i-han9/PureTune/blob/f417a86e6b09d7d5941a9b64bdce5054c241f0a8/README.md)和 [LICENSE](LICENSE)。QRC 适配代码参考 [Jixun Wu 的 qrc](https://github.com/jixunmoe-go/qrc)，见 [LICENSE.qrc](LICENSE.qrc)。BASS 系列原生库遵循 [Un4seen 的独立许可](https://www.un4seen.com/bass.html)。
