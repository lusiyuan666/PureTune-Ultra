#Requires -Version 5.1
# Only fresh runs of the named suite in this output root participate in retention.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('PureTune-Appearance','PureTune-Background','PureTune-Desktop',
        'PureTune-Hdr','PureTune-Preferences','PureTune-QQ-UI','PureTune-Text',
        'playlist-checks','PureTune-PackageChecks')]
    [string]$Suite,
    [Parameter(Mandatory)][scriptblock]$Action,
    [string]$OutputDirectory = [IO.Path]::GetTempPath(),
    [switch]$KeepArtifacts
)
$ErrorActionPreference = 'Stop'
$base = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$base = [IO.DirectoryInfo]::new($base).FullName
if ($base -ne [IO.Path]::GetPathRoot($base)) { $base = $base.TrimEnd('\','/') }
$stamp = '.puretune-completed-v1.json'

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

Assert-PlainPath $base
$volume = [IO.Path]::GetPathRoot($base)
if ($volume -match '^[A-Za-z]:\\$' -and [IO.DriveInfo]::new($volume).AvailableFreeSpace -lt 2GB) {
    throw "Less than 2 GiB available on $volume. Free space or select another test output drive."
}
[void][IO.Directory]::CreateDirectory($base)
$workspace = Join-Path $base ($Suite + '-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $workspace
Assert-RunPath $workspace
$tail = [Collections.Generic.Queue[string]]::new()
$status = 'failed'
try {
    & $Action $workspace 2>&1 | ForEach-Object {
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
        Assert-RunPath $workspace
        $null = Get-RunInventory $workspace
        if ($status -eq 'failed') {
            [IO.File]::WriteAllLines((Join-Path $workspace 'test-failure.log'), $tail.ToArray())
            Write-Warning "Test failed. Diagnostics in $workspace"
        }
        if (!$KeepArtifacts) {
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
            $result = Get-RunInventory $workspace
            $record = $result | Select-Object Path,Bytes,Digest,@{Name='Status';Expression={$status}}
            [IO.File]::WriteAllText((Join-Path $workspace $stamp), ($record | ConvertTo-Json -Compress))
            Remove-ExpiredRuns $status
        } else { Write-Output "Full test output retained in $workspace" }
    } catch { Write-Warning "Test cleanup skipped for $workspace. $_" }
}
