# 思源黑体 CN

播放器内置 [Adobe Source Han Sans 的简体中文地区子集](https://github.com/adobe-fonts/source-han-sans/tree/release/SubsetOTF/CN) 2.005，常规和粗体均为未修改的静态 OTF。版权及 SIL Open Font License 1.1 全文见 [LICENSE.txt](LICENSE.txt)。字体作为 WPF 资源随程序分发，授权文本同时放入播放器程序集和安装器的许可文本。不会在 Windows 中安装字体。

| 文件 | SHA-256 |
| --- | --- |
| SourceHanSansCN-Regular.otf | e2bc8a2e7f37474b774fff8db758681ece40bb6947a90d571bce9dd60671a8e4 |
| SourceHanSansCN-Bold.otf | 62383707c086a32f3afd5e293f34c7eff64c7fea31f579fdc6cbe34d920519a6 |

在仓库根目录执行 `./tests/TextRendering/Test-TextRendering.ps1 -Repository .` 可在独立数据目录中生成 WPF 样张并测试字体切换。用户导入的字体只存放在运行时数据目录下的 Fonts 文件夹。
