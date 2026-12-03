using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClaudeChanges.Model;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;

namespace ClaudeChanges.UI
{
    /// <summary>Builds the tree for the active view mode, filter and "hide committed" setting.</summary>
    internal static class TreeBuilder
    {
        public static List<NodeBase> Build(IReadOnlyList<ChangeSet> sets, ViewSettings settings, string filter,
                                           IDictionary<string, bool> expansion, Func<string, ImageMoniker> fileIcon)
        {
            var roots = new List<NodeBase>();
            bool filtering = !string.IsNullOrWhiteSpace(filter);

            foreach (var set in sets)
            {
                var files = set.Files.Where(f => !(settings.HideCommitted && f.Committed)).ToList();
                if (filtering)
                {
                    var header = $"{set.Title} {set.Session} {set.TimeText}";
                    if (!Contains(header, filter))
                        files = files.Where(f => Contains(f.Rel, filter)).ToList();
                    if (files.Count == 0) continue;
                }

                var setNode = new SetNode { Set = set, Key = set.Id, Icon = KnownMonikers.Changeset };
                setNode.UpdateCounts();
                setNode.InitExpanded(filtering || (expansion.TryGetValue(set.Id, out var e) ? e : set.IsNewest));

                foreach (var child in BuildChildren(set, files, settings.ViewMode, fileIcon))
                {
                    child.Parent = setNode;
                    setNode.Children.Add(child);
                }
                InitGroups(setNode, expansion, filtering);
                roots.Add(setNode);
            }
            return roots;
        }

        // Folder/project groups are expanded unless the user collapsed them.
        private static void InitGroups(NodeBase node, IDictionary<string, bool> expansion, bool filtering)
        {
            foreach (var c in node.Children)
            {
                if (c is FileNode) continue;
                c.InitExpanded(filtering || !expansion.TryGetValue(c.Key, out var e) || e);
                InitGroups(c, expansion, filtering);
            }
        }

        private static bool Contains(string text, string filter) =>
            text != null && text.IndexOf(filter.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;

        private static IEnumerable<NodeBase> BuildChildren(ChangeSet set, List<ChangedFile> files, ViewMode mode, Func<string, ImageMoniker> fileIcon)
        {
            switch (mode)
            {
                case ViewMode.Flat:
                    return files.OrderBy(f => f.Rel, StringComparer.OrdinalIgnoreCase).Select(f => MakeFile(f, true, fileIcon));

                case ViewMode.Folder:
                    return FolderGroups(set.Id, files, f => f.RelDir, f => Path.GetDirectoryName(f.Abs), fileIcon);

                case ViewMode.Project:
                    return ProjectGroups(set.Id, files).Select(g =>
                    {
                        var node = MakeProject(set.Id, g.Key, g.First().ProjectDir);
                        foreach (var f in g.OrderBy(f => f.Rel, StringComparer.OrdinalIgnoreCase))
                            node.Children.Add(Parented(MakeFile(f, true, fileIcon), node));
                        return (NodeBase)node;
                    });

                default: // ProjectFolder
                    return ProjectGroups(set.Id, files).Select(g =>
                    {
                        var node = MakeProject(set.Id, g.Key, g.First().ProjectDir);
                        foreach (var folder in FolderGroups(node.Key, g.ToList(), f => DirWithinProject(f), f => Path.GetDirectoryName(f.Abs), fileIcon, "(project folder)"))
                            node.Children.Add(Parented(folder, node));
                        return (NodeBase)node;
                    });
            }
        }

        private static IEnumerable<IGrouping<string, ChangedFile>> ProjectGroups(string setId, List<ChangedFile> files) =>
            files.GroupBy(f => f.ProjectName ?? "Other files", StringComparer.OrdinalIgnoreCase)
                 .OrderBy(g => g.Key == "Other files" ? 1 : 0)
                 .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        private static string DirWithinProject(ChangedFile f)
        {
            var dir = Path.GetDirectoryName(f.Abs);
            if (!string.IsNullOrEmpty(f.ProjectDir) && dir.StartsWith(f.ProjectDir, StringComparison.OrdinalIgnoreCase))
                return dir.Substring(f.ProjectDir.Length).Trim('\\').Replace('\\', '/');
            return f.RelDir;
        }

        private static IEnumerable<NodeBase> FolderGroups(string parentKey, List<ChangedFile> files, Func<ChangedFile, string> dirOf,
                                                          Func<ChangedFile, string> fullDirOf, Func<string, ImageMoniker> fileIcon,
                                                          string rootLabel = "(repository root)")
        {
            foreach (var g in files.GroupBy(dirOf, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var name = string.IsNullOrEmpty(g.Key) ? rootLabel : g.Key.Replace('/', '\\');
                var node = new GroupNode { Key = parentKey + "|d:" + g.Key, Name = name, FullPath = fullDirOf(g.First()), Icon = KnownMonikers.FolderClosed };
                foreach (var f in g.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    node.Children.Add(Parented(MakeFile(f, false, fileIcon), node));
                yield return node;
            }
        }

        private static GroupNode MakeProject(string setId, string name, string dir) =>
            new GroupNode
            {
                Key = setId + "|p:" + name,
                Name = name,
                FullPath = dir,
                IsProject = true,
                Icon = name == "Other files" ? KnownMonikers.FolderClosed : KnownMonikers.Application,
            };

        private static FileNode MakeFile(ChangedFile f, bool showFolder, Func<string, ImageMoniker> fileIcon) =>
            new FileNode { File = f, ShowFolder = showFolder, Key = f.Key, Icon = fileIcon(f.Abs) };

        private static NodeBase Parented(NodeBase child, NodeBase parent)
        {
            child.Parent = parent;
            return child;
        }
    }
}
