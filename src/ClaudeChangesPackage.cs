using System;
using System.ComponentModel.Design;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using ClaudeChanges.Model;
using ClaudeChanges.Services;
using ClaudeChanges.UI;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Events;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace ClaudeChanges
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuids.PackageString)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideToolWindow(typeof(ClaudeChangesWindow), Style = VsDockStyle.Tabbed, Window = PackageGuids.SolutionExplorerString, Orientation = ToolWindowOrientation.Right)]
    [ProvideOptionPage(typeof(OptionsPage), "Claude Changes", "General", 0, 0, true)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.FolderOpened_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class ClaudeChangesPackage : AsyncPackage
    {
        internal static ClaudeChangesPackage Instance { get; private set; }
        internal static OptionsPage Options { get; private set; }
        internal ReviewController Controller { get; private set; }
        private uint _rdtCookie;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            Instance = this;
            Options = (OptionsPage)GetDialogPage(typeof(OptionsPage));

            Controller = new ReviewController(this, new ViewSettings(this));
            Controller.NewSets += OnNewSets;
            await Commands.InitializeAsync(this);

            SolutionEvents.OnAfterOpenSolution += (s, e) => _ = JoinableTaskFactory.RunAsync(Controller.OnSolutionOpenedAsync);
            SolutionEvents.OnAfterOpenFolder += (s, e) => _ = JoinableTaskFactory.RunAsync(Controller.OnSolutionOpenedAsync);
            SolutionEvents.OnAfterCloseSolution += (s, e) => Controller.OnSolutionClosed();
            SolutionEvents.OnAfterCloseFolder += (s, e) => Controller.OnSolutionClosed();

            var rdt = (IVsRunningDocumentTable)await GetServiceAsync(typeof(SVsRunningDocumentTable));
            rdt?.AdviseRunningDocTableEvents(new SaveListener(rdt), out _rdtCookie);

            var solution = (IVsSolution)await GetServiceAsync(typeof(SVsSolution));
            if (solution != null && solution.GetProperty((int)__VSPROPID.VSPROPID_IsSolutionOpen, out var open) == VSConstants.S_OK && open is bool b && b)
                await Controller.OnSolutionOpenedAsync();
        }

        private void OnNewSets(object sender, System.Collections.Generic.IReadOnlyList<ChangeSet> sets)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var newest = sets.OrderByDescending(s => s.Time).First();
            var files = sets.Sum(s => s.Files.Count);
            if (Options?.StatusBarMessage != false)
            {
                var who = string.IsNullOrEmpty(newest.Title) ? newest.SessionShort : newest.Title;
                Actions.Status($"Claude changed {files} file{(files == 1 ? "" : "s")} ({who}) — see Claude Changes.");
            }
            if (Controller.Settings.AutoPin) Actions.PinFiles(newest.Files, replacePrevious: true);
        }

        internal async Task ShowWindowAsync(bool focus)
        {
            var window = await FindToolWindowAsync(typeof(ClaudeChangesWindow), 0, true, DisposalToken);
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            if (window?.Frame is IVsWindowFrame frame)
            {
                if (focus) frame.Show(); else frame.ShowNoActivate();
            }
        }

        internal void ShowContextMenu(int menuId, int x, int y)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (GetService(typeof(IMenuCommandService)) is OleMenuCommandService mcs)
                mcs.ShowContextMenu(new CommandID(PackageGuids.CmdSet, menuId), x, y);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Controller?.Dispose();
                if (_rdtCookie != 0 && GetGlobalService(typeof(SVsRunningDocumentTable)) is IVsRunningDocumentTable rdt)
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    rdt.UnadviseRunningDocTableEvents(_rdtCookie);
                }
            }
            base.Dispose(disposing);
        }

        /// <summary>Refreshes the panel when a listed file is saved.</summary>
        private sealed class SaveListener : IVsRunningDocTableEvents3
        {
            private readonly IVsRunningDocumentTable _rdt;
            public SaveListener(IVsRunningDocumentTable rdt) { _rdt = rdt; }

            public int OnAfterSave(uint docCookie)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                _rdt.GetDocumentInfo(docCookie, out _, out _, out _, out var path, out _, out _, out _);
                ReviewController.Instance?.OnDocumentSaved(path);
                return VSConstants.S_OK;
            }

            public int OnAfterFirstDocumentLock(uint docCookie, uint dwRDTLockType, uint dwReadLocksRemaining, uint dwEditLocksRemaining) => VSConstants.S_OK;
            public int OnBeforeLastDocumentUnlock(uint docCookie, uint dwRDTLockType, uint dwReadLocksRemaining, uint dwEditLocksRemaining) => VSConstants.S_OK;
            public int OnAfterAttributeChange(uint docCookie, uint grfAttribs) => VSConstants.S_OK;
            public int OnBeforeDocumentWindowShow(uint docCookie, int fFirstShow, IVsWindowFrame pFrame) => VSConstants.S_OK;
            public int OnAfterDocumentWindowHide(uint docCookie, IVsWindowFrame pFrame) => VSConstants.S_OK;
            public int OnAfterAttributeChangeEx(uint docCookie, uint grfAttribs, IVsHierarchy pHierOld, uint itemidOld, string pszMkDocumentOld, IVsHierarchy pHierNew, uint itemidNew, string pszMkDocumentNew) => VSConstants.S_OK;
            public int OnBeforeSave(uint docCookie) => VSConstants.S_OK;
        }
    }
}
