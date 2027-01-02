# Windows .NET 10 desktop SDK; dependencies must already be in the local NuGet cache.
# .\Test-DesktopLyrics.ps1
[CmdletBinding()]
param([string] $OutputDirectory = [IO.Path]::GetTempPath(), [switch] $GameWindow, [switch] $Locator, [switch] $Artwork, [switch] $Exclusive, [switch] $StaticOnly, [switch] $NarakaTitle, [switch] $DuplicateOutput, [switch]$KeepArtifacts)
$ErrorActionPreference = 'Stop'
if ($Artwork -and $Locator) { throw 'Run -Artwork and -Locator separately.' }
if ($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA) { throw 'Run outside the PureTune launcher.' }
$project = Join-Path $PSScriptRoot '..\..\CloudLitePlayer\CloudLitePlayer.csproj'
$targets = Join-Path $PSScriptRoot 'DesktopChecks.targets'
& "$PSScriptRoot\..\Invoke-TestRun.ps1" -Disposable -Suite PureTune-Desktop -KeepArtifacts:$KeepArtifacts -OutputDirectory $OutputDirectory -Action {
    param($run)
    [void][IO.Directory]::CreateDirectory("$run\offline")
    if ($KeepArtifacts) { Write-Output "Isolated test directory $run" }
    dotnet build $project -c Release --artifacts-path "$run\build" --source "$run\offline" -p:NuGetAudit=false -v:q `
        "-p:CustomBeforeMicrosoftCommonTargets=$targets" -p:OutputType=Exe -p:DisableWinExeOutputInference=true
    if ($LASTEXITCODE -ne 0) { throw 'Desktop checks failed to build. Verify the local NuGet cache.' }
    $options = @('--data-dir', "$run\player", '/NOLAUNCH')
    if ($NarakaTitle) {
        if ($Locator -or $GameWindow -or $Exclusive -or $DuplicateOutput) { throw 'Run -NarakaTitle separately with the title screen already open.' }
        $options += '--naraka-title'
    }
    if ($DuplicateOutput) { $options += '--duplicate-output' }
    if ($Locator) { $options += '--locator' }
    if ($Artwork) { $options += '--artwork' }
    if ($StaticOnly) { $options += '--static-only' }
    if ($Exclusive) { $options += '--exclusive' }
    if ($GameWindow -or $Exclusive) { $options += '--game-window' }
    & "$run\build\bin\CloudLitePlayer\release\PureTune.exe" @options
    if ($LASTEXITCODE -ne 0) { throw "Desktop checks failed ($LASTEXITCODE) in $run" }
}
