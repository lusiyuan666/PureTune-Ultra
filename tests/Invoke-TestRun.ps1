#Requires -Version 5.1
# Only fresh runs of the named suite in this output root participate in retention.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('PureTune-Appearance','PureTune-Background','PureTune-Desktop',
        'PureTune-Hdr','PureTune-Preferences','PureTune-QQ-UI','PureTune-Text',
        'playlist-checks','PureTune-PackageChecks','PureTune-Build','PureTune-Decoders','PureTune-Lab')]
    [string]$Suite,
    [Parameter(Mandatory)][scriptblock]$Action,
    [string]$OutputDirectory = [IO.Path]::GetTempPath(),
    [switch]$Disposable,
    [switch]$KeepArtifacts
)
$ErrorActionPreference = 'Stop'
$base = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$base = [IO.DirectoryInfo]::new($base).FullName
if ($base -ne [IO.Path]::GetPathRoot($base)) { $base = $base.TrimEnd('\','/') }
$stamp = '.puretune-completed-v1.json'

$running = '.puretune-running-v2.json'
if ($Suite -eq 'PureTune-Lab') { $Disposable = $true }

function Assert-PlainPath([string]$Path) {
    for ($dir = [IO.DirectoryInfo]::new($Path); $null -ne $dir; $dir = $dir.Parent) {
        if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing linked test path $dir"
        }
    }
}

function Assert-RunPath([string]$Path) {
    $dir = [IO.DirectoryInfo]::new($Path)
    if (!$dir.Exists -or $dir.Parent.FullName -ne $base -or
        $dir.Name -notmatch ('^' + [regex]::Escape($Suite) + '-[0-9a-f]{32}$')) {
        throw "Invalid test root $Path"
    }
    Assert-PlainPath $Path
}

# Refuse links at any depth. Seal the retained paths, sizes and timestamps so
# editing a preview or adding files opts that directory out of automatic expiry.
function Get-RunInventory([string]$Path) {
    Assert-RunPath $Path
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($Path))
    $entries = [Collections.Generic.List[string]]::new()
    [long]$bytes = 0
    while ($pending.Count) {
        foreach ($entry in $pending.Pop().EnumerateFileSystemInfos()) {
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Refusing linked item $($entry.FullName)"
            }
            $name = $entry.FullName.Substring($Path.Length + 1)
            if ($entry -is [IO.DirectoryInfo]) {
                $pending.Push($entry)
                $entries.Add("D|$name")
            } elseif ($name -ne $stamp) {
                $bytes += $entry.Length
                $entries.Add("F|$name|$($entry.Length)|$($entry.LastWriteTimeUtc.Ticks)")
            }
        }
    }
    $entries.Sort([StringComparer]::Ordinal)
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $buffer = [Text.Encoding]::UTF8.GetBytes(($entries -join [char]10))
        $digest = [Convert]::ToBase64String($hash.ComputeHash($buffer))
    } finally { $hash.Dispose() }
    [pscustomobject]@{Path=$Path; Bytes=$bytes; Digest=$digest}
}

