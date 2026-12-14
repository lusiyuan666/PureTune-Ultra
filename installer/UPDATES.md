# PureTune Ultra 的 Windows 更新

设置页顶部提供手动检查、自动检查和 stable / beta 两个通道。自动检查默认在启动 3 秒后运行，24 小时内不重复，手动按钮不受此限制。跳过版本只影响自动弹窗。查看排错日志请打开数据目录下的 `Logs/update.log` 和 `Logs/update-install.log`。

## 发布流程

1. 在 `CloudLitePlayer/CloudLitePlayer.csproj` 设置三段数字版本。仓库、默认分支和 Ultra 署名也由这个文件提供。服务端地址与验证公钥集中在 `CloudLitePlayer/Services/UpdateConfig.cs`。
2. 在 Windows 上准备受目标设备信任的代码签名证书和对应的 SignTool。使用 PowerShell 7.4 或更高版本在仓库根目录构建，填好环境变量中的证书指纹、时间戳服务地址、清单密钥路径和更新说明。

   ```powershell
   .\build.ps1 -CertificateThumbprint $env:PURETUNE_CERT -TimestampUrl $env:PURETUNE_TIMESTAMP
   .\installer\New-UpdateManifest.ps1 -KeyPath $env:PURETUNE_MANIFEST_KEY -Channel stable -Notes $env:PURETUNE_NOTES
   ```

3. 安装包名和标签对应同一版号，标签以小写 v 开头。在配置的 fork 发布 Release，上传 dist 中已签名的原始 EXE。测试版请使用单独的更高数字版本、GitHub 预发布标记和 `-Channel beta`。
4. 在同一个提交中更新默认分支的 `update.json` 和 `update.json.sig`。测试版使用 `update-beta.json` 和 `update-beta.json.sig`。签名后请勿改动文件内容、换行、编码或安装包。未签名的历史安装包只能查询版本。
5. 在已安装的上一版本中手动检查，核对版本、发行日志、文件大小和进度。安装后核对安装路径、版本、队列和设置，并验证安装包已清理。

## 签名和数据

清单使用独立 RSA 私钥，签名覆盖清单原始字节的 SHA-256 和发布者叶证书的 SHA-256。私钥以 Windows 当前用户 DPAPI 保护的 PKCS#8 文件保存，放在仓库外。请妥善保存该密钥及对应的 Windows 用户恢复凭据。更换清单密钥需要预先给客户端发布新公钥。安装包还需通过 Windows Authenticode 信任链和发布者匹配检查。缺少受信任证书时可以构建本地安装包，发布脚本会拒绝生成可安装的更新。

下载和断点文件放在数据目录下的 `Updates`。网络中断时保留不可执行的 .part 文件，再次尝试会按范围续传。主动取消、文件校验失败或拒绝授权后清理安装包。更新窗口是独立进程，只在校验后请求主程序保存并退出。应用内覆盖安装要求已登记且版本一致的安装目录，保留原数据目录、快捷方式和启动设置。独立便携版需要先使用完整安装器安装。

## 回归检查

```powershell
dotnet run --project .\tests\QueueChecks\QueueChecks.csproj -c Release
Push-Location .\installer\host
try { go test ./... -count=1 } finally { Pop-Location }
```

一并验证 DNS 失败、无网络、主程序未退出、校验错误、拒绝授权和安装中断。未获得代码签名证书前，不能把安装器的本地覆盖测试当成已签名自动更新成功的证据。
