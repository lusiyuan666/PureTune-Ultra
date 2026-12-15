[CmdletBinding()]
param([Parameter(Mandatory)][string]$Repository)
$ErrorActionPreference='Stop'
if($env:PURETUNE_LAUNCHER -or $env:PURETUNE_DATA){throw 'Run this check outside of PureTune.'}
$repo = (Resolve-Path -LiteralPath $Repository).ProviderPath
$run=Join-Path $env:TEMP ("PureTune-Text-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
$targets=Join-Path $PSScriptRoot 'Font.targets'
$project=Join-Path $repo 'CloudLitePlayer\CloudLitePlayer.csproj'
dotnet build $project -c Release --artifacts-path "$run\build" -p:NuGetAudit=false -v:q "-p:CustomBeforeMicrosoftCommonTargets=$targets" -p:OutputType=Exe -p:DisableWinExeOutputInference=true
if($LASTEXITCODE){throw 'Text rendering checks failed to build.'}
& "$run\build\bin\CloudLitePlayer\release\PureTune.exe" --data-dir "$run\samples"
if($LASTEXITCODE){throw 'Text diagnostic failed.'}
Write-Output "Output directory: $run\samples"
