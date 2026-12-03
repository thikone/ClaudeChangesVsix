# Bridge from Claude Code to a running Visual Studio 2026 instance (DTE via the Running Object Table).
# Picks the VS 2026 instance whose open solution contains the changed files, then:
#   -Action Open   opens the files as pinned tabs (closing the tabs pinned by the previous run), each at its first change
#   -Action Panel  rewrites the "Claude Changes" Output-window pane (double-click a line to jump to the change)
#   -Action List   prints the file list only (no VS needed)
# Scopes: turn (default) | session | uncommitted | last-commit | <rev>  (e.g. HEAD~3 = HEAD~3..HEAD)
# Never stages, commits or otherwise writes to git.
param(
    [string]$Action = 'Open,Panel',
    [string]$Scope = 'turn',
    [string]$Path = (Get-Location).Path,
    [string]$Solution,          # force the VS instance that has exactly this .sln open
    [switch]$NoActivate,        # Panel: refresh without focusing the Output window
    [switch]$Quiet,             # hook mode: no output, never fails
    [int]$MaxTabs = 40
)

. (Join-Path $PSScriptRoot 'common.ps1')
$VsMoniker = '!VisualStudio.DTE.18.0:'   # VS 2026 only (VS 2022 = 17.0)
$PaneName = 'Claude Changes'

if (-not ('ClaudeVs.Rot' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace ClaudeVs {
    public static class Rot {
        [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable prot);
        [DllImport("ole32.dll")] static extern int CreateBindCtx(int reserved, out IBindCtx ppbc);

        public static List<KeyValuePair<string, object>> Find(string prefix) {
            var result = new List<KeyValuePair<string, object>>();
            IRunningObjectTable rot; IEnumMoniker en; IBindCtx ctx;
            if (GetRunningObjectTable(0, out rot) != 0) return result;
            CreateBindCtx(0, out ctx);
            rot.EnumRunning(out en);
            var m = new IMoniker[1];
            while (en.Next(1, m, IntPtr.Zero) == 0) {
                string name;
                try { m[0].GetDisplayName(ctx, null, out name); } catch { continue; }
                if (name == null || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                object o;
                if (rot.GetObject(m[0], out o) == 0 && o != null) result.Add(new KeyValuePair<string, object>(name, o));
            }
            return result;
        }
    }

    [ComImport, Guid("00000016-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IOleMessageFilter {
        [PreserveSig] int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo);
        [PreserveSig] int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType);
        [PreserveSig] int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType);
    }

    // Retries calls that VS rejects while busy (RPC_E_CALL_REJECTED) for up to 30 s.
    public class MessageFilter : IOleMessageFilter {
        [DllImport("ole32.dll")] static extern int CoRegisterMessageFilter(IOleMessageFilter newFilter, out IOleMessageFilter oldFilter);
        public static void Register() { IOleMessageFilter old; CoRegisterMessageFilter(new MessageFilter(), out old); }
        public static void Revoke() { IOleMessageFilter old; CoRegisterMessageFilter(null, out old); }
        public int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo) { return 0; }
        public int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType) {
            return (dwRejectType == 2 && dwTickCount < 30000) ? 100 : -1;
        }
        public int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType) { return 2; }
    }
}
'@
}

function Write-Info([string]$Text) { if (-not $Quiet) { Write-Output $Text } }

function Get-VsInstances {
    foreach ($kv in [ClaudeVs.Rot]::Find($VsMoniker)) {
        $dte = $kv.Value
        $sln = try { [string]$dte.Solution.FullName } catch { '' }
        $solDir = if (-not $sln) { '' } elseif (Test-Path -LiteralPath $sln -PathType Container) { $sln } else { Split-Path -Parent $sln }
        [pscustomobject]@{ Dte = $dte; ProcessId = ($kv.Key -split ':')[-1]; Solution = $sln; SolDir = $solDir }
    }
}

