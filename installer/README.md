# PureTune Ultra 1.2.61 · Windows x64 发行说明

**构建产物**　编译后，安装器和校验清单位于 `dist/` 目录。用户手动安装只需下载 EXE。发布应用内更新时另需生成和上传[签名文件](UPDATES.md)。可用 `SHA256SUMS.txt` 校验，请勿分享包含登录信息的 `Data` 文件夹。

## 构建

在仓库根目录使用 Windows PowerShell 5.1 或 PowerShell 7。开发机需要 .NET SDK 10、Python 3、Zig 0.13、Go 1.27.5、rsrc 0.10.2 和 Unicode NSIS 3.13。将这些编译工具放入 PATH。本次编译使用 .NET SDK 10.0.405。首次构建开发机可联网恢复 Go 和 NuGet 依赖，安装器本身离线运行。安装端无需 Go、Python、.NET SDK、Java 或另外安装 VC++ 运行库。

~~~powershell
go install github.com/akavel/rsrc@v0.10.2
.\build.ps1
.\installer\verify.ps1
~~~

打包和验收分别回收本次编译缓存。验收通过后会回收本次生成且校验一致的暂存程序，保留 dist 下的安装包和校验文件。需要重复验收或复用暂存程序时，首次验收起加 -KeepArtifacts，最后一次验收再省略。失败时保留暂存程序供排查。详见[测试输出与磁盘空间](TESTS.md#测试输出与磁盘空间)。

已有匹配版本的自包含主程序时也可以直接复用。若需设置体积上限，传入以 MiB 为单位的 MaxMB。需求中未指定数值，默认仅报告大小。

~~~powershell
.\build.ps1 -PlayerPath .\installer\build\release\PureTune.exe -MaxMB 80
~~~

只改 NSIS 外壳时，先用 build.ps1 生成完整暂存目录。单独重编外壳后校验文件必须重算。发布签名版一律使用完整构建。

~~~powershell
makensis.exe /V2 /INPUTCHARSET UTF8 .\installer\PureTune.nsi
$file=Get-Item '.\dist\PureTune-1.2.61-Setup-x64.exe'
$sha=(Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToLowerInvariant()
Set-Content -LiteralPath '.\dist\SHA256SUMS.txt' -Value "$sha  $($file.Name)" -Encoding ASCII
~~~

本机可直接运行根目录 build.ps1。忽略提交的 installer/tools.local.json 只记录本机编译工具和依赖位置，不会被打入安装器。换机时使用 PATH 即可。版本源为 [CloudLitePlayer.csproj](../CloudLitePlayer/CloudLitePlayer.csproj)，本版已同步设置版本、更新页、启动器资源和清单。构建时检查播放器版本，生成 version.nsh。安装时 transaction.go 写入 version.json，包含产品名、版本、播放器摘要、数据路径、安装时间和所选任务。

## 签名

默认构建可使用[项目发布签名](UPDATES.md)提供应用内升级。SHA-256 可核对文件是否一致，不能证明发行者身份。正式签名需要 Windows SDK 的 signtool.exe 和当前用户证书库中含私钥的代码签名证书。脚本对播放器、两个助手、NSIS 卸载器和最终安装包签名。可通过 -TimestampUrl 指定证书提供方的 RFC 3161 时间戳地址。域名和地址由签名方提供，仅构建时使用。签名之后才计算摘要。

~~~powershell
$cert=Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object HasPrivateKey | Sort-Object NotAfter -Descending | Select-Object -First 1
if(!$cert){throw 'No code signing certificate'}
.\build.ps1 -CertificateThumbprint $cert.Thumbprint
Get-AuthenticodeSignature '.\dist\PureTune-1.2.61-Setup-x64.exe'
~~~

需要自签测试时，在隔离的测试虚拟机中运行以下命令。仅在由你管理的测试环境中信任导出的公钥。脚本会验证信任链，若本机未信任测试证书会停止。别把私钥发给用户，正式分发使用受信任的代码签名证书。

~~~powershell
$cert=New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=PureTune Internal Test' -CertStoreLocation Cert:\CurrentUser\My -KeyExportPolicy NonExportable -HashAlgorithm SHA256 -NotAfter (Get-Date).AddDays(30)
Export-Certificate -Cert $cert -FilePath '.\installer\build\PureTune-Test.cer'
~~~

在隔离虚拟机中核对证书指纹，再通过当前用户证书管理器导入本次生成的测试公钥到受信任的根证书颁发机构和受信任的发布者，随后执行 **.\build.ps1 -CertificateThumbprint $cert.Thumbprint**。测试结束后按指纹移除测试信任或还原虚拟机快照。自签不会使其他电脑自动信任它。

## 目录和部署

默认从 HKCU 与 HKLM 的 64 位、32 位卸载记录寻找 InstallLocation，再读取旧版 InstallDir，最后寻找非系统盘上可写的固定 NTFS 分区及其 Program Files\PureTune，找不到时选系统 Program Files\PureTune。目录可以改，Data 随目录实时更新。选择 C 盘时选项页提示并在日志记录。默认以当前用户身份安装。需要创建受保护的 Program Files\PureTune 时，向导按需请求 UAC，仅授予发起用户修改该专用子目录的权限。静默部署应当事先准备可写路径。程序没有系统服务，也没有定时联网更新任务。

~~~powershell
$setup=(Resolve-Path '.\dist\PureTune-1.2.61-Setup-x64.exe').Path
$dir='D:\音乐 工具\PureTune'
$log='D:\音乐 工具\部署记录.log'
& $setup /S /NOLAUNCH "/DIR=$dir" "/LOG=$log" | Out-Null
$LASTEXITCODE
& $setup /VERYSILENT /UPGRADE /NOLAUNCH "/DIR=$dir" | Out-Null
& "$dir\PureTune.exe" --data-dir 'D:\试听数据\测试一'
~~~

示例中的安装包文件名和盘符请按实际环境替换。下文的原位更新行为适用于当前源码构建的安装器，已发布的 1.2.61 安装包仍会创建升级快照。运行静默命令代表部署者已审阅并接受许可。不要用命令试删自己的现用安装。

| 参数 | 行为 |
|---|---|
| /S、/VERYSILENT | 静默安装，适合和 /NOLAUNCH 一起使用 |
| /DIR="路径" | 指定独立安装子目录 |
| /DATA="路径" | 不指定时沿用原数据路径，首次安装默认使用 Data。更换数据目录时指定尚不存在的新路径，保留数据迁移前会创建恢复点。独立路径保存在 data.path |
| /UPGRADE | 覆盖安装，保留配置和数据。同版本执行修复。沿用原数据目录时不创建恢复点 |
| /CLEAN | 调用已登记的原卸载器再全新安装，默认清除该安装的数据。和 /UPGRADE 互斥，同版拒绝 |
| /KEEPDATA | 卸载时保留数据。与 /CLEAN 一起用于已有安装时，先创建恢复点再重装并恢复数据 |
| /NOLAUNCH | 完成后不启动，交互时取消默认启动勾选 |
| /NOMENU、/NODESKTOP、/AUTOSTART | 不建开始菜单、不建桌面快捷方式、开启登录后后台启动 |
| /LOG="路径" | 在已有目录中增写指定日志。为避免误建丢失的数据目录，指定目录不存在时只写内置日志。内置日志位于安装目录 Logs\install-时间戳.log |
| /allow-downgrade、--allow-downgrade | 允许明确降级，默认拒绝 |
| /ROLLBACK=事务ID /CONFIRM-RESTORE | 仅配合 /S 或 /VERYSILENT 以及 /NOLAUNCH。核对恢复点、保护当前版本并替换本机数据和程序。建议先用脚本列出可用编号 |
| uninstall.exe /S | 静默卸载，默认删除本安装拥有的数据。附加 /KEEPDATA 保留。部署脚本应等待卸载登记和卸载器文件消失再重装 |

返回值为 0 成功、2 取消、1603 失败、3010 需要重启。NSIS 卸载器会在临时目录继续执行，外层进程退出并不等于清理结束。修复时比较四段数字版本，依次读取卸载记录、version.json、PE，遇到矛盾采用较新版本以防降级。已在运行的同目录播放器需要用户同意才结束，静默安装会失败并写入日志。其他目录的 PureTune 不会被强杀。

在原目录选择“更新程序，保留数据和设置（推荐）”或同版修复。沿用原数据路径时，手动覆盖、应用内更新和[本地部署](Deploy-Local.ps1) 都会跳过曲库遍历、数据复制和历史恢复点核验。旧恢复点原样保留。

安装器检查程序完整性、数据路径和写入权限，临时保存旧程序及安装登记，启动自检通过后清理临时文件。旧版未完成的事务仍按原日志处理。更换数据位置、保留数据重装或明确恢复会先保护当前数据。详见[升级与恢复](RECOVERY.md)。

## 自绘资源及代码

| 文件 | 作用 |
|---|---|
| [PureTune.nsi](PureTune.nsi) | Unicode 单 EXE、普通 LZMA、内嵌卸载器、图标、清单、版本资源和参数透传。已压缩的播放器按原字节存储 |
| [host/gui.go](host/gui.go)、[host/surface.go](host/surface.go) | 760×480 逻辑像素，按显示器 DPI 绘制。GDI+ 在双缓冲表面绘制抗锯齿圆角、图标、文字和渐变。保留系统文本框与中文输入法 |
| [app.ico](../CloudLitePlayer/Assets/app.ico)、[host.manifest](host.manifest) | 安装器、卸载器、助手及向导共用图标。PerMonitorV2 和 longPathAware。构建时生成受限目录助手的 requireAdministrator 清单 |
| [host/main.go](host/main.go)、[host/start.go](host/start.go)、[host/transaction.go](host/transaction.go) | 四段版本、预检、进程识别、单实例、条件提权、备份、快捷方式、卸载和恢复 |
| [host/worker.go](host/worker.go) | 交互向导与实际安装事务通过匿名管道传递进度和取消。历史核验中断时按索引判断是否可安全重试一次 |
| [host/recovery.go](host/recovery.go)、[host/recovery_commit.go](host/recovery_commit.go) | 备份计划、清单与索引、版本自检、提交后轮换、异常恢复 |
| [launcher.c](../Launcher/launcher.c)、[AppPaths.cs](../CloudLitePlayer/Services/AppPaths.cs)、[App.xaml.cs](../CloudLitePlayer/App.xaml.cs) | GetModuleFileNameW 确定启动位置。命令行 --data-dir 优先，其次 data.path，再使用相对 Data。播放器已有 Local\PureTune_SingleInstance_Mutex_v1 锁。自包含引擎在数据目录 Runtime 下启动 |
| [LICENSE](../LICENSE)、[LICENSE.qrc](../LICENSE.qrc) | 构建时和 Go、lxn/win、x/sys 的许可证合入滚动文本 |

## 边界

- 面向 Windows 10 1809 及以上、Windows 11 的原生 x64。暂不提供 ARM64、x86、全机多用户安装或增量升级。旧版为 HKLM 整机安装时需先走旧卸载器。
- 系统的长路径策略和第三方程序也会影响实际可用长度。NSIS 命令行有字符串长度上限，Windows 登录启动命令超过 260 字符会明确回滚。拖到 U 盘时应保留整个目录，且不要保留指向原盘的自定义 data.path。
- 需要 NTFS 可写位置。原位更新按程序文件、临时事务和启动自检预留空间。需要创建恢复点或迁移数据时，另行核算副本空间。运行解包、媒体缓存和未来下载还会占用额外空间。禁止以配置文件目录、文档目录、链接目录或系统根目录作为数据目录。
- 临时目录仅供安装器解包。登录、播放记录、歌词偏移等保存在用户选择的数据目录。Windows 的卸载登记、快捷方式和可选开机启动项属于系统集成信息。
- 可参阅 [NSIS 脚本指令](https://nsis.sourceforge.io/Docs/Chapter4.html) 和 [Windows 长路径要求](https://learn.microsoft.com/en-us/windows/win32/fileio/maximum-file-path-limitation)。网易云逐字格式参考 [YRC 字段说明](https://netease-cloud-music-api.th911.dpdns.org/docs/)，具体曲目以实际返回的时间戳为准。

[验收矩阵与复测结果](TESTS.md)
