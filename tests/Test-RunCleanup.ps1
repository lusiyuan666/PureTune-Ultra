# Small isolated regression suite for tests/Invoke-TestRun.ps1. No build required.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$runner = Join-Path $PSScriptRoot 'Invoke-TestRun.ps1'
$parent = [IO.DirectoryInfo]::new([IO.Path]::GetTempPath()).FullName
$leaf = 'pt-cleanup-check-' + [guid]::NewGuid().ToString('N')
$lab = (New-Item -ItemType Directory -Path (Join-Path $parent $leaf)).FullName
$root = Join-Path $lab 'test output'
$suite = 'PureTune-Preferences'
$stamp = '.puretune-completed-v1.json'
function Assert-Check($Ok, $Label) {
    if (!$Ok) { throw "FAIL $Label" }
    Write-Output "PASS $Label"
}
function New-FakeBuild([string]$Path) {
    [void][IO.Directory]::CreateDirectory("$Path\build\bin")
    [void][IO.Directory]::CreateDirectory("$Path\build\obj")
    [IO.File]::WriteAllText("$Path\build\bin\example.dll",'test')
    [IO.File]::WriteAllText("$Path\preview.txt",'preview')
}
function Get-Completed([string]$State) {
    foreach ($dir in Get-ChildItem -LiteralPath $root -Directory) {
        $file = Join-Path $dir.FullName $stamp
        if ([IO.File]::Exists($file) -and ([IO.File]::ReadAllText($file) | ConvertFrom-Json).Status -eq $State) {
            $dir.FullName
        }
    }
}
try {
    $options = @{OutputDirectory=$root;Suite=$suite}
    $action = {param($run) New-FakeBuild $run; $run}
    $edited = & $runner @options -Action $action
    Assert-Check ((Test-Path -LiteralPath "$edited\preview.txt") -and !(Test-Path -LiteralPath "$edited\build")) 'discard compilation, keep preview'
    [IO.File]::WriteAllText("$edited\added.txt",'manual')
    $unmarked = Join-Path $root ($suite + '-' + [guid]::NewGuid().ToString('N'))
    New-FakeBuild $unmarked
    $null = & $runner @options -KeepArtifacts -Action {param($run) New-FakeBuild $run}
    $full = @(Get-ChildItem -LiteralPath $root -Directory | Where-Object { $_.FullName -ne $unmarked -and [IO.Directory]::Exists("$($_.FullName)\build") })
    $first = & $runner @options -Action $action
    1..3 | ForEach-Object { $null = & $runner @options -Action $action }
    Assert-Check (!(Test-Path -LiteralPath $first) -and @(Get-Completed passed).Count -eq 3) 'expire old unmodified results only'
    Assert-Check ((Test-Path -LiteralPath "$edited\added.txt") -and (Test-Path -LiteralPath "$unmarked\build")) 'protect edited and unmarked directories'
    Assert-Check ($full.Count -eq 1 -and [IO.File]::Exists("$($full[0].FullName)\build\bin\example.dll")) 'keep artifacts on request'
    foreach ($n in 1..3) {
        $caught = $false
        try {
            $null = & $runner @options -Action {
                param($run)
                New-FakeBuild $run
                'fixture diagnostics'
                throw 'intentional test failure'
            } -WarningAction SilentlyContinue
        } catch { $caught = $_.Exception.Message -eq 'intentional test failure' }
        Assert-Check $caught "propagate failure $n"
    }
    $failed = @(Get-Completed failed)
    Assert-Check ($failed.Count -eq 2 -and @(Get-Completed passed).Count -eq 3) 'independent pass and failure retention'
    foreach ($path in $failed) {
        $log = [IO.File]::ReadAllText("$path\test-failure.log")
        Assert-Check ($log -match 'fixture diagnostics' -and $log -match 'intentional test failure' -and !(Test-Path -LiteralPath "$path\build")) 'preserve failure evidence without binaries'
    }
    $playlist = & $runner -OutputDirectory $root -Suite playlist-checks -Action {
        param($run)
        foreach ($name in 'window','regression') { [void][IO.Directory]::CreateDirectory("$run\$name\obj") }
        $run
        return
    }
    Assert-Check (!(Test-Path -LiteralPath "$playlist\window") -and !(Test-Path -LiteralPath "$playlist\regression")) 'clean both build roots on early return'
    $other = & $runner @options -Action {
        param($run)
        New-FakeBuild $run
        [IO.File]::WriteAllText("$run\build\unexpected.txt",'manual')
        $run
    } -WarningAction SilentlyContinue
    Assert-Check ((Test-Path -LiteralPath "$other\build\unexpected.txt") -and !(Test-Path -LiteralPath "$other\$stamp")) 'protect unexpected contents'
    if ([IO.Path]::DirectorySeparatorChar -eq '\') {
        $outside = (New-Item -ItemType Directory -Path "$lab\unrelated").FullName
        [IO.File]::WriteAllText("$outside\important.txt",'unchanged')
        $linked = & $runner @options -Action {
            param($run)
            New-FakeBuild $run
            $null = New-Item -ItemType Junction -Path "$run\build\bin\link" -Target $outside
            $run
        } -WarningAction SilentlyContinue
        $junction = "$linked\build\bin\link"
        Assert-Check ((Test-Path -LiteralPath $junction) -and !(Test-Path -LiteralPath "$linked\$stamp") -and [IO.File]::ReadAllText("$outside\important.txt") -eq 'unchanged') 'refuse nested junctions'
        if (([IO.File]::GetAttributes($junction) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            [IO.Directory]::Delete($junction)
        }
    }
    $isolated = Join-Path $lab 'isolated runs'
    $scratchArgs = @{ Suite='PureTune-Lab'; OutputDirectory=$isolated }
    $before = @{}
    $keys = 'ArtifactsPath','TEMP','TMP','TMPDIR','GOCACHE','ZIG_GLOBAL_CACHE_DIR','ZIG_LOCAL_CACHE_DIR','NODE_COMPILE_CACHE','NUGET_SCRATCH','UseSharedCompilation','MSBUILDDISABLENODEREUSE','DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER'
    foreach ($key in $keys) { $before[$key] = [Environment]::GetEnvironmentVariable($key,'Process') }
    $fixtures = {
        param($run)
        New-FakeBuild $run
        foreach ($file in 'previews\frame.png','profile\font.otf','fixtures\silence.wav','logs\frames.etl') {
            $item = Join-Path $run $file
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($item))
            [IO.File]::WriteAllText($item,'generated')
        }
        foreach ($key in 'ArtifactsPath','GOCACHE','ZIG_GLOBAL_CACHE_DIR','ZIG_LOCAL_CACHE_DIR','NODE_COMPILE_CACHE','NUGET_SCRATCH','TEMP','TMP','TMPDIR') {
            $target = [Environment]::GetEnvironmentVariable($key,'Process')
            if (!$target.StartsWith("$run\",[StringComparison]::OrdinalIgnoreCase)) { throw "Unmanaged $key" }
            [void][IO.Directory]::CreateDirectory($target)
            [IO.File]::WriteAllText("$target\cache.bin",'generated')
        }
        $run
    }
    $scratchPath = & $runner @scratchArgs -Action $fixtures
    $summary = Join-Path (Split-Path $scratchPath -Parent) $stamp
    Assert-Check (!(Test-Path -LiteralPath $scratchPath) -and (Get-Item -LiteralPath $summary -Force).Length -lt 1024) 'discard disposable samples, previews, recordings, fonts and caches'
    $fullWork = @(& $runner @scratchArgs -KeepArtifacts -Action $fixtures)[0]
    $sawFailure = $false
    try {
        & $runner @scratchArgs -Action {
            param($run)
            $null = & $fixtures $run
            1..260 | ForEach-Object { 'line' + $_ }
            throw 'deliberate error'
        } -WarningAction SilentlyContinue | Out-Null
    } catch { $sawFailure = $_.Exception.Message -eq 'deliberate error' }
    $logFile = @(Get-ChildItem -LiteralPath $isolated -Filter 'test-failure.log' -Recurse -File)
    Assert-Check ($sawFailure -and $logFile.Count -eq 1 -and
        !(Test-Path -LiteralPath "$($logFile[0].DirectoryName)\work") -and
        [IO.File]::ReadAllText($logFile[0].FullName) -match 'line260' -and
        [IO.File]::ReadAllText($logFile[0].FullName) -notmatch 'line59\b') 'discard failed work but keep bounded diagnostic tail and error'
    foreach ($key in $keys) {
        if ([Environment]::GetEnvironmentVariable($key,'Process') -cne $before[$key]) { throw "Leaked $key" }
    }
    Assert-Check $true 'restore process settings after success and failure'
    $null = & $runner @scratchArgs -Action {
        param($run)
        [IO.File]::WriteAllText("$run\active.dat",'active')
        $null = & $runner @scratchArgs -Action $fixtures
        if (![IO.File]::Exists("$run\active.dat") -or $env:TEMP -ne "$run\t") { throw 'Active test damaged' }
    }
    Assert-Check $true 'active lease and nested environment survive overlapping runs'
    $held = [Collections.Generic.List[IO.FileStream]]::new()
    try {
        $locked = & $runner @scratchArgs -Action {
            param($run)
            $held.Add([IO.File]::Open("$run\busy.tmp",'CreateNew','Write','None'))
            $run
        } -WarningAction SilentlyContinue
        Assert-Check (Test-Path -LiteralPath "$locked\busy.tmp") 'defer cleanup while a child holds a file'
    } finally { foreach ($stream in $held) { $stream.Dispose() } }
    $otherDir = Join-Path $isolated ('PureTune-Lab-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory("$otherDir\work")
    [IO.File]::WriteAllText("$otherDir\work\mine.txt",'manual')
    [IO.File]::WriteAllText("$otherDir\.puretune-running-v2.json",'{"Kind":"PureTune-Disposable-v2","Suite":"PureTune-Lab","Path":"mismatch"}')
    $null = & $runner @scratchArgs -Action $fixtures
    Assert-Check (!(Test-Path -LiteralPath $locked)) 'next run reclaims released test files'
    Assert-Check ((Test-Path -LiteralPath "$otherDir\work\mine.txt") -and
        (Test-Path -LiteralPath "$fullWork\fixtures\silence.wav")) 'protect mismatched marker and explicit retention'
    if ([IO.Path]::DirectorySeparatorChar -eq '\') {
        $withLink = & $runner @scratchArgs -Action {
            param($run)
            $null = New-Item -ItemType Junction -Path "$run\external" -Target $outside
            $run
        } -WarningAction SilentlyContinue
        $null = & $runner @scratchArgs -Action $fixtures -WarningAction SilentlyContinue
        Assert-Check ((Test-Path -LiteralPath "$withLink\external") -and
            [IO.File]::ReadAllText("$outside\important.txt") -eq 'unchanged') 'refuse linked disposable work on finish and recovery'
        [IO.Directory]::Delete("$withLink\external")
    }

    # Exercise stage cleanup in an isolated imitation of the installer directory.
    $stagingTool = Join-Path $lab 'installer\Stage-Artifacts.ps1'
    $stageDir = Join-Path $lab 'installer\build'
    [void][IO.Directory]::CreateDirectory("$stageDir\release")
    Copy-Item -LiteralPath "$PSScriptRoot\..\installer\Stage-Artifacts.ps1" -Destination $stagingTool
    $testHash = 'a' * 64
    foreach ($name in 'PureTune.exe','SetupHost.exe','Provision.exe','release\PureTune.exe','unrelated.exe') {
        [IO.File]::WriteAllText("$stageDir\$name",'sample')
    }
    & $stagingTool -SetupHash $testHash
    Assert-Check (Test-Path -LiteralPath "$stageDir\PureTune.exe") 'unmarked staging is not disposable'
    & $stagingTool -SetupHash $testHash -Seal
    & $stagingTool -SetupHash ('b' * 64) -WarningAction SilentlyContinue
    Assert-Check (Test-Path -LiteralPath "$stageDir\SetupHost.exe") 'refuse mismatched installer'
    [IO.File]::WriteAllText("$stageDir\Provision.exe",'modified')
    & $stagingTool -SetupHash $testHash -WarningAction SilentlyContinue
    Assert-Check (Test-Path -LiteralPath "$stageDir\PureTune.exe") 'refuse changed inputs before removing any binaries'
    & $stagingTool -SetupHash $testHash -Seal
    & $stagingTool -SetupHash $testHash
    Assert-Check (!(Test-Path -LiteralPath "$stageDir\SetupHost.exe") -and
        (Test-Path -LiteralPath "$stageDir\release\PureTune.exe") -and
        (Test-Path -LiteralPath "$stageDir\unrelated.exe")) 'preserve external player and unrelated files'

} finally {
    $testDir = [IO.DirectoryInfo]::new($lab)
    if ($testDir.Parent.FullName.TrimEnd('\') -eq $parent.TrimEnd('\') -and $testDir.Name -eq $leaf -and
        !($testDir.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        !(Get-ChildItem -LiteralPath $lab -Recurse -Force -Attributes ReparsePoint)) {
        Remove-Item -LiteralPath $testDir.FullName -Recurse -Force
    }
}
