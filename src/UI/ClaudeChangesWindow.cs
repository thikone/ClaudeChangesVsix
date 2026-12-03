using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using Microsoft.Internal.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace ClaudeChanges.UI
{
    [Guid(PackageGuids.ToolWindowString)]
    public sealed class ClaudeChangesWindow : ToolWindowPane
    {
        public ClaudeChangesWindow() : base(null)
        {
            Caption = "Claude Changes";
            BitmapImageMoniker = KnownMonikers.Changeset;
            ToolBar = new CommandID(PackageGuids.CmdSet, PackageIds.Toolbar);
            Content = new ClaudeChangesControl();
        }

        private ClaudeChangesControl Control => (ClaudeChangesControl)Content;

        // Native tool-window search box, as in Solution Explorer.
        public override bool SearchEnabled => true;

        public override IVsSearchTask CreateSearch(uint dwCookie, IVsSearchQuery pSearchQuery, IVsSearchCallback pSearchCallback) =>
            new SearchTask(dwCookie, pSearchQuery, pSearchCallback, Control);

        public override void ClearSearch()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Control.SetFilter(null);
        }

        public override void ProvideSearchSettings(IVsUIDataSource pSearchSettings)
        {
            Utilities.SetValue(pSearchSettings, SearchSettingsDataSource.SearchStartTypeProperty.Name, (uint)VSSEARCHSTARTTYPE.SST_INSTANT);
            Utilities.SetValue(pSearchSettings, SearchSettingsDataSource.SearchWatermarkProperty.Name, "Search Claude Changes");
        }

        private sealed class SearchTask : VsSearchTask
        {
            private readonly ClaudeChangesControl _control;

            public SearchTask(uint cookie, IVsSearchQuery query, IVsSearchCallback callback, ClaudeChangesControl control)
                : base(cookie, query, callback)
            {
                _control = control;
            }

            protected override void OnStartSearch()
            {
                int count = 0;
                ThreadHelper.JoinableTaskFactory.Run(async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    count = _control.SetFilter(SearchQuery.SearchString);
                });
                SearchResults = (uint)count;
                base.OnStartSearch();
            }

            protected override void OnStopSearch() => SearchResults = 0;
        }
    }
}
