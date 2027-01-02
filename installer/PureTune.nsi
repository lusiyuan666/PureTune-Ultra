# PureTune 的 NSIS 外壳提供单文件归档、版本资源、临时目录和卸载器。
# 先运行根目录 build.ps1 生成 build，然后可以直接 makensis /V2 PureTune.nsi。
Unicode true                              ; 支持中文和 Unicode 文件名
!include "FileFunc.nsh"                   ; 原样转发带引号的参数
!include "LogicLib.nsh"                   ; 条件分支
!include "WinVer.nsh"                     ; Windows 版本检测
!include "x64.nsh"                        ; CPU 架构检测
!include "build\version.nsh"              ; 读取主项目统一版本
Name "${PRODUCT}"                           ; 窗口名称
!ifdef MAKE_UNINSTALL
OutFile "build\make-remove.exe"
!else
OutFile "..\dist\PureTune-${VERSION}-Setup-x64.exe" ; 唯一发布程序
!endif
RequestExecutionLevel user                ; 默认 asInvoker，受限目录由独立助手提权
ManifestLongPathAware true                ; 支持长路径
ManifestDPIAware true                     ; 支持高 DPI
ManifestDPIAwareness PerMonitorV2,PerMonitor ; 按显示器缩放
ManifestSupportedOS Win10                 ; 正确报告 Windows 10 和 11
Icon "..\CloudLitePlayer\Assets\app.ico"   ; 安装图标
UninstallIcon "..\CloudLitePlayer\Assets\app.ico" ; 卸载图标
VIProductVersion "${VERSION}.0"            ; PE 四段数字版本
VIAddVersionKey "ProductName" "${PRODUCT}"  ; 产品
VIAddVersionKey "CompanyName" "${PUBLISHER}"    ; 发布者
VIAddVersionKey "FileDescription" "${PRODUCT} 音乐播放器安装程序" ; 描述
VIAddVersionKey "FileVersion" "${VERSION}.0" ; 资源管理器版本
VIAddVersionKey "ProductVersion" "${VERSION}" ; 产品版本
VIAddVersionKey "LegalCopyright" "${COPYRIGHT}" ; 版权
VIAddVersionKey "Comments" "${BUILD}"
SetCompressor lzma                        ; 标准 LZMA，不加壳
CRCCheck force                            ; 归档损坏即中止
SilentInstall silent                      ; 显示内置原生向导，隐藏默认向导
SilentUnInstall silent                    ; 卸载交互由原生助手负责
AutoCloseWindow true                      ; 转发助手退出状态
Var Stage
!macro PrepareStage
  StrLen $4 $CMDLINE
  ${If} $4 >= 1000
    Quit
  ${EndIf}
  System::Call 'shell32::IsUserAnAdmin() i.r4'
  ${If} $4 != 0
    System::Call 'kernel32::GetCurrentProcessId() i.r4'
    StrCpy $Stage "$PROGRAMFILES64\PureTune-Stage-$4"
    System::Call 'advapi32::ConvertStringSecurityDescriptorToSecurityDescriptorW(w "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", i 1, *p .r5, p 0) i.r6'
    ${If} $6 == 0
      Quit
    ${EndIf}
    System::Call '*(i 12, p r5, i 0) p.r7'
    System::Call 'kernel32::CreateDirectoryW(w "$Stage", p r7) i.r6'
    System::Free $7
    System::Call 'kernel32::LocalFree(p r5)'
    ${If} $6 == 0
      Quit
    ${EndIf}
  ${Else}
    InitPluginsDir
    StrCpy $Stage "$PLUGINSDIR"
  ${EndIf}
  SetOutPath "$Stage"
!macroend

!macro CleanStage
  SetOutPath "$TEMP"
  Delete "$Stage\SetupHost.exe"
  Delete "$Stage\Provision.exe"
  Delete "$Stage\LICENSE.txt"
  Delete "$Stage\PureTune.exe"
  Delete "$Stage\uninstall.exe"
  RMDir "$Stage"
