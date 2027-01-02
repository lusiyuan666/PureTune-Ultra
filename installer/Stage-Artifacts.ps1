#Requires -Version 5.1
# Only generated installer inputs in this checkout. Never take a removal path from JSON.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{64}$')][string]$SetupHash,
    [switch]$Seal,
    [switch]$IncludePlayer
)
$ErrorActionPreference = 'Stop'
$stage = [IO.DirectoryInfo]::new((Join-Path $PSScriptRoot 'build'))
$marker = Join-Path $stage.FullName '.puretune-stage-v1.json'
function Assert-StagePath([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected installer input $Path"
    }
    for ($dir = $item.Directory; $null -ne $dir; $dir = $dir.Parent) {
        if (!$dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing linked build path $dir"
        }
    }
}
function Get-StageFingerprint([string]$Path) {
    Assert-StagePath $Path
    $item = Get-Item -LiteralPath $Path -Force
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash
    return "$($item.LastWriteTimeUtc.Ticks)-$hash"
}

$inputs = @('PureTune.exe','Provision.exe','SetupHost.exe')
if ($Seal) {
    if ($IncludePlayer) { $inputs += 'release\PureTune.exe' }
    $files = @{}
    foreach ($name in $inputs) {
        $files[$name] = Get-StageFingerprint (Join-Path $stage.FullName $name)
    }
    $record = @{Root=$stage.FullName; Setup=$SetupHash; Inputs=$files}
    # Replace the stamp, never write through an existing link.
    if (Test-Path -LiteralPath $marker) {
        Assert-StagePath $marker
        Remove-Item -LiteralPath $marker -Force
    }
    $stream = [IO.File]::Open($marker,'CreateNew','Write','None')
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($record | ConvertTo-Json -Compress))
        $stream.Write($bytes,0,$bytes.Length)
    } finally { $stream.Dispose() }
    return
}

if (!(Test-Path -LiteralPath $marker)) { return }
try {
    Assert-StagePath $marker
    if ([IO.FileInfo]::new($marker).Length -gt 4096) { throw 'Oversized build record' }
    $record = [IO.File]::ReadAllText($marker) | ConvertFrom-Json
    if ($record.Root -cne $stage.FullName -or $record.Setup -ne $SetupHash) {
        throw 'Different checkout or installer'
    }
    if ($record.Inputs.'release\PureTune.exe') { $inputs += 'release\PureTune.exe' }
    foreach ($name in $inputs) {
        $path = Join-Path $stage.FullName $name
        if ((Get-StageFingerprint $path) -cne $record.Inputs.$name) { throw "Changed input $name" }
    }
    foreach ($name in $inputs) {
        $path = Join-Path $stage.FullName $name
        Assert-StagePath $path
        Remove-Item -LiteralPath $path -Force
    }
    Remove-Item -LiteralPath $marker -Force
    Write-Output "Removed $($inputs.Count) verified installer staging binaries"
} catch { Write-Warning "Installer staging cleanup skipped. $_" }
