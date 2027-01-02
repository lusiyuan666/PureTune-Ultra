# Requires the Windows .NET 10 desktop SDK and one shared-mode audio output.
# All settings, generated silence, lyrics and compiler outputs stay in a fresh test directory.
[CmdletBinding()]
param([string] $OutputDirectory = [IO.Path]::GetTempPath(), [switch] $Smoke, [switch] $Media,
      [switch] $ArtworkOnly, [switch]$KeepArtifacts)
$ErrorActionPreference = 'Stop'
if ($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA) {
    throw 'Run the background checks outside the player launcher.'
}

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).ProviderPath
$project = Join-Path $repo 'CloudLitePlayer\CloudLitePlayer.csproj'
$targets = Join-Path $PSScriptRoot 'BackgroundChecks.targets'
& "$PSScriptRoot\..\Invoke-TestRun.ps1" -Disposable -Suite PureTune-Background -KeepArtifacts:$KeepArtifacts -OutputDirectory $OutputDirectory -Action {
    param($run)
    dotnet build $project -c Release --artifacts-path "$run\build" -p:NuGetAudit=false -v:q `
        "-p:CustomBeforeMicrosoftCommonTargets=$targets" -p:OutputType=Exe -p:DisableWinExeOutputInference=true
    if ($LASTEXITCODE -ne 0) { throw 'Background checks failed to build.' }
    if ($ArtworkOnly) {
        foreach ($attempt in 1..3) {
            & "$run\build\bin\CloudLitePlayer\release\PureTune.exe" --data-dir "$run\cover-$attempt" /NOLAUNCH --artwork
            if ($LASTEXITCODE -ne 0) { throw "Artwork check $attempt failed in $run" }
        }
        return
    }
    & "$run\build\bin\CloudLitePlayer\release\PureTune.exe" --data-dir "$run\player" /NOLAUNCH
    if ($LASTEXITCODE -ne 0) { throw "Background checks failed ($LASTEXITCODE) in $run" }
    $cases = @()
    if ($Smoke) { $cases += 'smoke' }
    if ($Media) { $cases += 'media','media','media','artwork' }
    foreach ($case in $cases) {
        $data = Join-Path $run ([guid]::NewGuid().ToString('N'))
        & "$run\build\bin\CloudLitePlayer\release\PureTune.exe" --data-dir $data /NOLAUNCH "--$case"
        if ($LASTEXITCODE -ne 0) { throw "$case checks failed ($LASTEXITCODE) in $run" }
    }
    if ($KeepArtifacts) { Write-Output "Isolated test directory $run" }
}
