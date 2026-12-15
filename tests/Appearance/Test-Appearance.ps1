[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
if ($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA) { throw 'Run this check outside of PureTune.' }
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).ProviderPath
$run = Join-Path $env:TEMP ('PureTune-Appearance-' + [guid]::NewGuid().ToString('N'))
$project = Join-Path $repo 'CloudLitePlayer\CloudLitePlayer.csproj'
$targets = Join-Path $PSScriptRoot 'Appearance.targets'
dotnet build $project -c Release --artifacts-path "$run\build" -p:NuGetAudit=false -v:q "-p:CustomBeforeMicrosoftCommonTargets=$targets" -p:OutputType=Exe -p:DisableWinExeOutputInference=true
if ($LASTEXITCODE) { throw "Test build failed ($LASTEXITCODE)" }
& "$run\build\bin\CloudLitePlayer\release\PureTune.exe" --data-dir "$run\samples" /NOLAUNCH
if ($LASTEXITCODE) { throw "Appearance checks failed ($LASTEXITCODE)" }
Write-Output "Test files and previews in $run\samples"
