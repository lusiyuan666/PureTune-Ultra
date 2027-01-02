# Windows .NET 10 desktop SDK; dependencies must already be in the local NuGet cache.
# .\Test-Hdr.ps1 [-RequireHdr] | .\Test-Hdr.ps1 -Demo
[CmdletBinding()]
param([switch] $Demo, [switch] $RequireHdr, [string] $OutputDirectory = [IO.Path]::GetTempPath(),
    [switch] $BothPresentations, [switch] $MeasurePacing, [switch] $MeasureLyrics, [switch] $StressLyrics, [switch]$KeepArtifacts)
$ErrorActionPreference = 'Stop'
if ($StressLyrics) { $MeasureLyrics = $true }
if ($MeasureLyrics) { $MeasurePacing = $true }
if ($Demo -and $MeasurePacing) { throw 'Select either the demo or the pacing test.' }
if ($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA) { throw 'Run outside the PureTune launcher.' }
$project = Join-Path $PSScriptRoot '..\..\CloudLitePlayer\CloudLitePlayer.csproj'
$targets = Join-Path $PSScriptRoot 'HdrChecks.targets'
& "$PSScriptRoot\..\Invoke-TestRun.ps1" -Disposable -Suite PureTune-Hdr -KeepArtifacts:$KeepArtifacts -OutputDirectory $OutputDirectory -Action {
    param($run)
    [void][IO.Directory]::CreateDirectory("$run\offline")
    if ($KeepArtifacts) { Write-Output "Isolated test directory $run" }
    dotnet build $project -c Release --artifacts-path "$run\build" --source "$run\offline" -p:NuGetAudit=false -v:q `
        "-p:CustomBeforeMicrosoftCommonTargets=$targets" -p:OutputType=Exe -p:DisableWinExeOutputInference=true
    if ($LASTEXITCODE -ne 0) { throw 'HDR checks failed to build. Verify the local NuGet cache.' }
    $options = @('--data-dir', "$run\player", '/NOLAUNCH')
    if ($Demo) { $options += '--demo' }
    if ($MeasureLyrics) { $options += '--measure-lyrics' }
    if ($StressLyrics) { $options += '--stress-lyrics' }
    if ($RequireHdr) { $options += '--require-hdr' }
    if ($MeasurePacing) { $options += '--measure-pacing' }
    $exe = "$run\build\bin\CloudLitePlayer\release\PureTune.exe"
    if ($BothPresentations -and !$Demo) {
        foreach ($mode in @('--standard-window', '--test-layered')) {
            $options[1] = "$run\player$mode"
            & $exe @options $mode
            if ($LASTEXITCODE -ne 0) { throw "HDR checks failed ($LASTEXITCODE) in $run $mode" }
        }
    } else {
        & $exe @options
        if ($LASTEXITCODE -ne 0) { throw "HDR checks failed ($LASTEXITCODE) in $run" }
    }
}
