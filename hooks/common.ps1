# Shared helpers for Claude Code -> Visual Studio review tooling.
# State lives in <git-dir>/claude-review/ (never tracked by git):
#   snapshot.json        tracked dirty-file signatures + pre-turn blobs, taken when a prompt is submitted
#   pending.txt          files recorded by Edit/Write hooks during the current turn
#   preblobs.txt         rel<TAB>blob<TAB>ticks: content before Claude's first edit, for files the snapshot lacks
#   turns.jsonl          one change set per turn (read by the Claude Changes VS extension)
#   last-turn.json       files touched by the last turn that changed something
#   session-<id>.json    all files touched in a session
#   current-session.txt  id of the latest session that touched this repo
#   pinned.json          tabs pinned by the last /vs-review (closed on the next run)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

function Invoke-Git {
    param([string]$Dir, [string[]]$GitArgs, [string]$StdIn, [int]$TimeoutMs = -1)
    $psi = [Diagnostics.ProcessStartInfo]::new('git')
    $psi.WorkingDirectory = $Dir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = [bool]$StdIn
    if ($StdIn) { $psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false) }
    $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $psi.CreateNoWindow = $true
    # --no-optional-locks: read-only calls must not refresh .git/index (VS and the extension watch it).
    foreach ($a in @('--no-optional-locks', '-c', 'core.quotepath=false') + $GitArgs) { $psi.ArgumentList.Add($a) }
    $p = [Diagnostics.Process]::Start($psi)
    # Read both pipes before feeding stdin: git answers line by line and would block on a full stdout pipe.
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    if ($StdIn) {
        try { $p.StandardInput.Write($StdIn); $p.StandardInput.Close() } catch { }
    }
    if (-not $p.WaitForExit($TimeoutMs)) {
        try { $p.Kill($true) } catch { }
        return [pscustomobject]@{ Out = ''; Code = -1 }
    }
    $p.WaitForExit()
    [pscustomobject]@{ Out = $outTask.Result; Code = $p.ExitCode }
}

function Get-RepoInfo([string]$Path) {
    if (-not $Path) { return $null }
    $dir = if (Test-Path -LiteralPath $Path -PathType Container) { $Path } else { Split-Path -Parent $Path }
    while ($dir -and -not (Test-Path -LiteralPath $dir -PathType Container)) { $dir = Split-Path -Parent $dir }
    if (-not $dir) { return $null }
    $r = Invoke-Git $dir @('rev-parse', '--show-toplevel', '--absolute-git-dir')
    if ($r.Code -ne 0) { return $null }
    $lines = @($r.Out -split "`n" | Where-Object { $_.Trim() })
    if ($lines.Count -lt 2) { return $null }
    $root = [IO.Path]::GetFullPath($lines[0].Trim())
    $gitDir = [IO.Path]::GetFullPath($lines[1].Trim())
    [pscustomobject]@{ Root = $root; GitDir = $gitDir; StateDir = (Join-Path $gitDir 'claude-review') }
}

function ConvertTo-RelPath([string]$Root, [string]$Abs) {
    [IO.Path]::GetRelativePath($Root, [IO.Path]::GetFullPath($Abs)) -replace '\\', '/'
}

function ConvertTo-AbsPath([string]$Root, [string]$Rel) {
    [IO.Path]::GetFullPath([IO.Path]::Combine($Root, $Rel))
}

# Dirty files: case-insensitive hashtable rel -> XY status (untracked = '??').
# -TrackedOnly skips the untracked scan, which takes seconds in repos with 10000s of untracked files.
function Get-DirtyFiles([string]$Root, [switch]$TrackedOnly) {
    $map = [Collections.Hashtable]::new([StringComparer]::OrdinalIgnoreCase)
    $r = Invoke-Git $Root @('status', '--porcelain=v1', '-z', $(if ($TrackedOnly) { '-uno' } else { '-uall' }))
    if ($r.Code -ne 0) { return $map }
    $parts = $r.Out -split "`0"
    for ($i = 0; $i -lt $parts.Count; $i++) {
        $e = $parts[$i]
        if ($e.Length -lt 4) { continue }
        $xy = $e.Substring(0, 2)
        $map[$e.Substring(3)] = $xy
        if ($xy[0] -eq 'R' -or $xy[0] -eq 'C') { $i++ }   # skip the original path of a rename/copy
    }
    $map
}

function Get-FileSignature([string]$Abs, [string]$Status) {
    $fi = [IO.FileInfo]::new($Abs)
    if (-not $fi.Exists) { return "$Status|deleted" }
    "$Status|$($fi.Length)|$($fi.LastWriteTimeUtc.Ticks)"
}