function Test-Under([string]$Child, [string]$Parent) {
    if (-not $Child -or -not $Parent) { return $false }
    $p = $Parent.TrimEnd('\') + '\'
    $Child.Equals($Parent.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) -or $Child.StartsWith($p, [StringComparison]::OrdinalIgnoreCase)
}

function Select-VsInstance($Instances, [pscustomobject]$Repo, $Files) {
    if ($Solution) {
        return $Instances | Where-Object { $_.Solution -and $_.Solution.Equals([IO.Path]::GetFullPath($Solution), [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
    }
    $scored = foreach ($i in $Instances) {
        if (-not $i.SolDir) { continue }
        $count = @($Files | Where-Object { Test-Under $_.Abs $i.SolDir }).Count
        $sameRepo = (Test-Under $i.SolDir $Repo.Root) -or (Test-Under $Repo.Root $i.SolDir)
        if ($count -gt 0 -or $sameRepo) { $i | Add-Member -NotePropertyMembers @{ Count = $count; Depth = $i.SolDir.Length } -PassThru }
    }
    $scored | Sort-Object -Property @{ Expression = 'Count'; Descending = $true }, @{ Expression = 'Depth'; Descending = $true } | Select-Object -First 1
}

function Get-OpenDocuments($Dte) {
    $map = [Collections.Hashtable]::new([StringComparer]::OrdinalIgnoreCase)
    $docs = $Dte.Documents
    for ($i = 1; $i -le $docs.Count; $i++) {
        try { $d = $docs.Item($i); $map[[string]$d.FullName] = $d } catch {}
    }
    $map
}

function Open-ReviewTabs($Dte, [pscustomobject]$Repo, $Files) {
    $pinnedFile = Join-Path $Repo.StateDir 'pinned.json'
    $targets = @($Files | Where-Object Exists | Select-Object -First $MaxTabs)
    $targetSet = [Collections.Generic.HashSet[string]]::new([string[]]@($targets | ForEach-Object Abs), [StringComparer]::OrdinalIgnoreCase)
    $docs = Get-OpenDocuments $Dte

    # Close tabs pinned by the previous run, and unmodified tabs of target files (reopened fresh so the pin state is known).
    $prev = @(Read-JsonFile $pinnedFile)
    $closed = 0
    foreach ($p in @($prev) + @($targetSet)) {
        if (-not $p -or -not $docs.ContainsKey($p)) { continue }
        $d = $docs[$p]
        try { if ($d.Saved) { $null = $d.Close(2); $docs.Remove($p); $closed++ } } catch {}
    }

    $pinned = [Collections.Generic.List[string]]::new()
    $notPinned = [Collections.Generic.List[string]]::new()
    foreach ($t in $targets) {
        try {
            $w = $Dte.ItemOperations.OpenFile($t.Abs)
            if ($w) { $null = $w.Activate() }
            try { $null = $Dte.ActiveDocument.Selection.GotoLine([int]$t.Line, $false) } catch {}
            if ($docs.ContainsKey($t.Abs)) {
                $notPinned.Add($t.Rel)      # still open with unsaved edits: pin state unknown, leave it alone
            } else {
                $null = $Dte.ExecuteCommand('Window.PinTab')
                $pinned.Add($t.Abs)
            }
        } catch {
            $notPinned.Add("$($t.Rel) (open failed: $($_.Exception.Message))")
        }
    }
    Write-JsonFile $pinnedFile @($pinned)

    if ($targets.Count -gt 0) {
        try { $null = $Dte.ItemOperations.OpenFile($targets[0].Abs).Activate() } catch {}
        try { $null = $Dte.MainWindow.Activate() } catch {}
    }
    [pscustomobject]@{ Pinned = $pinned.Count; Closed = $closed; NotPinned = $notPinned; Skipped = @($Files).Count - $targets.Count }
}

function Format-Section([string]$Title, $Files) {
    $sb = [Text.StringBuilder]::new()
    $null = $sb.AppendLine("== $Title — $(@($Files).Count) file(s) ==")
    if (@($Files).Count -eq 0) { $null = $sb.AppendLine('   (none)') }
    foreach ($f in $Files) {
        if ($f.Exists) { $null = $sb.AppendLine("$($f.Abs)($($f.Line)): $($f.Status)  $($f.Rel)") }
        else { $null = $sb.AppendLine("   $($f.Status)  $($f.Rel)  (deleted)") }
    }
    $sb.ToString()
}

function Format-Time($Value) {
    # ConvertFrom-Json already turns ISO strings into DateTime; handle both forms.
    try {
        $d = if ($Value -is [datetime]) { $Value } else { [datetimeoffset]::Parse([string]$Value, [Globalization.CultureInfo]::InvariantCulture).LocalDateTime }
        if ($d.Kind -eq [DateTimeKind]::Utc) { $d = $d.ToLocalTime() }
        $d.ToString('HH:mm:ss')
    } catch { '?' }
}

function Update-Panel($Dte, [pscustomobject]$Repo, [string]$Scope, $ScopeFiles) {
    $turnData = Read-JsonFile (Join-Path $Repo.StateDir 'last-turn.json')
    $sessData = Get-CurrentSessionData $Repo
    $turn = if ($Scope -eq 'turn') { $ScopeFiles } else { Get-ReviewList $Repo 'turn' }
    $sess = if ($Scope -eq 'session') { $ScopeFiles } else { Get-ReviewList $Repo 'session' }

    $text = [Text.StringBuilder]::new()
    $null = $text.AppendLine("Claude Changes — $($Repo.Root)   (refreshed $(Get-Date -Format 'HH:mm:ss'))")
    $null = $text.AppendLine('Only uncommitted files are listed. Double-click a line to jump to the first change.')
    $null = $text.AppendLine()
    $turnTitle = if ($turnData) { "Last turn (Claude, $(Format-Time $turnData['time']))" } else { 'Last turn' }
    $null = $text.Append((Format-Section $turnTitle $turn))
    $null = $text.AppendLine()
    $sessTitle = if ($sessData) { "Session (since $(Format-Time $sessData['started']))" } else { 'Session' }
    $null = $text.Append((Format-Section $sessTitle $sess))
    if ($Scope -notin 'turn', 'session') {
        $null = $text.AppendLine()
        $null = $text.Append((Format-Section "Scope: $Scope" $ScopeFiles))
    }

    # vsWindowKindOutput; DTE2.ToolWindows is not visible through the late-bound DTE object.
    $outWin = $Dte.Windows.Item('{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}')
    # PowerShell's COM adapter cannot see Window.Object, so read it through raw IDispatch.
    $outputWindow = [System.__ComObject].InvokeMember('Object', [Reflection.BindingFlags]::GetProperty, $null, $outWin, $null)
    $panes = $outputWindow.OutputWindowPanes
    $pane = $null
    try { $pane = $panes.Item($PaneName) } catch { $pane = $panes.Add($PaneName) }
    $null = $pane.Clear()
    $null = $pane.OutputString($text.ToString())
    if (-not $NoActivate) {
        try { $null = $Dte.ExecuteCommand('View.Output') } catch {}
        $null = $pane.Activate()
    }
}

# ---------------------------------------------------------------- main
$registered = $false
try {
    $actions = @($Action -split '[,\s]+' | Where-Object { $_ })
    if (-not $Scope) { $Scope = 'turn' }
    $repo = Get-RepoInfo $Path
    if (-not $repo) { Write-Info "Not inside a git repository: $Path"; exit 0 }

    $files = Get-ReviewList $repo $Scope

    if ('List' -in $actions) {
        Write-Info "Repo: $($repo.Root)   scope: $Scope   $(@($files).Count) file(s)"
        foreach ($f in $files) { Write-Info ("  {0}  {1}:{2}{3}" -f $f.Status, $f.Rel, $f.Line, $(if ($f.Exists) { '' } else { '  (deleted)' })) }
        $actions = @($actions | Where-Object { $_ -ne 'List' })
        if ($actions.Count -eq 0) { exit 0 }
    }

    [ClaudeVs.MessageFilter]::Register(); $registered = $true
    $instances = @(Get-VsInstances)
    $vs = Select-VsInstance $instances $repo $files
    if (-not $vs) {
        if ($instances.Count -eq 0) { Write-Info 'No running Visual Studio 2026 instance found.' }
        else {
            Write-Info "No running Visual Studio 2026 instance has a solution in $($repo.Root). Running instances:"
            foreach ($i in $instances) { Write-Info "  pid $($i.ProcessId): $(if ($i.Solution) { $i.Solution } else { '(no solution)' })" }
            Write-Info 'Use -Solution <path.sln> to pick one explicitly.'
        }
        exit 0
    }

    Write-Info "Visual Studio 2026 (pid $($vs.ProcessId)) — $($vs.Solution)"
    Write-Info "Scope '$Scope': $(@($files).Count) uncommitted file(s)$(if ($Scope -notin 'turn','session','uncommitted') { ' (from commits)' })"

    if ('Open' -in $actions) {
        $r = Open-ReviewTabs $vs.Dte $repo $files
        Write-Info "Opened $($r.Pinned) file(s) as pinned tabs; closed $($r.Closed) previous/unmodified tab(s)."
        foreach ($n in $r.NotPinned) { Write-Info "  not pinned: $n" }
        if ($r.Skipped -gt 0) { Write-Info "  $($r.Skipped) file(s) not opened (deleted, or over -MaxTabs $MaxTabs)." }
        foreach ($f in @($files | Where-Object Exists | Select-Object -First $MaxTabs)) { Write-Info ("  {0}  {1}:{2}" -f $f.Status, $f.Rel, $f.Line) }
    }
    if ('Panel' -in $actions) {
        Update-Panel $vs.Dte $repo $Scope $files
        Write-Info "Updated the '$PaneName' Output pane."
    }
} catch {
    if (-not $Quiet) { Write-Error "vs-review failed: $($_.Exception.Message)"; exit 1 }
} finally {
    if ($registered) { [ClaudeVs.MessageFilter]::Revoke() }
}
exit 0
