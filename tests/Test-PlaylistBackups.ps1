# Run from a checkout with the Windows desktop SDK for .NET 10.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory, [switch]$KeepArtifacts)

$ErrorActionPreference = 'Stop'
if ($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA) {
    throw 'Run the checks outside the player launcher in a clean shell.'
}
$root = Split-Path -Parent $PSScriptRoot
& "$PSScriptRoot\Invoke-TestRun.ps1" -Disposable -Suite playlist-checks -KeepArtifacts:$KeepArtifacts -OutputDirectory $OutputDirectory -Action {
    param($run)
    if ($KeepArtifacts) { Write-Output "Isolated test directory $run" }

    $queue = Join-Path $run 'regression'
    $desktop = Join-Path $run 'window'
    $project = Join-Path $PSScriptRoot 'QueueChecks\QueueChecks.csproj'
    $player = Join-Path $root 'CloudLitePlayer\CloudLitePlayer.csproj'
    $targets = Join-Path $PSScriptRoot 'BackupWindowChecks.targets'
    dotnet build $project -c Release --artifacts-path $queue -p:NuGetAudit=false -v:q
    if ($LASTEXITCODE -ne 0) { throw 'QueueChecks build failed' }
    & (Join-Path $queue 'bin\QueueChecks\release\QueueChecks.exe') --data-dir (Join-Path $run 'store-data')
    if ($LASTEXITCODE -ne 0) { throw 'QueueChecks failed' }

    # Use the actual XAML resources in an isolated build. Nothing is installed or launched from the user profile.
    dotnet build $player -c Release --artifacts-path $desktop -p:NuGetAudit=false -v:q `
        "-p:CustomBeforeMicrosoftCommonTargets=$targets" -p:OutputType=Exe -p:DisableWinExeOutputInference=true
    if ($LASTEXITCODE -ne 0) { throw 'Window check build failed' }
    & (Join-Path $desktop 'bin\CloudLitePlayer\release\PureTune.exe') --check-backup-window --data-dir (Join-Path $run 'window-data')
    if ($LASTEXITCODE -ne 0) { throw 'Window check failed' }
}