# Store the current content of existing files as git blobs (unreferenced objects, pruned by gc later).
# Returns case-insensitive hashtable rel -> blob id.
function Save-Blobs([string]$Root, [string[]]$Rels, [int]$TimeoutMs = -1) {
    $map = [Collections.Hashtable]::new([StringComparer]::OrdinalIgnoreCase)
    # Skip missing and large files (> 5 MB: build output, databases) to keep the object store small.
    $existing = @($Rels | Where-Object {
            $fi = [IO.FileInfo]::new((ConvertTo-AbsPath $Root $_))
            $fi.Exists -and $fi.Length -le 5MB
        })
    if ($existing.Count -eq 0) { return $map }
    $r = Invoke-Git $Root @('hash-object', '-w', '--stdin-paths') -TimeoutMs $TimeoutMs -StdIn (($existing -join "`n") + "`n")
    if ($r.Code -eq 0) {
        $ids = @($r.Out -split "`n" | Where-Object { $_.Trim() })
        if ($ids.Count -eq $existing.Count) {
            for ($i = 0; $i -lt $ids.Count; $i++) { $map[$existing[$i]] = $ids[$i].Trim() }
            return $map
        }
    }
    if ($r.Code -eq -1) { return $map }   # timed out: no time for a retry
    # The batch fails as a whole when one file is locked (e.g. by Visual Studio): drop unreadable files, retry once.
    $readable = @($existing | Where-Object {
            try { $fs = [IO.File]::Open((ConvertTo-AbsPath $Root $_), 'Open', 'Read', 'ReadWrite'); $fs.Dispose(); $true } catch { $false }
        })
    if ($readable.Count -eq 0) { return $map }
    $r = Invoke-Git $Root @('hash-object', '-w', '--stdin-paths') -TimeoutMs $TimeoutMs -StdIn (($readable -join "`n") + "`n")
    $ids = @($r.Out -split "`n" | Where-Object { $_.Trim() })
    if ($r.Code -eq 0 -and $ids.Count -eq $readable.Count) {
        for ($i = 0; $i -lt $ids.Count; $i++) { $map[$readable[$i]] = $ids[$i].Trim() }
    }
    $map
}

# Session title (/rename) = last custom-title entry in the transcript.
function Get-SessionTitle([string]$TranscriptPath) {
    if (-not $TranscriptPath -or -not (Test-Path -LiteralPath $TranscriptPath)) { return '' }
    $m = Select-String -LiteralPath $TranscriptPath -Pattern '"type":"custom-title"' -SimpleMatch:$false | Select-Object -Last 1
    if (-not $m) { return '' }
    try { [string](($m.Line | ConvertFrom-Json).customTitle) } catch { '' }
}

function Read-JsonFile([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try { Get-Content -LiteralPath $Path -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable } catch { $null }
}

function Write-JsonFile([string]$Path, $Object) {
    $dir = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $dir)) { $null = New-Item -ItemType Directory -Force -Path $dir }
    $tmp = "$Path.$PID.tmp"
    ConvertTo-Json -InputObject $Object -Depth 6 | Set-Content -LiteralPath $tmp -Encoding utf8
    Move-Item -LiteralPath $tmp -Destination $Path -Force
}

# Append a line with retries: parallel PostToolUse hooks may race on the same file.
function Add-LineShared([string]$Path, [string]$Line) {
    $dir = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $dir)) { $null = New-Item -ItemType Directory -Force -Path $dir }
    $bytes = [Text.Encoding]::UTF8.GetBytes($Line + "`n")
    for ($try = 0; $try -lt 40; $try++) {
        try {
            $fs = [IO.FileStream]::new($Path, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::None)
            try { $fs.Write($bytes, 0, $bytes.Length) } finally { $fs.Dispose() }
            return
        } catch [IO.IOException] { Start-Sleep -Milliseconds 25 }
    }
}

