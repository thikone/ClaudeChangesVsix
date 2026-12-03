using System;
using System.ComponentModel.Design;
using System.Linq;
using System.Threading.Tasks;
using ClaudeChanges.Model;
using ClaudeChanges.Services;
using ClaudeChanges.UI;
using Microsoft.VisualStudio.Shell;

namespace ClaudeChanges
{
    internal static class Commands
    {
        private static ReviewController C => ReviewController.Instance;
        private static NodeBase Selected => ClaudeChangesControl.Current?.Selected;
        private static ChangedFile SelectedFile => (Selected as FileNode)?.File;

        public static async Task InitializeAsync(ClaudeChangesPackage package)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var mcs = (OleMenuCommandService)await package.GetServiceAsync(typeof(IMenuCommandService));

            void Add(int id, Action run, Action<OleMenuCommand> query = null)
            {
                var cmd = new OleMenuCommand((s, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    try { run(); }
                    catch (Exception ex) { Actions.Status("Claude Changes: " + ex.Message); }
                }, new CommandID(PackageGuids.CmdSet, id));
                if (query != null) cmd.BeforeQueryStatus += (s, e) => { ThreadHelper.ThrowIfNotOnUIThread(); query((OleMenuCommand)s); };
                mcs.AddCommand(cmd);
            }

            // View mode (latched menu controller)
            void ViewCmd(int id, ViewMode mode) => Add(id,
                () => { C.Settings.ViewMode = mode; C.NotifySettingsChanged(needsReload: mode == ViewMode.Project || mode == ViewMode.ProjectFolder); },
                c => c.Checked = C.Settings.ViewMode == mode);
            ViewCmd(PackageIds.ViewFlat, ViewMode.Flat);
            ViewCmd(PackageIds.ViewFolder, ViewMode.Folder);
            ViewCmd(PackageIds.ViewProject, ViewMode.Project);
            ViewCmd(PackageIds.ViewProjectFolder, ViewMode.ProjectFolder);

            // Double-click mode (radio)
            void DblCmd(int id, DoubleClickMode mode) => Add(id,
                () => { C.Settings.DoubleClick = mode; C.NotifySettingsChanged(needsReload: false); },
                c => c.Checked = C.Settings.DoubleClick == mode);
            DblCmd(PackageIds.DblOpen, DoubleClickMode.Open);
            DblCmd(PackageIds.DblDiffSplit, DoubleClickMode.DiffSplit);
            DblCmd(PackageIds.DblDiffInline, DoubleClickMode.DiffInline);

            // Diff base (radio): stats depend on it, so reload.
            void BaseCmd(int id, BaseMode mode) => Add(id,
                () => { C.Settings.Base = mode; C.NotifySettingsChanged(needsReload: true); },
                c => c.Checked = C.Settings.Base == mode);
            BaseCmd(PackageIds.BaseHead, BaseMode.Head);
            BaseCmd(PackageIds.BaseTurn, BaseMode.Turn);

            // Toggles
            Add(PackageIds.HideCommitted,
                () => { C.Settings.HideCommitted = !C.Settings.HideCommitted; C.NotifySettingsChanged(needsReload: false); },
                c => c.Checked = C.Settings.HideCommitted);
            Add(PackageIds.AutoPin,
                () => { C.Settings.AutoPin = !C.Settings.AutoPin; C.NotifySettingsChanged(needsReload: false); },
                c => c.Checked = C.Settings.AutoPin);

            // Toolbar actions + global navigation
            Add(PackageIds.PrevFile, () => RunWithWindow(package, () => Actions.Navigate(-1)));
            Add(PackageIds.NextFile, () => RunWithWindow(package, () => Actions.Navigate(+1)));
            Add(PackageIds.CollapseAll, () =>
            {
                var control = ClaudeChangesControl.Current;
                if (control == null) return;
                foreach (var n in control.AllNodes().Where(n => !(n is FileNode)).ToList()) n.IsExpanded = false;
            });
            Add(PackageIds.Refresh, () => C.RequestRefresh(full: true));
            Add(PackageIds.ClearHistory, () =>
            {
                if (VsShellUtilities.PromptYesNo("Remove all change sets shown in Claude Changes from the history?\n(Only the panel's history is affected; files and git are not touched.)",
                        "Claude Changes", Microsoft.VisualStudio.Shell.Interop.OLEMSGICON.OLEMSGICON_QUERY,
                        (Microsoft.VisualStudio.Shell.Interop.IVsUIShell)Package.GetGlobalService(typeof(Microsoft.VisualStudio.Shell.Interop.SVsUIShell))))
                    C.ClearHistory();
            }, c => c.Enabled = C.Sets.Count > 0);
            Add(PackageIds.Options, () => package.ShowOptionPage(typeof(OptionsPage)));