function Remove-ExpiredRuns([string]$Status) {
    $pattern = '^' + [regex]::Escape($Suite) + '-[0-9a-f]{32}$'
    $completed = foreach ($dir in [IO.DirectoryInfo]::new($base).EnumerateDirectories("$Suite-*")) {
        if ($dir.Name -notmatch $pattern -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        $marker = [IO.FileInfo]::new((Join-Path $dir.FullName $stamp))
        if (!$marker.Exists -or $marker.Length -gt 8192 -or
            ($marker.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        try {
            $record = [IO.File]::ReadAllText($marker.FullName) | ConvertFrom-Json
            if ($record.Path -ceq $dir.FullName -and $record.Status -eq $Status -and $record.Digest) {
                [pscustomobject]@{Time=$marker.LastWriteTimeUtc; Record=$record}
            }
        } catch { continue }
    }
    # Always retain the newest result of each kind. Allow one more within budget.
    [long]$total = 0
    $number = 0
    foreach ($item in ($completed | Sort-Object Time -Descending)) {
        $number++
        $record = $item.Record
        $total += [long]$record.Bytes
        if ($number -eq 1 -or ($number -le 2 -and $total -le 128MB)) { continue }
        try {
            $snapshot = Get-RunInventory $record.Path
            if ($snapshot.Digest -cne $record.Digest) { continue }
            Assert-RunPath $record.Path
            Remove-Item -LiteralPath $record.Path -Recurse -Force
        } catch { Write-Warning "Kept older test output. $_" }
    }
}

# An exclusive handle keeps the current run out of recovery, even during cleanup.
# The record is a path binding, never a source of paths to remove.
function Remove-RunWork([string]$Path) {
    $scratch = Join-Path $Path 'work'
    for ($attempt = 0; ; $attempt++) {
        try {
            $null = Get-RunInventory $Path
            if ([IO.Directory]::Exists($scratch)) {
                Assert-PlainPath $scratch
                Remove-Item -LiteralPath $scratch -Force -Recurse -ErrorAction Stop
            }
            return
        } catch {
            if ($attempt -ge 2) { throw }
            Start-Sleep -Milliseconds (200 * ($attempt + 1))
        }
    }
}

function Repair-InterruptedRuns {
    foreach ($dir in [IO.DirectoryInfo]::new($base).EnumerateDirectories("$Suite-*")) {
        if ($dir.Name -notmatch ('^' + [regex]::Escape($Suite) + '-[0-9a-f]{32}$') -or
            ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        $marker = [IO.FileInfo]::new((Join-Path $dir.FullName $running))
        if (!$marker.Exists -or $marker.Length -gt 8192 -or
            ($marker.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            [IO.File]::Exists((Join-Path $dir.FullName $stamp))) { continue }
        try {
            Assert-RunPath $dir.FullName
            $handle = $marker.Open('Open','Read','None')
        } catch { continue } # existing owner, or inaccessible directory
        try {
            $reader = [IO.StreamReader]::new($handle)
            $record = $reader.ReadToEnd() | ConvertFrom-Json
            if ($record.Path -cne $dir.FullName -or $record.Suite -cne $Suite -or
                $record.Kind -cne 'PureTune-Disposable-v2') { continue }
            Remove-RunWork $dir.FullName
        } catch {
            Write-Warning "Could not recover $dir. $_"
            continue
        } finally { $handle.Dispose() }
        try {
            Assert-RunPath $dir.FullName
            Remove-Item -LiteralPath $marker.FullName -Force
            if (!$dir.GetFileSystemInfos().Count) { [IO.Directory]::Delete($dir.FullName) }
        } catch { Write-Warning "Retained interrupted run metadata in $dir. $_" }
    }
}

function Set-RunEnvironment([string]$Path, [hashtable]$Saved) {
    # Keep dependency stores (NuGet, GOPATH) and user data outside this lifecycle.
    $vars = @{
        TEMP="$Path\t"; TMP="$Path\t"; TMPDIR="$Path\t"
        GOCACHE="$Path\go"; ZIG_GLOBAL_CACHE_DIR="$Path\zig"; ZIG_LOCAL_CACHE_DIR="$Path\zig-local"
        NODE_COMPILE_CACHE="$Path\node"; NUGET_SCRATCH="$Path\nuget-tmp"
        MSBUILDDISABLENODEREUSE='1'; UseSharedCompilation='false'; DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER='1'
    }
    # Ad hoc .NET 8+ probes also default to the managed directory without CLI flags.
    if ($Suite -eq 'PureTune-Lab') { $vars['ArtifactsPath'] = "$Path\build" }
    [void][IO.Directory]::CreateDirectory($vars.TEMP)
    foreach ($key in $vars.Keys) {
        $Saved[$key] = [Environment]::GetEnvironmentVariable($key,'Process')
        [Environment]::SetEnvironmentVariable($key,$vars[$key],'Process')
    }
}

Assert-PlainPath $base
[void][IO.Directory]::CreateDirectory($base)
if ($Disposable) { Repair-InterruptedRuns }
$volume = [IO.Path]::GetPathRoot($base)
if ($volume -match '^[A-Za-z]:\\$' -and [IO.DriveInfo]::new($volume).AvailableFreeSpace -lt 2GB) {
    throw "Less than 2 GiB available on $volume. Free space or select another test output drive."
}
$workspace = Join-Path $base ($Suite + '-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $workspace
Assert-RunPath $workspace
$tail = [Collections.Generic.Queue[string]]::new()
$savedVars = @{}
$lease = $null
$status = 'failed'
try {
    $actionPath = $workspace
    if ($Disposable) {
        if (!$KeepArtifacts) {
            $leasePath = Join-Path $workspace $running
            $lease = [IO.File]::Open($leasePath,'CreateNew','ReadWrite','None')
            $info = @{Kind='PureTune-Disposable-v2';Path=$workspace;Suite=$Suite} | ConvertTo-Json -Compress
            $bytes = [Text.Encoding]::UTF8.GetBytes($info)
            $lease.Write($bytes,0,$bytes.Length)
            $lease.Flush()
        }
        $actionPath = Join-Path $workspace 'work'
        [void][IO.Directory]::CreateDirectory($actionPath)
        Set-RunEnvironment $actionPath $savedVars
    }
    & $Action $actionPath 2>&1 | ForEach-Object {
        $line = [string]$_
        $tail.Enqueue($line.Substring(0, [Math]::Min(2048, $line.Length)))
        if ($tail.Count -gt 200) { [void]$tail.Dequeue() }
        if ($_ -is [Management.Automation.ErrorRecord]) {
            Write-Error -ErrorRecord $_ -ErrorAction Continue
        } else { $_ }
    }
    $status = 'passed'
} catch {
    $tail.Enqueue($_.Exception.Message)
    $tail.Enqueue($_.ScriptStackTrace)
    throw
} finally {
    try {
        foreach ($key in $savedVars.Keys) {
            if ($null -eq $savedVars[$key]) {
                Remove-Item -LiteralPath "Env:$key" -ErrorAction SilentlyContinue
            } else {
                [Environment]::SetEnvironmentVariable($key,$savedVars[$key],'Process')
            }
        }
        Assert-RunPath $workspace
        if ($Disposable -and !$KeepArtifacts) {
            Remove-RunWork $workspace
            $lease.Dispose()
            Remove-Item -LiteralPath $leasePath -Force
        } else {
            $null = Get-RunInventory $workspace
        }
        if ($status -eq 'failed') {
            [IO.File]::WriteAllLines((Join-Path $workspace 'test-failure.log'), $tail.ToArray())
            Write-Warning "Test failed. Diagnostics in $workspace"
        }
        if (!$KeepArtifacts) {
            if (!$Disposable) {
                $names = if ($Suite -eq 'playlist-checks') { 'regression','window' } else { 'build' }
                foreach ($name in $names) {
                    $path = Join-Path $workspace $name
                    if (![IO.Directory]::Exists($path)) { continue }
                    if (Get-ChildItem -LiteralPath $path -Force | Where-Object { !$_.PSIsContainer -or $_.Name -notin 'bin','obj' }) {
                        throw "Unexpected contents in $path"
                    }
                    Assert-PlainPath $path
                    Remove-Item -LiteralPath $path -Recurse -Force
                }
            } elseif (Get-ChildItem -LiteralPath $workspace -Force | Where-Object { $_.Name -ne 'test-failure.log' }) {
                throw 'Unexpected files outside work; not marking for expiry'
            }
            $result = Get-RunInventory $workspace
            $record = $result | Select-Object Path,Bytes,Digest,@{Name='Status';Expression={$status}}
            [IO.File]::WriteAllText((Join-Path $workspace $stamp), ($record | ConvertTo-Json -Compress))
            Remove-ExpiredRuns $status
        } else { Write-Output "Full test output retained in $workspace" }
    } catch { Write-Warning "Test cleanup skipped for $workspace. $_" }
    finally { if ($null -ne $lease) { $lease.Dispose() } }
}
