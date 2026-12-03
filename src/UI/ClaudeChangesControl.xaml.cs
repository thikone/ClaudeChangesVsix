using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ClaudeChanges.Services;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace ClaudeChanges.UI
{
    public partial class ClaudeChangesControl : UserControl
    {
        private readonly ObservableCollection<NodeBase> _roots = new ObservableCollection<NodeBase>();
        private readonly Dictionary<string, ImageMoniker> _iconCache = new Dictionary<string, ImageMoniker>(StringComparer.OrdinalIgnoreCase);
        private string _filter;
        private bool _stylesApplied;

        public ClaudeChangesControl()
        {
            InitializeComponent();
            Tree.ItemsSource = _roots;
            Loaded += OnLoaded;
            IsVisibleChanged += (s, e) => ReviewController.Instance?.SetWindowVisible(IsVisible);
            Tree.MouseDoubleClick += OnDoubleClick;
            Tree.PreviewMouseRightButtonDown += OnRightButtonDown;
            Tree.MouseRightButtonUp += OnRightButtonUp;
            Tree.PreviewKeyDown += OnKeyDown;
            Tree.SelectedItemChanged += (s, e) => Selected = e.NewValue as NodeBase;
        }

        internal static ClaudeChangesControl Current { get; private set; }
        internal NodeBase Selected { get; private set; }
        internal IReadOnlyList<NodeBase> Roots => _roots;

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Current = this;
            if (!_stylesApplied)
            {
                _stylesApplied = true;
                Tree.SetResourceReference(StyleProperty, VsResourceKeys.ThemedDialogTreeViewStyleKey);
                var baseStyle = TryFindResource(VsResourceKeys.ThemedDialogTreeViewItemStyleKey) as Style;
                var style = new Style(typeof(TreeViewItem), baseStyle);
                style.Setters.Add(new Setter(TreeViewItem.IsExpandedProperty, new Binding(nameof(NodeBase.IsExpanded)) { Mode = BindingMode.TwoWay }));
                style.Setters.Add(new Setter(TreeViewItem.IsSelectedProperty, new Binding(nameof(NodeBase.IsSelected)) { Mode = BindingMode.TwoWay }));
                // Must be handled on the item: the TreeView's ScrollViewer sits between item and TreeView.
                style.Setters.Add(new EventSetter(RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(OnRequestBringIntoView)));
                Tree.ItemContainerStyle = style;

                var controller = ReviewController.Instance;
                if (controller != null) controller.Changed += (s2, e2) => Rebuild();
            }
            Rebuild();
        }

        /// <summary>Rebuilds the tree from the controller, keeping the selection.</summary>
        internal void Rebuild()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var controller = ReviewController.Instance;
            if (controller == null) return;
            var selectedKey = Selected?.Key;

            var nodes = TreeBuilder.Build(controller.Sets, controller.Settings, _filter, controller.Expansion, FileIcon);
            _roots.Clear();
            foreach (var n in nodes) _roots.Add(n);

            if (_roots.Count == 0)
            {
                EmptyMessage.Text = !string.IsNullOrWhiteSpace(_filter) ? "No changed files match the search." : controller.EmptyText;
                EmptyMessage.Visibility = Visibility.Visible;
            }
            else
            {
                EmptyMessage.Visibility = Visibility.Collapsed;
            }

            if (selectedKey != null)
            {
                var again = AllNodes().FirstOrDefault(n => n.Key == selectedKey);
                if (again != null) again.IsSelected = true;
            }
        }

        internal int SetFilter(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _filter = text;
            Rebuild();
            return AllNodes().OfType<FileNode>().Count();
        }

        internal IEnumerable<NodeBase> AllNodes()
        {
            var stack = new Stack<NodeBase>(_roots.Reverse());
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                yield return n;
                for (int i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
            }
        }

        /// <summary>Selects a node, expanding its ancestors, and scrolls it into view.</summary>
        internal void SelectNode(NodeBase node)
        {
            for (var p = node.Parent; p != null; p = p.Parent) p.IsExpanded = true;
            node.IsSelected = true;
            Tree.UpdateLayout();
            FindContainer(Tree, node)?.Focus(); // scrolling is handled by OnRequestBringIntoView
        }

        /// <summary>
        /// WPF scrolls a focused/selected TreeViewItem into view horizontally too, which hides the expanders of
        /// long rows. Scroll vertically only, like Solution Explorer.
        /// </summary>
        private void OnRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
        {
            // The target is the TreeViewItem or (on selection) its header element.
            var item = ItemFrom(e.TargetObject as DependencyObject);
            if (item == null) return;
            e.Handled = true;
            var sv = FindDescendant<ScrollViewer>(Tree);
            if (sv == null) return;
            var header = item.Template?.FindName("PART_Header", item) as FrameworkElement ?? item;
            if (!header.IsDescendantOf(sv)) return;
            double top = header.TransformToAncestor(sv).Transform(new Point(0, 0)).Y;
            double height = Math.Min(header.ActualHeight, sv.ViewportHeight);
            if (top < 0) sv.ScrollToVerticalOffset(sv.VerticalOffset + top);
            else if (top + height > sv.ViewportHeight) sv.ScrollToVerticalOffset(sv.VerticalOffset + top + height - sv.ViewportHeight);
        }

        private static T FindDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) return match;
                var deeper = FindDescendant<T>(child);
                if (deeper != null) return deeper;
            }
            return null;
        }

        private static TreeViewItem FindContainer(ItemsControl parent, NodeBase node)
        {
            var path = new Stack<NodeBase>();
            for (var n = node; n != null; n = n.Parent) path.Push(n);
            ItemsControl current = parent;
            TreeViewItem item = null;
            foreach (var n in path)
            {
                current.UpdateLayout();
                item = current.ItemContainerGenerator.ContainerFromItem(n) as TreeViewItem;
                if (item == null) return null;
                current = item;
            }
            return item;
        }

        private ImageMoniker FileIcon(string path)
        {
            var ext = Path.GetExtension(path) ?? "";
            if (_iconCache.TryGetValue(ext, out var m)) return m;
            m = KnownMonikers.Document;
            try
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (Package.GetGlobalService(typeof(SVsImageService)) is IVsImageService2 images)
                {
                    var found = images.GetImageMonikerForFile(path);
                    if (found.Guid != Guid.Empty) m = found;
                }
            }
            catch { }
            _iconCache[ext] = m;
            return m;
        }

        // ------------------------------------------------------------------ input

        private static TreeViewItem ItemFrom(DependencyObject source)
        {
            while (source != null && !(source is TreeViewItem))
                source = source is Visual || source is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
            return source as TreeViewItem;
        }

        private static bool IsInsideCheckBox(DependencyObject source)
        {
            while (source != null && !(source is TreeViewItem))
            {
                if (source is CheckBox) return true;
                source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
            }
            return false;
        }

        private void OnDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (IsInsideCheckBox(e.OriginalSource as DependencyObject)) return;
            if (ItemFrom(e.OriginalSource as DependencyObject)?.DataContext is FileNode file)
            {
                e.Handled = true;
                Actions.DoubleClick(file.File);
            }
        }

        private void OnRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var item = ItemFrom(e.OriginalSource as DependencyObject);
            if (item == null) return;
            item.IsSelected = true;
            item.Focus();
        }

        private void OnRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            var item = ItemFrom(e.OriginalSource as DependencyObject);
            if (item == null) return;
            e.Handled = true;
            var p = PointToScreen(e.GetPosition(this));
            ShowContextMenu(item.DataContext as NodeBase, p);
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            var node = Selected;
            if (node == null) return;
            if (e.Key == Key.Enter && node is FileNode f1)
            {
                e.Handled = true;
                Actions.DoubleClick(f1.File);
            }
            else if (e.Key == Key.Space && node is FileNode f2)
            {
                e.Handled = true;
                f2.IsReviewed = !f2.IsReviewed;
            }
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                Actions.CopyFullPath(node);
            }
            else if (e.Key == Key.Apps || (e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift) || (e.Key == Key.System && e.SystemKey == Key.F10))
            {
                e.Handled = true;
                var container = FindContainer(Tree, node);
                var p = container != null ? container.PointToScreen(new Point(20, container.ActualHeight > 0 ? 16 : 0)) : PointToScreen(new Point(20, 20));
                ShowContextMenu(node, p);
            }
        }

        private static void ShowContextMenu(NodeBase node, Point screen)
        {
            if (node == null) return;
            int menu = node is FileNode ? PackageIds.FileContextMenu
                     : node is SetNode ? PackageIds.SetContextMenu
                     : PackageIds.GroupContextMenu;
            ClaudeChangesPackage.Instance?.ShowContextMenu(menu, (int)screen.X, (int)screen.Y);
        }
    }

    internal sealed class StatusBrushConverter : IValueConverter
    {
        private static readonly Brush Modified = Frozen(Color.FromRgb(0x4A, 0x90, 0xE2));
        private static readonly Brush Added = Frozen(Color.FromRgb(0x4F, 0xA6, 0x4F));
        private static readonly Brush Deleted = Frozen(Color.FromRgb(0xE0, 0x55, 0x61));
        private static readonly Brush Renamed = Frozen(Color.FromRgb(0xB1, 0x80, 0xD7));
        private static readonly Brush Other = Frozen(Color.FromRgb(0x90, 0x90, 0x90));

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            switch (value as string)
            {
                case "M": return Modified;
                case "A": return Added;
                case "D": return Deleted;
                case "R": return Renamed;
                default: return Other;
            }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