# First changed line (new side) per file, from one 'git diff -U0' call.
# $DiffArgs examples: @('HEAD') for working tree vs HEAD, @('HEAD~1','HEAD') for a commit range.
function Get-FirstChangedLines([string]$Root, [string[]]$DiffArgs, [string[]]$Rels) {
    $map = [Collections.Hashtable]::new([StringComparer]::OrdinalIgnoreCase)
    if (-not $Rels -or $Rels.Count -eq 0) { return $map }
    $r = Invoke-Git $Root (@('diff', '-U0', '--no-color', '--no-ext-diff') + $DiffArgs + @('--') + $Rels)
    if ($r.Code -ne 0) { return $map }
    $cur = $null
    foreach ($line in $r.Out -split "`n") {
        if ($line.StartsWith('+++ ')) {
            $p = $line.Substring(4).Trim().Trim('"')
            $cur = if ($p -eq '/dev/null') { $null } elseif ($p.StartsWith('b/')) { $p.Substring(2) } else { $p }
        } elseif ($cur -and $line.StartsWith('@@') -and -not $map.ContainsKey($cur)) {
            if ($line -match '^@@ -\S+ \+(\d+)') { $map[$cur] = [Math]::Max(1, [int]$Matches[1]) }
        }
    }
    $map
}

function Get-StatusLabel([string]$XY) {
    if ($XY -eq '??') { return 'A' }
    $x = $XY[0]; $y = $XY[1]
    if ($x -eq 'R' -or $y -eq 'R') { return 'R' }
    if ($x -eq 'D' -or $y -eq 'D') { return 'D' }
    if ($x -eq 'A') { return 'A' }
    'M'
}

# Build the review list for a scope.
# Scopes: turn | session | uncommitted | last-commit | <rev> (e.g. HEAD~3 = changes from HEAD~3 to HEAD)
# Returns objects: Rel, Abs, Status, Line, Exists
function Get-ReviewList([pscustomobject]$Repo, [string]$Scope) {
    if (-not $Scope) { $Scope = 'turn' }
    $root = $Repo.Root
    $items = [Collections.Generic.List[object]]::new()
    $isCommitScope = $false
    $rels = [Collections.Generic.List[string]]::new()
    $status = [Collections.Hashtable]::new([StringComparer]::OrdinalIgnoreCase)

    switch -Regex ($Scope) {
        '^(turn|session|uncommitted)$' {
            $dirty = Get-DirtyFiles $root
            $candidates = switch ($Scope) {
                'turn' { $d = Read-JsonFile (Join-Path $Repo.StateDir 'last-turn.json'); if ($d) { @($d.files) } else { @() } }
                'session' { $s = Get-CurrentSessionData $Repo; if ($s) { @($s.files.Keys) } else { @() } }
                'uncommitted' { @($dirty.Keys) }
            }
            foreach ($rel in ($candidates | Sort-Object -Unique)) {
                if ($dirty.ContainsKey($rel) -and -not $status.ContainsKey($rel)) { $rels.Add($rel); $status[$rel] = $dirty[$rel] }
            }
            $diffArgs = @('HEAD')
        }
        default {
            $isCommitScope = $true
            if ($Scope -eq 'last-commit') {
                $r = Invoke-Git $root @('diff-tree', '--no-commit-id', '--name-status', '-r', '--root', '-z', 'HEAD')
                $diffArgs = @('HEAD~1', 'HEAD')
            } else {
                $r = Invoke-Git $root @('diff', '--name-status', '-z', $Scope, 'HEAD')
                $diffArgs = @($Scope, 'HEAD')
            }
            if ($r.Code -ne 0) { throw "git could not resolve '$Scope' in $root" }
            $parts = @($r.Out -split "`0" | Where-Object { $_ -ne '' })
            for ($i = 0; $i -lt $parts.Count; $i++) {
                $st = $parts[$i]
                if ($st -match '^[RC]') { $i += 2; $rel = $parts[$i] } else { $i++; $rel = $parts[$i] }
                $rels.Add($rel); $status[$rel] = "$($st[0]) "
            }
        }
    }

    $lines = Get-FirstChangedLines $root $diffArgs @($rels | Where-Object { $status[$_] -ne '??' })
    foreach ($rel in $rels) {
        $abs = ConvertTo-AbsPath $root $rel
        $line = if ($lines.ContainsKey($rel)) { $lines[$rel] } else { 1 }
        $items.Add([pscustomobject]@{
            Rel = $rel; Abs = $abs; Status = (Get-StatusLabel $status[$rel]); Line = $line
            Exists = (Test-Path -LiteralPath $abs -PathType Leaf); FromCommit = $isCommitScope
        })
    }
    , $items
}

function Get-CurrentSessionData([pscustomobject]$Repo) {
    $idFile = Join-Path $Repo.StateDir 'current-session.txt'
    if (-not (Test-Path -LiteralPath $idFile)) { return $null }
    $id = (Get-Content -LiteralPath $idFile -Raw).Trim()
    Read-JsonFile (Join-Path $Repo.StateDir "session-$id.json")
}
