# Windows .NET 10 desktop SDK; dependencies must already be in the local NuGet cache.
# .\Test-DesktopLyrics.ps1
[CmdletBinding()]
param([string] $OutputDirectory = [IO.Path]::GetTempPath(), [switch] $GameWindow)
$ErrorActionPreference = 'Stop'
if ($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA) { throw 'Run outside the PureTune launcher.' }
$project = Join-Path $PSScriptRoot '..\..\CloudLitePlayer\CloudLitePlayer.csproj'
$targets = Join-Path $PSScriptRoot 'DesktopChecks.targets'
$run = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) ('PureTune-Desktop-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory("$run\offline")
Write-Output "Isolated test directory $run"
dotnet build $project -c Release --artifacts-path "$run\build" --source "$run\offline" -p:NuGetAudit=false -v:q `
    "-p:CustomBeforeMicrosoftCommonTargets=$targets" -p:OutputType=Exe -p:DisableWinExeOutputInference=true
if ($LASTEXITCODE -ne 0) { throw 'Desktop checks failed to build. Verify the local NuGet cache.' }
$options = @('--data-dir', "$run\player", '/NOLAUNCH')
if ($GameWindow) { $options += '--game-window' }
& "$run\build\bin\CloudLitePlayer\release\PureTune.exe" @options
if ($LASTEXITCODE -ne 0) { throw "Desktop checks failed ($LASTEXITCODE) in $run" }