            // File context menu
            Add(PackageIds.Open, () => Actions.OpenFile(SelectedFile), c => FileQuery(c, f => f.Exists));
            Add(PackageIds.OpenWith, () => Actions.OpenWith(SelectedFile), c => FileQuery(c, f => f.Exists));
            Add(PackageIds.DiffSplit, () => Actions.Diff(SelectedFile, inline: false), c => { FileQuery(c); c.Text = "Diff Side-by-side " + BaseSuffix(); });
            Add(PackageIds.DiffInline, () => Actions.Diff(SelectedFile, inline: true), c => { FileQuery(c); c.Text = "Diff Inline " + BaseSuffix(); });
            Add(PackageIds.PinTab, () => Actions.PinFiles(new[] { SelectedFile }, replacePrevious: false), c => FileQuery(c, f => f.Exists));
            Add(PackageIds.Locate, () => Actions.Locate(SelectedFile), c => FileQuery(c, f => f.Exists));
            Add(PackageIds.OpenFolder, () =>
            {
                if (Selected is FileNode fn) Actions.OpenContainingFolder(fn.File.Abs, isFile: true);
                else if (Selected is GroupNode g && g.FullPath != null) Actions.OpenContainingFolder(g.FullPath, isFile: false);
            }, c => c.Enabled = Selected is FileNode || (Selected is GroupNode g && g.FullPath != null));
            Add(PackageIds.CopyFullPath, () => Actions.CopyFullPath(Selected),
                c => c.Enabled = Selected is FileNode || (Selected is GroupNode g && g.FullPath != null));
            Add(PackageIds.CopyRelPath, () => Actions.Copy(SelectedFile.Rel.Replace('/', '\\')), c => FileQuery(c));
            Add(PackageIds.GitHistory, () => Actions.RunGitCommand(SelectedFile, "history",
                    "Team.Git.ViewHistory", "File.ViewHistory"),
                c => FileQuery(c, f => f.Exists));
            Add(PackageIds.GitBlame, () => Actions.RunGitCommand(SelectedFile, "blame",
                    "Team.Git.Annotate"),
                c => FileQuery(c, f => f.Exists));
            Add(PackageIds.ToggleReviewed, () =>
            {
                if (Selected is FileNode fn) fn.IsReviewed = !fn.IsReviewed;
            }, c => { FileQuery(c); c.Text = SelectedFile?.Reviewed == true ? "Mark as Not Reviewed" : "Mark as Reviewed"; });
            Add(PackageIds.ToggleReviewedNext, () => RunWithWindow(package, Actions.ToggleReviewedAndNext));

            // Set / group context menu
            Add(PackageIds.CopySessionId, () => Actions.Copy(((SetNode)Selected).Set.Session),
                c => c.Enabled = Selected is SetNode s && !string.IsNullOrEmpty(s.Set.Session));
            Add(PackageIds.CopyResume, () => Actions.Copy(((SetNode)Selected).Set.ResumeCommand),
                c => c.Enabled = Selected is SetNode s && !string.IsNullOrEmpty(s.Set.Session));
            Add(PackageIds.PinAll, () => Actions.PinFiles(Selected.FileNodes().Select(f => f.File), replacePrevious: true),
                c => c.Enabled = Selected is SetNode || Selected is GroupNode);
            Add(PackageIds.MarkAllReviewed, () =>
            {
                foreach (var f in Selected.FileNodes()) f.IsReviewed = true;
            }, c => c.Enabled = Selected is SetNode || Selected is GroupNode);
            Add(PackageIds.CollapseOthers, () =>
            {
                var control = ClaudeChangesControl.Current;
                foreach (var s in control.Roots) s.IsExpanded = s == Selected;
            }, c => c.Enabled = Selected is SetNode);
            Add(PackageIds.RemoveSet, () => C.RemoveSet(((SetNode)Selected).Set), c => c.Enabled = Selected is SetNode);

            // Global commands
            Add(PackageIds.ShowWindow, () => _ = package.JoinableTaskFactory.RunAsync(() => package.ShowWindowAsync(focus: true)));
            Add(PackageIds.PinLastSet, () =>
            {
                var newest = C.Sets.FirstOrDefault();
                if (newest == null) { Actions.Status("No change sets."); return; }
                Actions.PinFiles(newest.Files, replacePrevious: true);
            });
        }

        private static void FileQuery(OleMenuCommand c, Func<ChangedFile, bool> enabled = null)
        {
            var f = SelectedFile;
            c.Enabled = f != null && (enabled == null || enabled(f));
        }

        private static string BaseSuffix()
        {
            var f = SelectedFile;
            if (C.Settings.Base == BaseMode.Head || f == null) return "(vs HEAD)";
            return $"(vs before {f.Set.TimeText})";
        }

        /// <summary>Global commands need the tree: make sure the window exists (without stealing focus when visible).</summary>
        private static void RunWithWindow(ClaudeChangesPackage package, Action action)
        {
            if (ClaudeChangesControl.Current != null) { action(); return; }
            _ = package.JoinableTaskFactory.RunAsync(async () =>
            {
                await package.ShowWindowAsync(focus: false);
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                await Task.Delay(300); // let the tree build
                action();
            });
        }
    }
}
