#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$PlayerPath,
    [string]$CertificateThumbprint,
    [string]$TimestampUrl,
    [string]$Python = 'python',
    [string]$Zig = 'zig.exe',
    [int]$MaxMB = 0
)
$ErrorActionPreference='Stop'
# A local toolchain settings file is optional. Tools on PATH work on build servers.
$localTools=Join-Path $PSScriptRoot 'installer\tools.local.json'
if(Test-Path -LiteralPath $localTools){
    $local=Get-Content -LiteralPath $localTools -Raw -Encoding UTF8 | ConvertFrom-Json
    $env:PATH=($local.paths -join ';')+';'+$env:PATH
    if(!$PSBoundParameters.ContainsKey('Python')){$Python=$local.python}
    if(!$PSBoundParameters.ContainsKey('Zig')){$Zig=$local.zig}
    foreach($n in @('GOPATH','DOTNET_ROOT','DOTNET_CLI_HOME','NUGET_PACKAGES')){
        if($local.$n){[Environment]::SetEnvironmentVariable($n,$local.$n,'Process')}
    }
}
if($PlayerPath){$PlayerPath=(Resolve-Path -LiteralPath $PlayerPath).Path}
$root=$PSScriptRoot
$installer=Join-Path $root 'installer'
$out=Join-Path $root 'dist'
$stage=Join-Path $installer 'build'
$utf=New-Object System.Text.UTF8Encoding($false)
function Invoke-CheckedCommand([string]$Tool,[string[]]$Arguments) {
    & $Tool @Arguments
    if($LASTEXITCODE -ne 0){throw "$Tool failed ($LASTEXITCODE)"}
}
function Set-ReleaseSignature([string]$File) {
    if(!$CertificateThumbprint){return}
    Invoke-CheckedCommand $sign ($flags+@($File))
    Invoke-CheckedCommand $sign @('verify','/pa','/v',$File)
}
& "$root\tests\Invoke-TestRun.ps1" -Suite PureTune-Build -Disposable -Action {
$builtPlayer = !$PlayerPath
New-Item -ItemType Directory -Force -Path $stage,$out | Out-Null
$project=[xml][IO.File]::ReadAllText((Join-Path $root 'CloudLitePlayer\CloudLitePlayer.csproj'))
$version=[string]($project.SelectSingleNode('//PropertyGroup/Version').InnerText)
if($version -notmatch '^\d+\.\d+\.\d+$'){throw 'Need x.y.z in csproj'}
$props=$project.Project.PropertyGroup | Select-Object -First 1
$env:BuildUTC=[DateTime]::UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
$env:BuildCommit='local'
if((Get-Command git -ErrorAction SilentlyContinue) -and (Test-Path (Join-Path $root '.git'))){
    $revision=(& git -C $root rev-parse --short=12 HEAD)
    if($LASTEXITCODE -eq 0 -and $revision -match '^[a-f0-9]+$') {
        $env:BuildCommit=$revision
        if(& git -C $root status --porcelain --untracked-files=normal){ $env:BuildCommit+='-dirty' }
    }
}
$edition=[string]$props.Edition
$author=if($edition -eq 'ultra'){[string]$props.UltraAuthor}else{'i-han9'}
$product=if($edition -eq 'ultra'){[string]$project.SelectSingleNode('//PropertyGroup/Product').InnerText}else{'PureTune'}
$copyright=([string]$props.Copyright).Replace('$(Company)',$author)
$badge=([string]$props.UltraBadge).Replace('$(UltraAuthor)',$author)
$placement=[string]$props.UltraBadgePlacement
$signLine=if($props.UltraEmail){"$author  ·  $($props.UltraEmail)"}else{$author}
$homeLine="https://github.com/$($props.UpdateRepository)"
$rightsLine="$copyright  ·  $($props.LicenseName)"
$buildLabel="v$version  ·  $env:BuildUTC  ·  $env:BuildCommit"
$buildInfo=[ordered]@{version=$version;product=$product;company=$author;copyright=$copyright;edition=$edition;commit=$env:BuildCommit;builtAt=$env:BuildUTC}
[IO.File]::WriteAllText("$stage\buildinfo.json",($buildInfo | ConvertTo-Json),$utf)
$brandFlags="-X 'main.publisher=$author' -X 'main.appTitle=$product' -X main.edition=$edition -X main.badgePlacement=$placement -X 'main.badge=$badge' -X 'main.signatureLine=$signLine' -X 'main.homeLine=$homeLine' -X 'main.copyrightLine=$rightsLine' -X 'main.buildLabel=$buildLabel'"
$name="PureTune-$version-Setup-x64.exe"
$setup=Join-Path $out $name
$env:CGO_ENABLED='0'
$env:GOARCH='amd64'
$env:GOOS='windows'
Push-Location $installer
try {
    if(!$PlayerPath) {
        $release=Join-Path $stage 'release'
        $compiler=(Get-Command $Zig).Source
        Invoke-CheckedCommand $Python @('-B',"$root\Launcher\publish.py",'--zig',$compiler,'--output',$release)
        $PlayerPath=Join-Path $release 'PureTune.exe'
    }
    $player=Join-Path $stage 'PureTune.exe'
    if((Get-Item -LiteralPath $PlayerPath).VersionInfo.FileVersion -ne $version){throw "Player version must match $version"}
    Copy-Item -LiteralPath $PlayerPath -Destination $player -Force
    $defines=@('/V2','/INPUTCHARSET','UTF8')
    if($CertificateThumbprint) {
        if($CertificateThumbprint -notmatch '^[a-fA-F0-9]{40}$'){throw 'Invalid signing thumbprint'}
        $sign=(Get-Command signtool.exe).Source
        $flags=@('sign','/sha1',$CertificateThumbprint,'/fd','SHA256')
        if($TimestampUrl) {
            if($TimestampUrl -notmatch '^https?://[A-Za-z0-9./_-]+$'){throw 'Invalid timestamp URL'}
            $flags+=@('/tr',$TimestampUrl,'/td','SHA256')
        }
    } else {Write-Warning 'Unsigned build. No code signing certificate was supplied.'}
    Set-ReleaseSignature $player
    $hash=(Get-FileHash -LiteralPath $player -Algorithm SHA256).Hash
    $defs=@("VERSION=$version","PRODUCT=$product","PUBLISHER=$author","COPYRIGHT=$copyright","BUILD=$buildLabel") | ForEach-Object {
        $k,$v=$_ -split '=',2
        '!define '+$k+' "'+$v+'"'
    }
    [IO.File]::WriteAllText("$stage\version.nsh",($defs -join "`r`n"),$utf)
    $license=[IO.File]::ReadAllText("$root\LICENSE")+"`n`nQRC`n"+[IO.File]::ReadAllText("$root\LICENSE.qrc")
    $license+="`n`n"+[IO.File]::ReadAllText("$root\LICENSE.hdr")
    $license+="`n`nSource Han Sans CN`n"+[IO.File]::ReadAllText("$root\CloudLitePlayer\Assets\Fonts\LICENSE.txt")
    $license+="`n`nBASSOPUS`n"+[IO.File]::ReadAllText("$root\CloudLitePlayer\Native\bassopus.txt")
Push-Location "$installer\host"
    try {
        Invoke-CheckedCommand 'go' @('mod','download')
        $std=(& go env GOROOT)
        $license+="`n`nGo`n"+[IO.File]::ReadAllText((Join-Path $std 'LICENSE'))
        foreach($module in @('github.com/lxn/win','golang.org/x/sys')){
            $location=(& go list -m -f '{{.Dir}}' $module)
            if(!$location){throw "No source for $module"}
            $license+="`n`n$module`n"+[IO.File]::ReadAllText((Join-Path $location 'LICENSE'))
        }
    } finally {Pop-Location}
    [IO.File]::WriteAllText("$stage\LICENSE.txt",$license,$utf)
    $manifest=[IO.File]::ReadAllText("$installer\host.manifest")
    $manifest=$manifest.Replace('version="1.0.0.0"','version="'+$version+'.0"')
    Push-Location "$installer\host"
    try {
        if(Test-Path -LiteralPath '.\resources.syso'){Remove-Item -LiteralPath '.\resources.syso'}
        Invoke-CheckedCommand 'go' @('test','./...')
        foreach($component in @('Provision','SetupHost')){
            $template=$manifest
            if($component -eq 'Provision'){$template=$template.Replace('asInvoker','requireAdministrator')}
            [IO.File]::WriteAllText("$stage\app.manifest",$template,$utf)
            Invoke-CheckedCommand 'rsrc' @('-arch','amd64','-ico',"$root\CloudLitePlayer\Assets\app.ico",'-manifest',"$stage\app.manifest",'-o','resources.syso')
            if ($component -eq 'Provision') {
                Invoke-CheckedCommand 'go' @('build','-trimpath','-tags','provision','-ldflags','-s -w -H=windowsgui','-o',"$stage\Provision.exe",'.')
                Set-ReleaseSignature "$stage\Provision.exe"
                $provisionHash=(Get-FileHash -LiteralPath "$stage\Provision.exe" -Algorithm SHA256).Hash
                continue
            }
            $hostFlags="-s -w -H=windowsgui -X main.version=$version -X main.digest=$hash -X main.provisionDigest=$provisionHash $brandFlags"
            Invoke-CheckedCommand 'go' @('build','-trimpath','-ldflags',$hostFlags,'-o',"$stage\SetupHost.exe",'.')
            Set-ReleaseSignature "$stage\SetupHost.exe"
            Push-Location $installer
            try {
                Invoke-CheckedCommand 'makensis.exe' ($defines+@('/DMAKE_UNINSTALL','PureTune.nsi'))
                # The NSIS generator is a GUI executable. A normal & invocation can
                # return before WriteUninstaller finishes and leave LASTEXITCODE stale.
                $uninstaller=Join-Path $stage 'uninstall.exe'
                [IO.File]::Delete($uninstaller)
                $generator=Start-Process -FilePath "$stage\make-remove.exe" -ArgumentList '/S' -WorkingDirectory $stage -WindowStyle Hidden -PassThru -Wait
                try {
                    if ($generator.ExitCode -ne 0) { throw "Uninstaller generation failed ($($generator.ExitCode))" }
                } finally { $generator.Dispose() }
                $generated=Get-Item -LiteralPath $uninstaller -ErrorAction Stop
                if ($generated.Length -le 0 -or $generated.VersionInfo.FileVersion -ne "$version.0") {
                    throw 'Generated uninstaller is empty or has the wrong version'
                }
                Write-Output "Verified uninstaller $($generated.VersionInfo.FileVersion) ($($generated.Length) bytes)"
            } finally { Pop-Location }
            Set-ReleaseSignature $uninstaller
            $uninstallHash=(Get-FileHash -LiteralPath $uninstaller -Algorithm SHA256).Hash
            Invoke-CheckedCommand 'go' @('build','-trimpath','-ldflags',"$hostFlags -X main.uninstallDigest=$uninstallHash",'-o',"$stage\SetupHost.exe",'.')
            Set-ReleaseSignature "$stage\SetupHost.exe"
        }
    } finally {Pop-Location}
    Invoke-CheckedCommand 'makensis.exe' ($defines+@('PureTune.nsi'))
    Set-ReleaseSignature $setup
    $file=Get-Item -LiteralPath $setup
    if($MaxMB -gt 0 -and $file.Length -gt ($MaxMB * 1MB)){throw 'Installer exceeds MaxMB'}
    $checksum=(Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$out\SHA256SUMS.txt","$checksum  $name`r`n",$utf)
    & "$installer\Stage-Artifacts.ps1" -Seal -SetupHash $checksum -IncludePlayer:$builtPlayer
    Write-Output "$setup  $($file.Length) bytes  $checksum"
} finally {Pop-Location}
}
