using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ClaudeChanges.Data;
using ClaudeChanges.Model;
using EnvDTE;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;

namespace ClaudeChanges
{
    /// <summary>
    /// Owns the change-set history of the solution's repository: loads it, keeps the live file state
    /// up to date (git status, timestamps, diff stats) and notifies the tool window.
    /// </summary>
    internal sealed class ReviewController : IDisposable
    {
        public static ReviewController Instance { get; private set; }

        private readonly ClaudeChangesPackage _package;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, DiffStat> _turnStatCache = new Dictionary<string, DiffStat>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Name, string Dir)> _projectCache = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _knownSetIds = new HashSet<string>();
        private bool _loadedOnce;
        private FileSystemWatcher _watcher;
        private readonly DispatcherTimer _debounce;
        private readonly DispatcherTimer _poll;
        private bool _windowVisible;

        public ViewSettings Settings { get; }
        public string RepoRoot { get; private set; }
        public string GitDir { get; private set; }
        public StateStore Store { get; private set; }
        public IReadOnlyList<ChangeSet> Sets { get; private set; } = new List<ChangeSet>();
        public string EmptyText { get; private set; } = "Open a solution inside a git repository.";

        /// <summary>Expansion state of tree nodes by key; survives rebuilds.</summary>
        public Dictionary<string, bool> Expansion { get; } = new Dictionary<string, bool>();

        /// <summary>Raised on the UI thread whenever Sets or the view settings changed.</summary>
        public event EventHandler Changed;

        /// <summary>Raised on the UI thread with the newly detected sets (newest first).</summary>
        public event EventHandler<IReadOnlyList<ChangeSet>> NewSets;

