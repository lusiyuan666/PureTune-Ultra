# Offline WPF fixtures only. Never run the checks in the published program directory.
[CmdletBinding()]
param([switch] $IncludePlayback, [switch]$KeepArtifacts)
$ErrorActionPreference = 'Stop'
if ($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA) { throw 'Run this check outside of PureTune.' }
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).ProviderPath
& "$PSScriptRoot\..\Invoke-TestRun.ps1" -Disposable -Suite PureTune-QQ-UI -KeepArtifacts:$KeepArtifacts -Action {
    param($run)
    $project = Join-Path $repo 'CloudLitePlayer\CloudLitePlayer.csproj'
    $targets = Join-Path $PSScriptRoot 'QqListenLab.targets'
    dotnet build $project -c Release --artifacts-path "$run\build" -p:NuGetAudit=false -v:q "-p:CustomBeforeMicrosoftCommonTargets=$targets"
    if ($LASTEXITCODE) { throw "Lab test build failed ($LASTEXITCODE)" }
    $extra = @()
    if ($IncludePlayback) { $extra += '--playback' }
    & "$run\build\bin\CloudLitePlayer\release\PureTune.exe" --data-dir "$run\data" /NOLAUNCH --renders "$run\samples" @extra
    if ($LASTEXITCODE) { throw "Lab UI tests failed ($LASTEXITCODE)" }
    if ($KeepArtifacts) { Write-Output "Synthetic previews in $run\samples" }
}
