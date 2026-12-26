# PureTune Ultra 的 Windows 更新

在「设置 → 版本与更新」里点击「检查更新」，发现新版后，在独立窗口点一次「立即更新」。播放器会在下载和校验完成后保存播放进度、退出、在原目录安装并自动重启。需要管理员权限时，Windows 仍会请求确认。

v1.2.12 的更新器要求安装包具有受 Windows 信任的代码签名。首次升到 v1.2.13，请从 [Releases](https://github.com/lusiyuan666/PureTune-Ultra/releases/latest) 下载 EXE，退出播放器后在原目录覆盖安装。用户只需下载 EXE。

从 v1.2.26 发起的应用内更新会在退出时记录播放意图。重启仅在更新会话匹配时自动续播。暂停、暂停淡出、手动退出、常规启动和需要系统重启后手动打开均不会触发更新续播。旧更新器没有传递播放意图，因此首次从旧版升级仍需手动继续播放。

正式版并行读取同一仓库的 `/releases/latest` 跳转与签名清单，只识别当前仓库的标签地址，不下载发布页 HTML。跳转不可用时再尝试 REST。测试版仍需查询含预发布的列表。收到 GitHub 的限流响应后，同一播放器进程中的后续检查会按响应头退避，同时继续请求独立的签名清单。日志不会记录网络地址、登录凭据或完整响应。

## 发布流程

1. 在 `CloudLitePlayer/CloudLitePlayer.csproj` 设置三段数字版本。保持内置公钥和更新仓库与已安装客户端一致。
2. 在 Windows 上使用 PowerShell 7.4 或更高版本构建并签名。环境变量 `PURETUNE_MANIFEST_KEY` 指向仓库外、由当前用户 DPAPI 保护的 RSA 私钥文件。发布者需妥善保管该文件和对应的用户恢复凭据。

   ```powershell
   .\build.ps1
   .\installer\New-UpdateManifest.ps1 -KeyPath $env:PURETUNE_MANIFEST_KEY -Channel stable -Notes $env:PURETUNE_NOTES
   ```

3. 以小写 v 加版本号创建 GitHub Release。上传同次构建的安装包、同名的 `.exe.sig` 和 `SHA256SUMS.txt`。确认公开下载的安装包摘要和签名都匹配。测试版请使用更高的数字版本、预发布标记和 `-Channel beta`。
4. 在同一个提交中更新默认分支的 `update.json` 和 `update.json.sig`。测试版使用 `update-beta.json` 和 `update-beta.json.sig`。签名后保持文件内容、换行、编码和文件名不变。私钥和用户数据不得提交。
5. 用前一版客户端检查发布内容，核对版本、发布说明、安装路径、曲库和队列。

## 签名和数据

客户端用内置公钥验证清单签名。签名涵盖清单原始字节的 SHA-256 和签名者指纹。项目签名模式使用公钥的 SPKI 指纹，另用同一公钥验证安装包的 RSA-SHA256 分离签名。缺失、截断或不匹配都会阻止安装。全零指纹只供查询历史版本。

如有代码签名证书，可改用 `.\build.ps1 -CertificateThumbprint $env:PURETUNE_CERT -TimestampUrl $env:PURETUNE_TIMESTAMP` 构建。清单脚本会绑定有效的 Authenticode 证书，客户端必须同时验证 Windows 信任链和证书指纹。此模式无需上传分离签名。校验失败时不会改用另一种验证方式。

自动检查默认在启动 3 秒后进行，24 小时内不重复。跳过版本只影响自动弹窗。下载和断点文件位于数据目录下的 `Updates`，传输中断时保留 `.part` 文件。升级保留安装目录、数据、快捷方式和启动设置。独立便携版需要先用完整安装器安装。诊断日志位于数据目录下的 `Logs/update.log` 和 `Logs/update-install.log`。

当前源码构建的安装器在应用内更新时沿用原数据目录。它会校验新旧程序和安装记录、检查路径及写入权限，并执行启动自检。普通更新跳过全库复制、历史恢复点核验和轮换，原有恢复点继续保留。安装失败时可用临时事务撤销尚未提交的程序变更。更新成功后不会额外保存一份升级前的歌单和设置。手动迁移和恢复请参阅[升级与恢复](RECOVERY.md)。

## 回归检查

```powershell
dotnet run --project .\tests\QueueChecks\QueueChecks.csproj -c Release
Push-Location .\installer\host
try { go test ./... -count=1 } finally { Pop-Location }
```

同时验证 DNS 失败、网络中断、安装包或签名被改动、播放器无法退出、拒绝授权和安装中断。
