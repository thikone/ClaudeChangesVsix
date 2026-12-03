using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using ClaudeChanges.Data;
using ClaudeChanges.Model;
using ClaudeChanges.UI;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using DTE = EnvDTE.DTE;
using Process = System.Diagnostics.Process;
using Thread = System.Threading.Thread;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Differencing;
using Microsoft.VisualStudio.TextManager.Interop;
using Newtonsoft.Json;

namespace ClaudeChanges.Services
{
    /// <summary>
    /// Everything the panel can do. Deliberately read-only towards git: no stage, commit, checkout or discard.
    /// </summary>
    internal static class Actions
    {
        private static IServiceProvider SP => ClaudeChangesPackage.Instance;
        private static ReviewController Controller => ReviewController.Instance;

        // ------------------------------------------------------------------ open / diff

        public static void DoubleClick(ChangedFile f)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            switch (Controller.Settings.DoubleClick)
            {
                case DoubleClickMode.DiffSplit: Diff(f, inline: false); break;
                case DoubleClickMode.DiffInline: Diff(f, inline: true); break;
                default:
                    if (f.Exists) OpenFile(f); else Diff(f, inline: false);
                    break;
            }
        }

        public static IVsWindowFrame OpenFile(ChangedFile f, bool goToChange = true)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!File.Exists(f.Abs)) { Status($"{f.Name} no longer exists."); return null; }
            try
            {
                VsShellUtilities.OpenDocument(SP, f.Abs, Guid.Empty, out _, out _, out var frame);
                if (frame == null) return null;
                frame.Show();
                if (goToChange && !f.Committed)
                {
                    var view = VsShellUtilities.GetTextView(frame);
                    if (view != null)
                    {
                        int line = Math.Max(0, f.Stat.FirstLine - 1);
                        view.SetCaretPos(line, 0);
                        view.CenterLines(line, 1);
                    }
                }
                return frame;
            }
            catch (Exception ex)
            {
                Status($"Could not open {f.Name}: {ex.Message}");
                return null;
            }
        }

        public static void Diff(ChangedFile f, bool inline)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var root = Controller.RepoRoot;
            if (root == null) return;
            try
            {
                var (bytes, label) = BaseContent(f, root);
                var dir = Path.Combine(Path.GetTempPath(), "ClaudeChanges", "diff", Guid.NewGuid().ToString("N").Substring(0, 8));
                Directory.CreateDirectory(dir);
                var left = Path.Combine(dir, f.Name);
                File.WriteAllBytes(left, bytes ?? new byte[0]);

                var options = (uint)(__VSDIFFSERVICEOPTIONS.VSDIFFOPT_LeftFileIsTemporary | __VSDIFFSERVICEOPTIONS.VSDIFFOPT_DetectBinaryFiles);
                var right = f.Abs;
                if (!File.Exists(right))
                {
                    right = Path.Combine(dir, "deleted-" + f.Name);
                    File.WriteAllBytes(right, new byte[0]);
                    options |= (uint)__VSDIFFSERVICEOPTIONS.VSDIFFOPT_RightFileIsTemporary;
                }

                var diff = (IVsDifferenceService)Package.GetGlobalService(typeof(SVsDifferenceService));
                var caption = $"{f.Name}: {label} ↔ working copy";
                var frame = diff.OpenComparisonWindow2(left, right, caption, f.Abs,
                    $"{f.Name} {label}", $"{f.Name} (working copy)", caption, null, options);
                if (frame == null) return;
                frame.Show();
                SetDiffMode(frame, inline);
            }
            catch (Exception ex)
            {
                Status($"Could not diff {f.Name}: {ex.Message}");
            }
        }

        /// <summary>Base content for the current diff-base mode, plus a label for the left side.</summary>
        private static (byte[] Bytes, string Label) BaseContent(ChangedFile f, string root)
        {
            var head = (Func<(byte[], string)>)(() => (GitReader.ReadBlob(root, "HEAD:" + f.Rel), "@ HEAD"));
            if (Controller.Settings.Base == BaseMode.Head) return head();
            var label = $"before {f.Set.TimeText}";
            switch (f.Base)
            {
                case "HEAD": return (GitReader.ReadBlob(root, "HEAD:" + f.Rel), label);
                case "empty": return (new byte[0], label + " (new file)");
                default:
                    var blob = GitReader.ReadBlob(root, f.Base);
                    if (blob != null) return (blob, label);
                    Status("The pre-turn version was garbage-collected; comparing with HEAD.");
                    return head();
            }
        }

        private static void SetDiffMode(IVsWindowFrame frame, bool inline)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var view) == VSConstants.S_OK
                    && view is IVsDifferenceCodeWindow codeWindow && codeWindow.DifferenceViewer != null)
                {
                    codeWindow.DifferenceViewer.ViewMode = inline ? DifferenceViewMode.Inline : DifferenceViewMode.SideBySide;
                }
            }
            catch (Exception ex)
            {
                ActivityLog.TryLogWarning("ClaudeChanges", "Could not set diff view mode: " + ex.Message);
            }
        }

        public static void OpenWith(ChangedFile f)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!File.Exists(f.Abs)) return;
            var openDoc = (IVsUIShellOpenDocument)Package.GetGlobalService(typeof(SVsUIShellOpenDocument));
            openDoc.IsDocumentInAProject(f.Abs, out var hier, out var itemId, out _, out var found);
            if (found == 0)
            {
                var external = (IVsExternalFilesManager)Package.GetGlobalService(typeof(SVsExternalFilesManager));
                if (external != null && external.GetExternalFilesProject(out var misc) == VSConstants.S_OK)
                    hier = misc as IVsUIHierarchy;
                itemId = VSConstants.VSITEMID_NIL;
            }
            var view = VSConstants.LOGVIEWID_Primary;
            var flags = (uint)(__VSOSEFLAGS.OSE_UseOpenWithDialog | __VSOSEFLAGS.OSE_ChooseBestStdEditor);
            if (openDoc.OpenStandardEditor(flags, f.Abs, ref view, "%3", hier, itemId, IntPtr.Zero, null, out var frame) == VSConstants.S_OK)
                frame?.Show();
        }

        // ------------------------------------------------------------------ pinned tabs

        /// <summary>
        /// Opens the files as pinned tabs. With replacePrevious, the unmodified tabs pinned by the previous call
        /// (or by /vs-review: both use .git/claude-review/pinned.json) are closed first.
        /// </summary>
        public static void PinFiles(IEnumerable<ChangedFile> files, bool replacePrevious)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var store = Controller.Store;
            if (store == null) return;
            var pinnedFile = Path.Combine(store.StateDir, "pinned.json");
            var targets = files.Where(f => f.Exists && !f.Committed)
                               .GroupBy(f => f.Abs, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
                               .OrderBy(f => f.Rel, StringComparer.OrdinalIgnoreCase).ToList();
            var pinned = new List<string>();

            if (replacePrevious)
            {
                foreach (var path in ReadPinned(pinnedFile))
                {
                    if (targets.Any(t => string.Equals(t.Abs, path, StringComparison.OrdinalIgnoreCase))) continue;
                    if (VsShellUtilities.IsDocumentOpen(SP, path, Guid.Empty, out _, out _, out var frame) && frame != null && !IsDirty(path))
                        frame.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave);
                }
            }
            else
            {
                pinned.AddRange(ReadPinned(pinnedFile));
            }

            foreach (var f in targets)
            {
                var frame = OpenFile(f);
                if (frame == null) continue;
                frame.SetProperty((int)__VSFPROPID5.VSFPROPID_IsPinned, true);
                if (!pinned.Contains(f.Abs, StringComparer.OrdinalIgnoreCase)) pinned.Add(f.Abs);
            }
            if (targets.Count > 0) OpenFile(targets[0]);
            try { File.WriteAllText(pinnedFile, JsonConvert.SerializeObject(pinned, Formatting.Indented)); } catch { }
            Status($"Pinned {targets.Count} changed file(s).");
        }

        private static IEnumerable<string> ReadPinned(string file)
        {
            try
            {
                if (!File.Exists(file)) return Enumerable.Empty<string>();
                var text = File.ReadAllText(file).Trim();
                if (text.Length == 0) return Enumerable.Empty<string>();
                if (text.StartsWith("[")) return JsonConvert.DeserializeObject<List<string>>(text) ?? new List<string>();
                return new[] { JsonConvert.DeserializeObject<string>(text) }; // single value written by PowerShell
            }
            catch { return Enumerable.Empty<string>(); }
        }

        private static bool IsDirty(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var rdt = new RunningDocumentTable(SP);
                var data = rdt.FindDocument(path);
                return data is IVsPersistDocData pdd && pdd.IsDocDataDirty(out var dirty) == VSConstants.S_OK && dirty != 0;
            }
            catch { return true; }
        }

        // ------------------------------------------------------------------ locate / folder / clipboard / git

        public static void Locate(ChangedFile f)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var openDoc = (IVsUIShellOpenDocument)Package.GetGlobalService(typeof(SVsUIShellOpenDocument));
            openDoc.IsDocumentInAProject(f.Abs, out var hier, out var itemId, out _, out var found);
            if (found == 0 || hier == null) { Status($"{f.Name} is not part of the solution."); return; }
            var shell = (IVsUIShell)Package.GetGlobalService(typeof(SVsUIShell));
            var se = new Guid(ToolWindowGuids80.SolutionExplorer);
            if (shell.FindToolWindow((uint)__VSFINDTOOLWIN.FTW_fForceCreate, ref se, out var seFrame) == VSConstants.S_OK) seFrame?.Show();
            var window = VsShellUtilities.GetUIHierarchyWindow(SP, se);
            window?.ExpandItem(hier, itemId, EXPANDFLAGS.EXPF_SelectItem);
        }

        public static void OpenContainingFolder(string path, bool isFile)
        {
            try
            {
                if (isFile && File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
                else
                {
                    var dir = isFile ? Path.GetDirectoryName(path) : path;
                    while (dir != null && !Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);
                    if (dir != null) Process.Start("explorer.exe", $"\"{dir}\"");
                }
            }
            catch (Exception ex) { Status("Could not open folder: " + ex.Message); }
        }

        public static void CopyFullPath(NodeBase node)
        {
            var text = node is FileNode fn ? fn.File.Abs : node is GroupNode g ? g.FullPath : null;
            if (!string.IsNullOrEmpty(text)) Copy(text);
        }

        public static void Copy(string text)
        {
            for (int i = 0; i < 5; i++)
            {
                try { System.Windows.Clipboard.SetText(text); Status("Copied: " + text); return; }
                catch (System.Runtime.InteropServices.COMException) { Thread.Sleep(50); }
            }
            Status("The clipboard is busy; nothing copied.");
        }

        /// <summary>
        /// Runs VS's own read-only Git command (history / blame) for the file: the file is activated first and the
        /// first candidate that is available for the active document is executed.
        /// </summary>
        public static void RunGitCommand(ChangedFile f, string kind, params string[] candidates)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (OpenFile(f, goToChange: false) == null) return;
            var dte = (DTE)Package.GetGlobalService(typeof(SDTE));
            foreach (var name in candidates)
            {
                try
                {
                    var cmd = dte.Commands.Item(name, 0);
                    if (cmd == null || !cmd.IsAvailable) continue;
                    dte.ExecuteCommand(name);
                    return;
                }
                catch { }
            }
            Status($"Git {kind} is not available for {f.Name} (is the file tracked by git?).");
        }

        // ------------------------------------------------------------------ navigation and review

        /// <summary>Opens the next/previous file of the current set (selected node's set, else the newest).</summary>
        public static void Navigate(int delta)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var control = ClaudeChangesControl.Current;
            if (control == null) return;
            var selected = control.Selected;
            var newest = control.Roots.OfType<SetNode>().FirstOrDefault();
            var set = selected?.OwningSet() ?? newest;
            if (set != null && !set.IsExpanded && newest != null)
            {
                // The selection sits in a collapsed (older) set, e.g. after a new set arrived: continue in the newest one.
                set = newest;
                selected = null;
            }
            if (set == null) { Status("No change sets."); return; }
            var files = set.FileNodes().ToList();
            if (files.Count == 0) { Status("This change set has no files to show."); return; }

            int index = selected is FileNode fn ? files.IndexOf(fn) : -1;
            if (index < 0) index = IndexOfActiveDocument(files);
            int next = index < 0 ? (delta > 0 ? 0 : files.Count - 1) : index + delta;
            if (next < 0 || next >= files.Count) { Status(delta > 0 ? "Last file of this change set." : "First file of this change set."); return; }
            control.SelectNode(files[next]);
            DoubleClick(files[next].File);
        }

        private static int IndexOfActiveDocument(List<FileNode> files)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var dte = (DTE)Package.GetGlobalService(typeof(SDTE));
                var path = dte?.ActiveDocument?.FullName;
                return path == null ? -1 : files.FindIndex(f => string.Equals(f.File.Abs, path, StringComparison.OrdinalIgnoreCase));
            }
            catch { return -1; }
        }

        /// <summary>Toggles "reviewed" for the active document (or selected file) and opens the next unreviewed file.</summary>
        public static void ToggleReviewedAndNext()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var control = ClaudeChangesControl.Current;
            if (control == null) return;

            FileNode current = null;
            try
            {
                var dte = (DTE)Package.GetGlobalService(typeof(SDTE));
                var path = dte?.ActiveDocument?.FullName;
                if (path != null)
                    current = control.AllNodes().OfType<FileNode>().FirstOrDefault(f => string.Equals(f.File.Abs, path, StringComparison.OrdinalIgnoreCase));
            }
            catch { }
            if (current == null) current = control.Selected as FileNode;
            if (current == null) { Status("Select a changed file (or activate its document) first."); return; }

            current.IsReviewed = !current.IsReviewed;
            var files = current.OwningSet().FileNodes().ToList();
            int start = files.IndexOf(current);
            for (int i = 1; i <= files.Count; i++)
            {
                var candidate = files[(start + i) % files.Count];
                if (!candidate.IsReviewed && !candidate.Committed)
                {
                    control.SelectNode(candidate);
                    DoubleClick(candidate.File);
                    return;
                }
            }
            control.SelectNode(current);
            Status("All files of this change set are reviewed.");
        }

        public static void Status(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var bar = (IVsStatusbar)Package.GetGlobalService(typeof(SVsStatusbar));
                bar?.IsFrozen(out var frozen);
                bar?.SetText(text);
            }
            catch { }
        }
    }
}
