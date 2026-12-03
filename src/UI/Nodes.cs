using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using ClaudeChanges.Model;
using Microsoft.VisualStudio.Imaging.Interop;

namespace ClaudeChanges.UI
{
    internal abstract class NodeBase : INotifyPropertyChanged
    {
        private bool _isExpanded;
        private bool _isSelected;

        public string Key { get; set; }
        public NodeBase Parent { get; set; }
        public ObservableCollection<NodeBase> Children { get; } = new ObservableCollection<NodeBase>();
        public ImageMoniker Icon { get; set; }

        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                if (ReviewController.Instance != null && Key != null) ReviewController.Instance.Expansion[Key] = value;
                OnPropertyChanged();
            }
        }

        /// <summary>Initial expansion without recording it as a user choice.</summary>
        public void InitExpanded(bool value) => _isExpanded = value;

        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected == value) return; _isSelected = value; OnPropertyChanged(); }
        }

        /// <summary>All file nodes below this node, in tree order.</summary>
        public IEnumerable<FileNode> FileNodes()
        {
            if (this is FileNode self) { yield return self; yield break; }
            foreach (var c in Children)
                foreach (var f in c.FileNodes())
                    yield return f;
        }

        public SetNode OwningSet()
        {
            NodeBase n = this;
            while (n != null && !(n is SetNode)) n = n.Parent;
            return (SetNode)n;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        public void Raise(string name) => OnPropertyChanged(name);
    }

    internal sealed class SetNode : NodeBase
    {
        public ChangeSet Set { get; set; }
        public string TimeText => Set.TimeText;
        public string CountText { get; set; }
        public string AddedText { get; set; }
        public string RemovedText { get; set; }
        public string Title => string.IsNullOrEmpty(Set.Title) ? "(unnamed session)" : Set.Title;
        public string SessionText => string.IsNullOrEmpty(Set.Session) ? "" : $"[{Set.SessionShort}]";
        public string ToolTip =>
            $"Change set {Set.Time:G}\nSession: {Title}\nSession ID: {Set.Session}\nFolder: {Set.Cwd}\n{Set.Files.Count} file(s)";

        public void UpdateCounts()
        {
            var files = Set.Files;
            int reviewed = files.Count(f => f.Reviewed);
            CountText = $"{files.Count} file{(files.Count == 1 ? "" : "s")}" + (reviewed > 0 ? $" ({reviewed} reviewed)" : "");
            int add = files.Sum(f => f.Stat.Added), rem = files.Sum(f => f.Stat.Removed);
            AddedText = add > 0 ? "+" + add : "";
            RemovedText = rem > 0 ? "−" + rem : "";
            Raise(nameof(CountText));
        }
    }

    internal sealed class GroupNode : NodeBase
    {
        public string Name { get; set; }
        public string FullPath { get; set; }
        public bool IsProject { get; set; }
        public string ToolTip => FullPath ?? Name;
    }

    internal sealed class FileNode : NodeBase
    {
        public ChangedFile File { get; set; }
        public bool ShowFolder { get; set; }

        public string Name => File.Name;
        public string Folder => ShowFolder ? File.RelDir.Replace('/', '\\') : "";
        public string StatusLetter => File.StatusLetter;
        public string AddedText => File.Stat.Binary ? "bin" : (File.Stat.Added > 0 ? "+" + File.Stat.Added : "");
        public string RemovedText => File.Stat.Binary ? "" : (File.Stat.Removed > 0 ? "−" + File.Stat.Removed : "");
        public string TimeText => File.TouchedTicks > 0
            ? new System.DateTime(File.TouchedTicks, System.DateTimeKind.Utc).ToLocalTime().ToString("HH:mm")
            : "";
        public bool ChangedSinceClaude => File.ChangedSinceClaude;
        public bool ChangedAgainLater => File.ChangedAgainLater;
        public bool Committed => File.Committed;
        public double RowOpacity => File.Committed ? 0.5 : (File.Reviewed ? 0.7 : 1.0);

        public bool IsReviewed
        {
            get => File.Reviewed;
            set
            {
                if (File.Reviewed == value) return;
                ReviewController.Instance?.SetReviewed(File, value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(RowOpacity));
                OwningSet()?.UpdateCounts();
            }
        }

        public string ToolTip
        {
            get
            {
                var lines = new List<string> { File.Abs };
                if (File.Committed) lines.Add("No longer changed (committed or reverted).");
                if (!File.Exists) lines.Add("File was deleted.");
                if (File.ChangedSinceClaude) lines.Add("✎ Modified after Claude touched it.");
                if (File.ChangedAgainLater) lines.Add("↻ Claude changed this file again in a later set.");
                if (File.BaseMissing) lines.Add("The pre-turn version is no longer in the git object store; compared with HEAD instead.");
                lines.Add(File.Base == "HEAD" ? "Before this turn: same as HEAD."
                        : File.Base == "empty" ? "Before this turn: file did not exist."
                        : "Before this turn: had uncommitted changes (saved snapshot " + File.Base.Substring(0, 8) + ").");
                return string.Join("\n", lines);
            }
        }
    }
}