!macroend

!ifdef MAKE_UNINSTALL
Section
  WriteUninstaller "$EXEDIR\uninstall.exe"
  IfErrors 0 +2
  SetErrorLevel 1603
SectionEnd
!else
Function BootstrapError                   ; 栈顶为中文错误提示
  Pop $2                                  ; 提示文案
  ClearErrors                             ; 清空上次查找状态
  ${GetOptions} $0 "/S" $3                ; 检查静默标志
  IfErrors +2                             ; 未指定则继续检查
  Return                                  ; 静默模式由退出码反馈
  ClearErrors                             ; 为第二种写法重置状态
  ${GetOptions} $0 "/VERYSILENT" $3       ; 兼容部署脚本
  IfErrors +2                             ; 未指定则显示对话框
  Return                                  ; 明确指定静默
  MessageBox MB_ICONSTOP "$2"             ; 默认交互反馈
FunctionEnd                               ; 引导错误处理结束
Section "PureTune"                        ; 安装入口
  ${GetParameters} $0                     ; 保存用户原始参数
  SetErrorLevel 1603                      ; 发生未处理错误时默认失败
  ${IfNot} ${IsNativeAMD64}               ; 仅 x64
  ${OrIfNot} ${AtLeastBuild} 17763        ; 至少 1809
    Push "需要 Windows 10 1809 或更高版本的 x64 系统。" ; 不支持旧系统
    Call BootstrapError                   ; 告知用户最低版本
    Quit                                  ; 拒绝执行
  ${EndIf}                                ; 系统检查结束
  !insertmacro PrepareStage
  ClearErrors
  File "build\Provision.exe"
  File "build\LICENSE.txt"
  File "build\uninstall.exe"
  SetCompress auto
  File "build\PureTune.exe"
  File "build\SetupHost.exe"
  IfErrors failed
  StrCpy $8 '"$Stage\SetupHost.exe" --install $0'
  StrLen $9 $8
  ${If} $9 >= 1000
    Goto failed
  ${EndIf}
  ExecWait $8 $1
  IfErrors failed
  !insertmacro CleanStage
  ${If} $1 == 1223                         ; 用户主动取消，保留对外退出码
    SetErrorLevel 2
    Quit
  ${EndIf}
  ${If} $1 != 0
  ${AndIf} $1 != 1603
  ${AndIf} $1 != 3010
    Push "安装助手意外退出（代码 $1）。请保留原数据，在原目录重新运行安装包以恢复。安装日志位于该目录的 Logs 文件夹。"
    Call BootstrapError
    SetErrorLevel 1603
    Quit
  ${EndIf}
  SetErrorLevel $1
  Quit                                    ; NSIS 自动清理临时目录
  failed:                                 ; 仅引导失败走此分支
  !insertmacro CleanStage
  Push "无法展开安装程序，请检查临时目录空间和写入权限。" ; 可操作提示
  Call BootstrapError                     ; 告知用户检查空间和权限
  SetErrorLevel 1603                      ; 安装失败
SectionEnd                                ; 安装结束
!endif
!ifdef MAKE_UNINSTALL
Section "Uninstall"                       ; 卸载器会自动复制到临时目录运行
  ${GetParameters} $0                     ; 支持 /S 与 /KEEPDATA
  SetErrorLevel 1603                      ; 默认失败
  !insertmacro PrepareStage
  ClearErrors
  File "build\SetupHost.exe"
  IfErrors cleanup
  StrCpy $8 '"$Stage\SetupHost.exe" --remove "$INSTDIR" $0'
  StrLen $9 $8
  ${If} $9 < 1000
    ExecWait $8 $1
    IfErrors cleanup
    SetErrorLevel $1
  ${EndIf}
  cleanup:
  !insertmacro CleanStage
SectionEnd
!endif
