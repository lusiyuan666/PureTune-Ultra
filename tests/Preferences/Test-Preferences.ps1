param([switch]$Visible, [switch]$KeepArtifacts)
$ErrorActionPreference = 'Stop'
if ($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA) { throw 'Run outside PureTune' }
$project = Join-Path $PSScriptRoot '..\..\CloudLitePlayer\CloudLitePlayer.csproj'
& "$PSScriptRoot\..\Invoke-TestRun.ps1" -Disposable -Suite PureTune-Preferences -KeepArtifacts:$KeepArtifacts -Action {
    param($run)
    $targets = Join-Path $PSScriptRoot 'Preferences.targets'
    dotnet build $project -c Release --artifacts-path "$run\build" -p:NuGetAudit=false -v:q "-p:CustomBeforeMicrosoftCommonTargets=$targets" -p:OutputType=Exe -p:DisableWinExeOutputInference=true
    if ($LASTEXITCODE) { throw "Build failed ($LASTEXITCODE)" }
    if ($KeepArtifacts) { Write-Output "Test output $run\samples" }
    $arguments = @('--data-dir',"$run\samples",'/NOLAUNCH')
    if ($Visible) { $arguments += '--visible' }
    & "$run\build\bin\CloudLitePlayer\release\PureTune.exe" @arguments
    if ($LASTEXITCODE) { throw "Test failed ($LASTEXITCODE)" }
}
