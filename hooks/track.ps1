# Claude Code hook: tracks which files Claude touched, per turn and per session.
#   UserPromptSubmit -> track.ps1 -Mode Snapshot
#   PostToolUse (Edit|Write|MultiEdit|NotebookEdit) -> track.ps1 -Mode Record
#   Stop -> track.ps1 -Mode Finalize
# Never fails the hook: all errors are logged to ~/.claude/vs-review/track.log.
param([Parameter(Mandatory)][ValidateSet('Snapshot', 'Record', 'Finalize')][string]$Mode)

. (Join-Path $PSScriptRoot 'common.ps1')
$logFile = Join-Path $PSScriptRoot 'track.log'
$sessionsDir = Join-Path $PSScriptRoot 'sessions'   # session id -> list of repo roots touched
$clock = [Diagnostics.Stopwatch]::StartNew()
$BudgetMs = 20000          # the UserPromptSubmit hook is killed after 30 s
$MaxBlobs = 2000

try {
    $raw = [Console]::In.ReadToEnd()
    $hook = if ($raw) { $raw | ConvertFrom-Json -AsHashtable } else { @{} }
    $sessionId = [string]$hook['session_id']
    $cwd = [string]$hook['cwd']
    if (-not $sessionId) { $sessionId = 'unknown' }
    $sessionReposFile = Join-Path $sessionsDir "$sessionId.txt"

    # Snapshot (synchronous, before Claude starts) covers tracked dirty files only, plus untracked files Claude
    # touched in earlier sets: listing untracked files takes seconds in repos with build output (10000s of files).
    # Signatures detect what changed during the turn; blobs keep the pre-turn content so the VS extension can
    # diff "before this turn". Untracked files created or changed during the turn are found by Finalize through
    # their timestamps (>= untrackedSince); Record saves the pre-edit content of files the snapshot lacks.
    function Get-KnownUntracked([pscustomobject]$Repo, [hashtable]$Dirty) {
        $known = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $turns = Join-Path $Repo.StateDir 'turns.jsonl'
        if (Test-Path -LiteralPath $turns) {
            foreach ($line in (Get-Content -LiteralPath $turns -Tail 200 -Encoding utf8)) {
                try { foreach ($f in ($line | ConvertFrom-Json).files) { if ($f.status -eq '??') { $null = $known.Add([string]$f.rel) } } } catch { }
            }
        }
        @($known | Where-Object { -not $Dirty.ContainsKey($_) -and [IO.File]::Exists((ConvertTo-AbsPath $Repo.Root $_)) })
    }

    function Save-Snapshot([pscustomobject]$Repo) {
        if ($Mode -ne 'Snapshot') { $clock.Restart() }   # Finalize is async: give each re-save its own budget
        $since = [DateTime]::UtcNow.Ticks
        $dirty = Get-DirtyFiles $Repo.Root -TrackedOnly
        foreach ($rel in (Get-KnownUntracked $Repo $dirty)) { $dirty[$rel] = '??' }
        $entries = @{}
        foreach ($rel in $dirty.Keys) { $entries[$rel] = Get-FileSignature (ConvertTo-AbsPath $Repo.Root $rel) $dirty[$rel] }
        # Stop saving blobs when the budget is spent: the diff then falls back to HEAD.
        $left = $BudgetMs - [int]$clock.ElapsedMilliseconds
        $blobs = if ($left -gt 1000) { Save-Blobs $Repo.Root @($dirty.Keys | Select-Object -First $MaxBlobs) -TimeoutMs $left } else { @{} }
        Write-JsonFile (Join-Path $Repo.StateDir 'snapshot.json') @{
            session = $sessionId; time = (Get-Date).ToString('o'); untrackedSince = $since; entries = $entries; blobs = $blobs
        }
    }

    # Untracked file created or modified after the snapshot (creation time catches copies that keep their mtime).
    function Test-ChangedSince([string]$Abs, [long]$Since) {
        $fi = [IO.FileInfo]::new($Abs)
        $fi.Exists -and ($fi.LastWriteTimeUtc.Ticks -ge $Since -or $fi.CreationTimeUtc.Ticks -ge $Since)
    }

    # Base of a touched file for the "before turn" diff: snapshot blob | pre-edit blob | HEAD | empty.
    function Get-TurnBase($Snap, [string]$Rel, [string]$StatusNow, [hashtable]$Pre) {
        $inSnap = $Snap -and $Snap['entries'] -and $Snap['entries'].ContainsKey($Rel)
        if ($inSnap -and $Snap['blobs'] -and $Snap['blobs'].ContainsKey($Rel)) { return [string]$Snap['blobs'][$Rel] }
        if ($inSnap -and [string]$Snap['entries'][$Rel] -like '*|deleted') { return 'empty' }   # did not exist before the turn
        if ($Pre.ContainsKey($Rel)) { return [string]$Pre[$Rel] }
        if ($inSnap) { return 'HEAD' }    # content could not be saved (locked / too large): best available approximation
        if (-not $StatusNow -or $StatusNow -eq '??' -or $StatusNow[0] -eq 'A' -or $StatusNow[0] -eq 'R' -or $StatusNow[0] -eq 'C') { return 'empty' }
        'HEAD'
    }

    switch ($Mode) {
        'Snapshot' {
            $repo = Get-RepoInfo $cwd
            if ($repo) {
                Save-Snapshot $repo
                Add-LineShared $sessionReposFile $repo.Root
            }
        }
        'Record' {
            $ti = $hook['tool_input']
            $file = if ($ti) { [string]($ti['file_path'] ?? $ti['notebook_path']) } else { '' }
            if ($file) {
                if (-not [IO.Path]::IsPathRooted($file) -and $cwd) { $file = Join-Path $cwd $file }
                $repo = Get-RepoInfo $file
                if ($repo) {
                    $rel = ConvertTo-RelPath $repo.Root $file
                    Add-LineShared (Join-Path $repo.StateDir 'pending.txt') $rel
                    Add-LineShared $sessionReposFile $repo.Root
                    # Content before the edit, for files the snapshot did not save (e.g. untracked ones).
                    $resp = $hook['tool_response']
                    $orig = if ($resp -is [Collections.IDictionary]) { $resp['originalFile'] } else { $null }
                    if ($orig -is [string]) {
                        $snap = Read-JsonFile (Join-Path $repo.StateDir 'snapshot.json')
                        $inSnap = $snap -and $snap['session'] -eq $sessionId -and $snap['blobs'] -and $snap['blobs'].ContainsKey($rel)
                        $preFile = Join-Path $repo.StateDir 'preblobs.txt'
                        $already = (Test-Path -LiteralPath $preFile) -and
                            @(Get-Content -LiteralPath $preFile -Encoding utf8 | Where-Object { $_.Split("`t")[0] -eq $rel }).Count -gt 0
                        if (-not $inSnap -and -not $already) {
                            $blob = 'empty'
                            if ($orig.Length -gt 0) {
                                $r = Invoke-Git $repo.Root @('hash-object', '-w', '--stdin') -StdIn $orig
                                $blob = if ($r.Code -eq 0) { $r.Out.Trim() } else { '' }
                            }
                            if ($blob) { Add-LineShared $preFile "$rel`t$blob`t$([DateTime]::UtcNow.Ticks)" }
                        }
                    }
                }
            }
        }
        'Finalize' {
            # Repos to process: the cwd repo plus any repo an Edit/Write touched in this session.
            $roots = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            $cwdRepo = Get-RepoInfo $cwd
            if ($cwdRepo) { $null = $roots.Add($cwdRepo.Root) }
            if (Test-Path -LiteralPath $sessionReposFile) {
                foreach ($l in Get-Content -LiteralPath $sessionReposFile -Encoding utf8) { if ($l.Trim()) { $null = $roots.Add($l.Trim()) } }
            }
            $refreshRoots = @()
            foreach ($root in $roots) {
                $repo = Get-RepoInfo $root
                if (-not $repo) { continue }
                $touched = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

                $pendingFile = Join-Path $repo.StateDir 'pending.txt'
                if (Test-Path -LiteralPath $pendingFile) {
                    foreach ($l in Get-Content -LiteralPath $pendingFile -Encoding utf8) { if ($l.Trim()) { $null = $touched.Add($l.Trim()) } }
                    Remove-Item -LiteralPath $pendingFile -Force
                }

                # Pre-edit content saved by Record; the earliest entry per file is the content before the turn.
                $pre = [Collections.Hashtable]::new([StringComparer]::OrdinalIgnoreCase)
                $preFile = Join-Path $repo.StateDir 'preblobs.txt'
                if (Test-Path -LiteralPath $preFile) {
                    $preTicks = @{}
                    foreach ($l in Get-Content -LiteralPath $preFile -Encoding utf8) {
                        $p = $l.Split("`t")
                        if ($p.Count -lt 3) { continue }
                        $t = [long]$p[2]
                        if (-not $pre.ContainsKey($p[0]) -or $t -lt $preTicks[$p[0]]) { $pre[$p[0]] = $p[1]; $preTicks[$p[0]] = $t }
                    }
                    Remove-Item -LiteralPath $preFile -Force
                }

                $snap = Read-JsonFile (Join-Path $repo.StateDir 'snapshot.json')
                if ($snap -and $snap['session'] -ne $sessionId) { $snap = $null }
                $dirty = Get-DirtyFiles $repo.Root
                if ($snap) {
                    $old = $snap['entries']
                    $since = if ($snap.ContainsKey('untrackedSince')) { [long]$snap['untrackedSince'] } else { 0 }
                    foreach ($rel in $dirty.Keys) {
                        $abs = ConvertTo-AbsPath $repo.Root $rel
                        if ($old.ContainsKey($rel)) {
                            if ($old[$rel] -ne (Get-FileSignature $abs $dirty[$rel])) { $null = $touched.Add($rel) }
                        }
                        elseif ($dirty[$rel] -ne '??' -or $since -eq 0 -or (Test-ChangedSince $abs $since)) {
                            $null = $touched.Add($rel)    # newly dirty tracked file, or new/changed untracked file
                        }
                    }
                }

                if ($touched.Count -eq 0) { continue }
                $now = (Get-Date).ToString('o')
                $files = @($touched | Sort-Object)

                # Change set for the VS extension (one JSON line per set).
                $setFiles = foreach ($f in $files) {
                    $fi = [IO.FileInfo]::new((ConvertTo-AbsPath $repo.Root $f))
                    $st = if ($dirty.ContainsKey($f)) { $dirty[$f] } else { '' }
                    [ordered]@{ rel = $f; base = (Get-TurnBase $snap $f $st $pre); status = $st; touchedTicks = $(if ($fi.Exists) { $fi.LastWriteTimeUtc.Ticks } else { 0 }) }
                }
                $set = [ordered]@{
                    id = [guid]::NewGuid().ToString('N'); session = $sessionId; title = (Get-SessionTitle ([string]$hook['transcript_path']))
                    cwd = $cwd; time = $now; files = @($setFiles)
                }
                Add-LineShared (Join-Path $repo.StateDir 'turns.jsonl') (ConvertTo-Json -InputObject $set -Depth 5 -Compress)

                # A later Stop without a new prompt (e.g. after a background task) compares against this state.
                if ($snap) { Save-Snapshot $repo }
                Write-JsonFile (Join-Path $repo.StateDir 'last-turn.json') @{ session = $sessionId; time = $now; files = $files }

                $sessFile = Join-Path $repo.StateDir "session-$sessionId.json"
                $sess = Read-JsonFile $sessFile
                if (-not $sess) { $sess = @{ session = $sessionId; started = $now; files = @{} } }
                foreach ($f in $files) { $sess['files'][$f] = $now }
                $sess['updated'] = $now
                Write-JsonFile $sessFile $sess
                Set-Content -LiteralPath (Join-Path $repo.StateDir 'current-session.txt') -Value $sessionId -Encoding utf8
                $refreshRoots += $repo.Root
            }

            # Refresh the "Claude Changes" Output pane in the matching VS 2026 instance (no focus change, silent if none).
            # Set CLAUDE_VS_REVIEW_PANEL=0 (e.g. in settings.json "env") when only the VS extension is used.
            if ($env:CLAUDE_VS_REVIEW_PANEL -eq '0') { $refreshRoots = @() }
            foreach ($root in $refreshRoots) {
                & (Join-Path $PSScriptRoot 'VsBridge.ps1') -Action Panel -Path $root -NoActivate -Quiet
            }
        }
    }
} catch {
    try { Add-Content -LiteralPath $logFile -Value "$(Get-Date -Format o) [$Mode] $($_.Exception.Message) @ $($_.InvocationInfo.PositionMessage)" } catch {}
}
exit 0
