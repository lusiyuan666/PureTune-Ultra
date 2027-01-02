[CmdletBinding()]
param([switch]$KeepArtifacts)
$ErrorActionPreference = 'Stop'
if ($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA) { throw 'Run this check outside of PureTune.' }
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).ProviderPath
& "$PSScriptRoot\..\Invoke-TestRun.ps1" -Disposable -Suite PureTune-Appearance -KeepArtifacts:$KeepArtifacts -Action {
    param($run)
    $project = Join-Path $repo 'CloudLitePlayer\CloudLitePlayer.csproj'
    $targets = Join-Path $PSScriptRoot 'Appearance.targets'
    dotnet build $project -c Release --artifacts-path "$run\build" -p:NuGetAudit=false -v:q "-p:CustomBeforeMicrosoftCommonTargets=$targets" -p:OutputType=Exe -p:DisableWinExeOutputInference=true
    if ($LASTEXITCODE) { throw "Test build failed ($LASTEXITCODE)" }
    & "$run\build\bin\CloudLitePlayer\release\PureTune.exe" --data-dir "$run\samples" /NOLAUNCH
    if ($LASTEXITCODE) { throw "Appearance checks failed ($LASTEXITCODE)" }
    if ($KeepArtifacts) { Write-Output "Test files and previews in $run\samples" }
}
