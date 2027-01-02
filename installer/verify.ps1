#Requires -Version 5.1
# Run from a Windows development machine after build.ps1.
[CmdletBinding()]
param([switch] $RequireHdr, [switch] $KeepArtifacts)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$settings=Join-Path $PSScriptRoot 'tools.local.json'
if(Test-Path -LiteralPath $settings){
    $tools=Get-Content -LiteralPath $settings -Raw -Encoding UTF8|ConvertFrom-Json
    $env:Path=($tools.paths -join ';')+';'+$env:Path
    foreach($key in @('GOPATH','DOTNET_ROOT','DOTNET_CLI_HOME','NUGET_PACKAGES')){
        if($tools.$key){[Environment]::SetEnvironmentVariable($key,$tools.$key,'Process')}
    }
}
$previous=$env:PURETUNE_TEST_BUNDLE
Push-Location $root
try{
    if((Test-Path -LiteralPath '.git') -and (Get-Command git -ErrorAction SilentlyContinue)){
        $revision= & git rev-parse --verify HEAD
        if($LASTEXITCODE -ne 0){throw 'Cannot identify verification source'}
        $changes= & git status --porcelain --untracked-files=normal
        if($LASTEXITCODE -ne 0){throw 'Cannot check verification source'}
        Write-Output "Verification source $revision dirty=$([bool]$changes)"
    }
    $line=(Get-Content -LiteralPath '.\dist\SHA256SUMS.txt' -Raw).Trim()
    $hex,$filename=$line -split '  ',2
    if($filename -notmatch '^PureTune-\d+\.\d+\.\d+-Setup-x64\.exe$'){throw 'Unexpected installer name'}
    $file=Get-Item -LiteralPath (Join-Path "$root\dist" $filename)
    if((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $hex){throw 'SHA-256 mismatch'}
    $ver=$file.VersionInfo
    $project=[xml][IO.File]::ReadAllText((Join-Path $root 'CloudLitePlayer\CloudLitePlayer.csproj'))
    $version=$project.SelectSingleNode('//PropertyGroup/Version').InnerText
    $product=if($project.SelectSingleNode('//PropertyGroup/Edition').InnerText -eq 'ultra'){
        $project.SelectSingleNode('//PropertyGroup/Product').InnerText
    }else{'PureTune'}
    if(!$product -or $ver.ProductName -ne $product -or !$ver.CompanyName -or !$ver.FileDescription -or !$ver.LegalCopyright){throw 'Invalid PE version resources'}
    if($filename -ne "PureTune-$version-Setup-x64.exe" -or $ver.ProductVersion -ne $version -or $ver.FileVersion -ne "$version.0"){throw 'Installer version does not match the project'}
    Write-Output "SHA-256 and version resources passed for $filename"
    foreach ($required in 'PureTune.exe','SetupHost.exe','Provision.exe') {
        if (!(Test-Path -LiteralPath "$PSScriptRoot\build\$required" -PathType Leaf)) {
            throw "Missing staged $required. Run build.ps1 first. Use verify.ps1 -KeepArtifacts to repeat verification."
        }
    }
    & .\tests\Invoke-TestRun.ps1 -Disposable -Suite PureTune-PackageChecks -KeepArtifacts:$KeepArtifacts -Action {
        param($run)
        & dotnet run --project .\tests\QueueChecks\QueueChecks.csproj -c Release --artifacts-path "$run\build" -p:NuGetAudit=false
        if($LASTEXITCODE -ne 0){throw 'Player regression tests failed'}
        Push-Location -LiteralPath "$root\installer\host"
        try {
            $env:PURETUNE_TEST_BUNDLE='1'
            & go test -count=1 -timeout 240s -v ./...
            if($LASTEXITCODE -ne 0){throw 'Package tests failed'}
        } finally {
            $env:PURETUNE_TEST_BUNDLE=$previous
            Pop-Location
        }
    }
    # Synthetic fixtures and fresh profiles. RequireHdr additionally rejects SDR-only validation.
    & .\tests\Background\Test-Background.ps1 -ArtworkOnly -KeepArtifacts:$KeepArtifacts
    & .\tests\Hdr\Test-Hdr.ps1 -BothPresentations -RequireHdr:$RequireHdr -KeepArtifacts:$KeepArtifacts
    if (!$KeepArtifacts -and (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -eq $hex) {
        & "$PSScriptRoot\Stage-Artifacts.ps1" -SetupHash $hex
    }
} finally {
    $env:PURETUNE_TEST_BUNDLE=$previous
    Pop-Location
}