        public ReviewController(ClaudeChangesPackage package, ViewSettings settings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _package = package;
            Settings = settings;
            Instance = this;
            _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _debounce.Tick += (s, e) => { _debounce.Stop(); _ = RefreshAsync(); };
            _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(1, ClaudeChangesPackage.Options?.PollSeconds ?? 5)) };
            _poll.Tick += (s, e) => PollTimestamps();
        }

        // ------------------------------------------------------------------ solution / repo

        public async Task OnSolutionOpenedAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var solution = (IVsSolution)await _package.GetServiceAsync(typeof(SVsSolution));
            string dir = null;
            if (solution != null && solution.GetSolutionInfo(out var solDir, out var solFile, out _) == VSConstants.S_OK)
                dir = !string.IsNullOrEmpty(solDir) ? solDir : (string.IsNullOrEmpty(solFile) ? null : Path.GetDirectoryName(solFile));

            await TaskScheduler.Default;
            var (root, gitDir) = dir == null ? (null, null) : GitReader.FindRepo(dir);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

            ResetRepo();
            if (root == null)
            {
                EmptyText = dir == null ? "Open a solution inside a git repository." : $"'{dir}' is not inside a git repository.";
                Changed?.Invoke(this, EventArgs.Empty);
                return;
            }
            RepoRoot = root;
            GitDir = gitDir;
            Store = new StateStore(Path.Combine(gitDir, "claude-review"));
            EmptyText = "No change sets yet. They appear when Claude Code finishes a turn that changed files in this repository.";
            StartWatching();
            await RefreshAsync();
        }

        public void OnSolutionClosed()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ResetRepo();
            EmptyText = "Open a solution inside a git repository.";
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private void ResetRepo()
        {
            _watcher?.Dispose();
            _watcher = null;
            RepoRoot = GitDir = null;
            Store = null;
            Sets = new List<ChangeSet>();
            _knownSetIds.Clear();
            _loadedOnce = false;
            _projectCache.Clear();
            _turnStatCache.Clear();
            Expansion.Clear();
        }

        private void StartWatching()
        {
            try
            {
                _watcher = new FileSystemWatcher(GitDir)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                FileSystemEventHandler onChange = (s, e) =>
                {
                    var rel = e.FullPath.Substring(GitDir.Length).TrimStart('\\').Replace('\\', '/');
                    if (rel == "claude-review/turns.jsonl" || rel == "index" || rel == "HEAD" || rel == "packed-refs" || rel.StartsWith("refs/heads/", StringComparison.Ordinal))
                        RequestRefreshFromAnyThread();
                };
                _watcher.Changed += onChange;
                _watcher.Created += onChange;
                _watcher.Renamed += (s, e) => onChange(s, e);
                _watcher.Error += (s, e) => RequestRefreshFromAnyThread();
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                ActivityLog.TryLogWarning("ClaudeChanges", "FileSystemWatcher failed: " + ex.Message);
            }
        }

        private void RequestRefreshFromAnyThread() =>
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                RequestRefresh();
            });

        /// <summary>Debounced refresh (UI thread).</summary>
        public void RequestRefresh(bool full = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (full) { _turnStatCache.Clear(); _projectCache.Clear(); }
            _debounce.Stop();
            _debounce.Start();
        }

        public void SetWindowVisible(bool visible)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _windowVisible = visible;
            _poll.Interval = TimeSpan.FromSeconds(Math.Max(1, ClaudeChangesPackage.Options?.PollSeconds ?? 5));
            if (visible) { _poll.Start(); RequestRefresh(); } else _poll.Stop();
        }

        private void PollTimestamps()
        {
            if (!_windowVisible || Store == null) return;
            foreach (var f in Sets.SelectMany(s => s.Files))
            {
                long ticks = 0;
                try { var fi = new FileInfo(f.Abs); ticks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0; } catch { }
                if (ticks != f.TicksNow) { RequestRefresh(); return; }
            }
        }

        public void OnDocumentSaved(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (RepoRoot != null && path != null && path.StartsWith(RepoRoot, StringComparison.OrdinalIgnoreCase)
                && Sets.Any(s => s.Files.Any(f => string.Equals(f.Abs, path, StringComparison.OrdinalIgnoreCase))))
                RequestRefresh();
        }

        // ------------------------------------------------------------------ refresh

        private sealed class LiveFile
        {
            public string Status;
            public bool Exists;
            public long Ticks;
            public long Length;
        }

        public async Task RefreshAsync()
        {
            await _gate.WaitAsync();
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var store = Store;
                var root = RepoRoot;
                if (store == null || root == null) { Sets = new List<ChangeSet>(); Changed?.Invoke(this, EventArgs.Empty); return; }
                var depth = ClaudeChangesPackage.Options?.HistoryDepth ?? 100;
                var baseMode = Settings.Base;

                await TaskScheduler.Default;
                var records = store.LoadSets(depth);
                var rels = records.SelectMany(r => r.Files.Select(f => f.Rel)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var status = GitReader.Status(root, rels.Count <= 300 ? rels : null);

                var live = new Dictionary<string, LiveFile>(StringComparer.OrdinalIgnoreCase);
                foreach (var rel in rels)
                {
                    var fi = new FileInfo(ToAbs(root, rel));
                    live[rel] = new LiveFile
                    {
                        Status = status.TryGetValue(rel, out var st) ? st : null,
                        Exists = fi.Exists,
                        Ticks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0,
                        Length = fi.Exists ? fi.Length : 0,
                    };
                }

                // Stats against HEAD: one git call for all tracked dirty files; untracked files count as all-added.
                var headStats = GitReader.DiffAgainstHead(root, rels.Where(r => live[r].Status != null && live[r].Status != "??").ToList());
                foreach (var rel in rels.Where(r => live[r].Status == "??"))
                    headStats[rel] = CountAsAdded(ToAbs(root, rel));

                // Stats against the state before each turn (only blob bases need work; cached by base + file state).
                var missingBlobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (baseMode == BaseMode.Turn)
                    ComputeTurnStats(root, records, live, missingBlobs);

                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (Store != store) return; // solution changed meanwhile

                var sets = new List<ChangeSet>();
                foreach (var rec in records)
                {
                    var set = new ChangeSet { Id = rec.Id, Session = rec.Session, Title = rec.Title, Cwd = rec.Cwd, Time = rec.Time };
                    foreach (var fr in rec.Files)
                    {
                        var lf = live.TryGetValue(fr.Rel, out var l) ? l : new LiveFile();
                        var f = new ChangedFile
                        {
                            Set = set, Rel = fr.Rel, Abs = ToAbs(root, fr.Rel), Base = fr.Base, StatusAtSet = fr.Status,
                            TouchedTicks = fr.TouchedTicks, StatusNow = lf.Status, Exists = lf.Exists, TicksNow = lf.Ticks,
                        };
                        f.Stat = PickStat(f, lf, baseMode, headStats, missingBlobs);
                        f.Reviewed = store.IsReviewed(set.Id, f.Rel, f.TicksNow);
                        set.Files.Add(f);
                    }
                    sets.Add(set);
                }

                // Marks: newest occurrence of a file -> "changed since Claude"; older occurrences -> "changed again later".
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var set in sets) // newest first
                    foreach (var f in set.Files)
                    {
                        if (seen.Add(f.Rel)) f.ChangedSinceClaude = f.TicksNow != 0 && f.TouchedTicks != 0 && f.TicksNow > f.TouchedTicks;
                        else f.ChangedAgainLater = true;
                    }
                if (sets.Count > 0) sets[0].IsNewest = true;

                if (Settings.ViewMode == ViewMode.Project || Settings.ViewMode == ViewMode.ProjectFolder)
                    await AssignProjectsAsync(sets);

                // New-set detection (not on the initial load).
                var fresh = sets.Where(s => !_knownSetIds.Contains(s.Id)).ToList();
                foreach (var s in sets) _knownSetIds.Add(s.Id);
                if (!_loadedOnce || fresh.Count > 0)
                {
                    // Newest set expanded, everything older collapsed.
                    foreach (var s in sets) Expansion[s.Id] = s.IsNewest;
                }

                Sets = sets;
                Changed?.Invoke(this, EventArgs.Empty);
                if (_loadedOnce && fresh.Count > 0) NewSets?.Invoke(this, fresh);
                _loadedOnce = true;
            }
            catch (Exception ex)
            {
                ActivityLog.TryLogError("ClaudeChanges", "Refresh failed: " + ex);
            }
            finally
            {
                _gate.Release();
            }
        }

        private static string ToAbs(string root, string rel) => Path.GetFullPath(Path.Combine(root, rel.Replace('/', '\\')));

        private static DiffStat CountAsAdded(string abs)
        {
            try
            {
                var bytes = File.ReadAllBytes(abs);
                if (IsBinary(bytes)) return new DiffStat { Binary = true };
                int lines = bytes.Count(b => b == (byte)'\n');
                if (bytes.Length > 0 && bytes[bytes.Length - 1] != (byte)'\n') lines++;
                return new DiffStat { Added = lines, FirstLine = 1 };
            }
            catch { return new DiffStat(); }
        }

        private static bool IsBinary(byte[] bytes)
        {
            var n = Math.Min(bytes.Length, 8000);
            for (int i = 0; i < n; i++) if (bytes[i] == 0) return true;
            return false;
        }

        private static string TurnKey(FileRecord f, LiveFile lf) => $"{f.Base}|{f.Rel}|{lf.Ticks}|{lf.Length}";

        private void ComputeTurnStats(string root, List<SetRecord> records, Dictionary<string, LiveFile> live, HashSet<string> missingBlobs)
        {
            var pending = new List<(FileRecord F, LiveFile L, string Key)>();
            foreach (var f in records.SelectMany(r => r.Files))
            {
                if (f.Base == "HEAD" || f.Base == "empty") continue;
                var lf = live[f.Rel];
                var key = TurnKey(f, lf);
                lock (_turnStatCache) if (_turnStatCache.ContainsKey(key)) continue;
                if (!pending.Any(p => p.Key == key)) pending.Add((f, lf, key));
            }
            if (pending.Count == 0) return;

            var blobs = GitReader.ReadBlobs(root, pending.Select(p => p.F.Base));
            var temp = Path.Combine(Path.GetTempPath(), "ClaudeChanges", "stats-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                var index = new List<(int N, string Key)>();
                int n = 0;
                foreach (var p in pending)
                {
                    if (!blobs.TryGetValue(p.F.Base, out var content)) { missingBlobs.Add(p.F.Base); continue; }
                    var name = Path.GetFileName(p.F.Rel);
                    var b = Path.Combine(temp, "b", n.ToString());
                    var w = Path.Combine(temp, "w", n.ToString());
                    Directory.CreateDirectory(b);
                    Directory.CreateDirectory(w);
                    File.WriteAllBytes(Path.Combine(b, name), content);
                    var abs = ToAbs(root, p.F.Rel);
                    if (p.L.Exists) File.Copy(abs, Path.Combine(w, name), true);
                    index.Add((n, p.Key));
                    n++;
                }
                if (index.Count == 0) return;
                var stats = GitReader.DiffPairs(temp);
                lock (_turnStatCache)
                    foreach (var (num, key) in index)
                        _turnStatCache[key] = stats.TryGetValue(num, out var st) ? st : new DiffStat(); // absent = unchanged
            }
            catch (Exception ex)
            {
                ActivityLog.TryLogWarning("ClaudeChanges", "Turn stats failed: " + ex.Message);
            }
            finally
            {
                try { Directory.Delete(temp, true); } catch { }
            }
        }

        private DiffStat PickStat(ChangedFile f, LiveFile lf, BaseMode mode, Dictionary<string, DiffStat> headStats, HashSet<string> missingBlobs)
        {
            DiffStat head = headStats.TryGetValue(f.Rel, out var h) ? h : DiffStat.None;
            if (mode == BaseMode.Head) return head;
            if (f.Base == "HEAD") return head;
            if (f.Base == "empty") return lf.Exists ? CountAsAdded(f.Abs) : DiffStat.None;
            if (missingBlobs.Contains(f.Base)) { f.BaseMissing = true; return head; }
            lock (_turnStatCache)
                return _turnStatCache.TryGetValue(TurnKey(new FileRecord { Base = f.Base, Rel = f.Rel }, lf), out var st) ? st : head;
        }

        private async Task AssignProjectsAsync(List<ChangeSet> sets)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var dte = await _package.GetServiceAsync(typeof(SDTE)) as DTE;
            foreach (var f in sets.SelectMany(s => s.Files))
            {
                if (!_projectCache.TryGetValue(f.Abs, out var p))
                {
                    p = ("Other files", null);
                    try
                    {
                        var item = dte?.Solution?.FindProjectItem(f.Abs);
                        var proj = item?.ContainingProject;
                        if (proj != null && !string.IsNullOrEmpty(proj.Name))
                        {
                            string dir = null;
                            try { dir = string.IsNullOrEmpty(proj.FullName) ? null : Path.GetDirectoryName(proj.FullName); } catch { }
                            p = (proj.Name, dir);
                        }
                    }
                    catch { }
                    _projectCache[f.Abs] = p;
                }
                f.ProjectName = p.Name;
                f.ProjectDir = p.Dir;
            }
        }

        // ------------------------------------------------------------------ mutations from the UI

        public void SetReviewed(ChangedFile f, bool reviewed)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Store == null) return;
            f.Reviewed = reviewed;
            Store.SetReviewed(f.Set.Id, f.Rel, f.TicksNow, reviewed);
            Store.SaveReviewed(Sets.Select(s => s.Id));
        }

        public void RemoveSet(ChangeSet set)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Store?.RemoveSet(set.Id);
            RequestRefresh();
        }

        public void ClearHistory()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Store == null) return;
            Store.ClearHistory(Sets.Count > 0 ? Sets.Max(s => s.Time) : DateTime.Now);
            RequestRefresh();
        }

        public void NotifySettingsChanged(bool needsReload)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Settings.Save();
            if (needsReload) RequestRefresh(); else Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            _watcher?.Dispose();
            _poll.Stop();
            _debounce.Stop();
        }
    }
}
