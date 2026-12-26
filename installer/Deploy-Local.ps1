#Requires -Version 5.1
<#
Local builds only. The existing signed in-app updater remains independent.
No secondary Copy-Item / robocopy step. SetupHost is the single transaction owner.
#>
[CmdletBinding(DefaultParameterSetName='Deploy')]
param(
    [Parameter(Mandatory)][string] $InstallDir,
    [string] $PackageDir = $(if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'SHA256SUMS.txt')) { $PSScriptRoot } else { Join-Path (Split-Path $PSScriptRoot -Parent) 'dist' }),
    [Parameter(Mandatory,ParameterSetName='List')][switch] $List,
    [Parameter(Mandatory,ParameterSetName='Restore')][ValidatePattern('^[a-f0-9]{32}$')][string] $Restore,
    [Parameter(Mandatory,ParameterSetName='Restore')][switch] $ConfirmRestore
)
$ErrorActionPreference = 'Stop'
$dir = (Get-Item -LiteralPath $InstallDir).FullName.TrimEnd('\')
if (!(Test-Path -LiteralPath (Join-Path $dir 'version.json') -PathType Leaf)) { throw 'An existing installation is required.' }
if ($List) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes('PureTune/v1/' + $dir.ToUpperInvariant())
        $id = ([BitConverter]::ToString($hash.ComputeHash($bytes))).Replace('-','').ToLowerInvariant().Substring(0,32)
    } finally { $hash.Dispose() }
    $root = Join-Path (Split-Path $dir -Parent) ".PureTune-Recovery-$id"
    if (!(Test-Path -LiteralPath $root)) { return }
    $catalog = Get-Content -LiteralPath (Join-Path $root 'index.json') -Encoding UTF8 -Raw | ConvertFrom-Json
    if ($catalog.Instance -cne $id) { throw 'Unknown backup catalog.' }
    $catalog.Points | Where-Object { $_ } | Sort-Object Sequence -Descending | Select-Object Sequence,Version,ID,@{n='External';e={[bool]$_.Legacy}}
    return
}
$line = (Get-Content -LiteralPath (Join-Path $PackageDir 'SHA256SUMS.txt') -Raw -Encoding UTF8).Trim()
if ($line -notmatch '^([0-9a-fA-F]{64})\s+(PureTune-(\d+\.\d+\.\d+)-Setup-x64\.exe)$') { throw 'Invalid local build manifest.' }
$expected,$name,$version = $Matches[1],$Matches[2],$Matches[3]
$installer = (Get-Item -LiteralPath (Join-Path $PackageDir $name)).FullName
$lock = [IO.File]::Open($installer,'Open','Read','Read')
try {
    if ((Get-FileHash -InputStream $lock -Algorithm SHA256).Hash -ne $expected) { throw 'Local installer SHA-256 mismatch.' }
    $params = @('/VERYSILENT','/NOLAUNCH',"/DIR=$dir")
    if ($Restore) {
        if (!$ConfirmRestore) { throw 'Confirm replacement of the active data and settings.' }
        $params += @("/ROLLBACK=$Restore",'/CONFIRM-RESTORE')
    } else {
        $params += @('/UPGRADE','/KEEPDATA',"/INAPP=$version")
    }
    & $installer @params | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Setup returned $LASTEXITCODE. Check the installation log." }
    Get-Content -LiteralPath (Join-Path $dir 'version.json') -Raw -Encoding UTF8 | ConvertFrom-Json | Select-Object Product,Version
} finally { $lock.Dispose() }
