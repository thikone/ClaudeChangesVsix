using System;
using System.ComponentModel;
using Microsoft.VisualStudio.Settings;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Settings;

namespace ClaudeChanges
{
    internal enum ViewMode { Flat = 0, Folder = 1, Project = 2, ProjectFolder = 3 }
    internal enum DoubleClickMode { Open = 0, DiffSplit = 1, DiffInline = 2 }
    internal enum BaseMode { Head = 0, Turn = 1 }

    /// <summary>Toolbar state, remembered in the VS user settings store.</summary>
    internal sealed class ViewSettings
    {
        private const string Collection = "ClaudeChanges";
        private readonly WritableSettingsStore _store;

        public ViewMode ViewMode { get; set; } = ViewMode.Folder;
        public DoubleClickMode DoubleClick { get; set; } = DoubleClickMode.Open;
        public BaseMode Base { get; set; } = BaseMode.Head;
        public bool HideCommitted { get; set; } = true;
        public bool AutoPin { get; set; } = false;

        public ViewSettings(IServiceProvider sp)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                _store = new ShellSettingsManager(sp).GetWritableSettingsStore(SettingsScope.UserSettings);
                if (!_store.CollectionExists(Collection)) return;
                ViewMode = (ViewMode)_store.GetInt32(Collection, nameof(ViewMode), (int)ViewMode);
                DoubleClick = (DoubleClickMode)_store.GetInt32(Collection, nameof(DoubleClick), (int)DoubleClick);
                Base = (BaseMode)_store.GetInt32(Collection, nameof(Base), (int)Base);
                HideCommitted = _store.GetBoolean(Collection, nameof(HideCommitted), HideCommitted);
                AutoPin = _store.GetBoolean(Collection, nameof(AutoPin), AutoPin);
            }
            catch { }
        }

        public void Save()
        {
            if (_store == null) return;
            try
            {
                if (!_store.CollectionExists(Collection)) _store.CreateCollection(Collection);
                _store.SetInt32(Collection, nameof(ViewMode), (int)ViewMode);
                _store.SetInt32(Collection, nameof(DoubleClick), (int)DoubleClick);
                _store.SetInt32(Collection, nameof(Base), (int)Base);
                _store.SetBoolean(Collection, nameof(HideCommitted), HideCommitted);
                _store.SetBoolean(Collection, nameof(AutoPin), AutoPin);
            }
            catch { }
        }
    }

    /// <summary>Tools › Options › Claude Changes › General.</summary>
    [System.Runtime.InteropServices.Guid(PackageGuids.OptionsPageString)]
    public sealed class OptionsPage : DialogPage
    {
        [Category("History")]
        [DisplayName("Change sets to show")]
        [Description("How many of the most recent change sets the panel loads from .git/claude-review/turns.jsonl.")]
        public int HistoryDepth { get; set; } = 100;

        [Category("Refresh")]
        [DisplayName("Poll interval (seconds)")]
        [Description("While the panel is visible, listed files are re-checked for changes at this interval (in addition to file-system and save notifications).")]
        public int PollSeconds { get; set; } = 5;

        [Category("Git")]
        [DisplayName("git executable")]
        [Description("Path to git.exe. 'git' searches PATH and falls back to the Git bundled with Visual Studio. The extension only runs read-only git commands.")]
        public string GitExecutable { get; set; } = "git";

        [Category("Notifications")]
        [DisplayName("Status bar message on new change set")]
        public bool StatusBarMessage { get; set; } = true;

        protected override void OnApply(PageApplyEventArgs e)
        {
            if (HistoryDepth < 1) HistoryDepth = 1;
            if (PollSeconds < 1) PollSeconds = 1;
            base.OnApply(e);
            Data.GitReader.ResetExecutable();
            ReviewController.Instance?.RequestRefresh(full: true);
        }
    }
}
