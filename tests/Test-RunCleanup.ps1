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
} finally {
    $testDir = [IO.DirectoryInfo]::new($lab)
    if ($testDir.Parent.FullName.TrimEnd('\') -eq $parent.TrimEnd('\') -and $testDir.Name -eq $leaf -and
        !($testDir.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        !(Get-ChildItem -LiteralPath $lab -Recurse -Force -Attributes ReparsePoint)) {
        Remove-Item -LiteralPath $testDir.FullName -Recurse -Force
    }
}
