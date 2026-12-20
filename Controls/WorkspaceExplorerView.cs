using LocalLlm.Gui.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace LocalLlm.Gui.Controls;

public sealed partial class WorkspaceExplorerView : Grid
{
    public event Action<string>? FileOpenRequested;
    public event Action<string>? FileEditRequested;
    public event Action<string, string>? PathRenamed;
    public event Action? ExpansionChanged;
    public bool IsExpanded { get; private set; } = true;
    private TreeView tree => ExplorerTree;
    private TextBlock status => ExplorerStatus;
    private readonly HashSet<TreeViewNode> loading = new();
    private string workspace = "";
    private string workspaceDisplayName = "";
    private int version;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer refreshTimer;
    private bool refreshChecking;
    private readonly HashSet<string> selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private string? selectionAnchor;
    private bool changingSelection;

    public WorkspaceExplorerView()
    {
        InitializeComponent();
        refreshTimer = DispatcherQueue.CreateTimer();
        refreshTimer.Interval = TimeSpan.FromSeconds(3);
        refreshTimer.Tick += async (_, _) => await CheckForChangesAsync();
        Loaded += (_, _) => refreshTimer.Start();
        Unloaded += (_, _) => refreshTimer.Stop();
        RefreshButton.Click += async (_, _) => await RunCommandAsync(() => ReloadAsync());
        NewFileButton.Click += async (_, _) => await RunCommandAsync(() => CreateItemAsync(false, CreationDirectory()));
        NewFolderButton.Click += async (_, _) => await RunCommandAsync(() => CreateItemAsync(true, CreationDirectory()));
        tree.Expanding += async (_, args) => await LoadNodeAsync(args.Node, version);
        tree.ItemInvoked += (_, args) => {
            if (args.InvokedItem is TreeViewNode { Content: WorkspaceEntry { CanExpand: true } } node)
                node.IsExpanded = !node.IsExpanded;
            else if (args.InvokedItem is TreeViewNode { Content: WorkspaceEntry { IsDirectory: false } entry }) OpenFile(entry);
        };
        tree.ContextRequested += OnContextRequested;
        tree.SelectionChanged += (_, _) => {
            if (changingSelection) return;
            selectedPaths.Clear();
            if (tree.SelectedNode?.Content is WorkspaceEntry selected) {
                selectedPaths.Add(selected.Path);
                selectionAnchor = selected.Path;
            }
            UpdateSelectionVisuals();
        };
        tree.PreviewKeyDown += OnKeyDown;
    }

    private void OnWorkspaceNodeLoaded(object sender, RoutedEventArgs args)
    {
        UpdateSelectionVisual((Grid)sender);
        // Keep WinUI's item template and adjust the two spacing values it doesn't expose.
        Grid? itemLayout = null;
        for (DependencyObject? parent = VisualTreeHelper.GetParent((Grid)sender);
             parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is Grid { Name: "MultiSelectGrid" } grid) itemLayout = grid;
            if (parent is not TreeViewItem item) continue;
            if (itemLayout is null) return;

            itemLayout.SetBinding(Grid.PaddingProperty, new Binding
            {
                Source = item,
                Path = new PropertyPath("TreeViewItemTemplateSettings.Indentation"),
                Converter = compactIndentation
            });

            foreach (UIElement child in itemLayout.Children)
            {
                if (child is Grid { Name: "ExpandCollapseChevron" } chevron)
                {
                    Thickness padding = chevron.Padding;
                    chevron.Padding = new Thickness(padding.Left, padding.Top, 6, padding.Bottom);
                    break;
                }
            }
            return;
        }
    }

    private IEnumerable<TreeViewNode> VisibleNodes()
    {
        foreach (var root in tree.RootNodes)
            foreach (var node in Visible(root)) yield return node;
        static IEnumerable<TreeViewNode> Visible(TreeViewNode node)
        {
            yield return node;
            if (node.IsExpanded)
                foreach (var child in node.Children)
                    foreach (var nested in Visible(child)) yield return nested;
        }
    }

    private void OnNodePointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!args.GetCurrentPoint((Grid)sender).Properties.IsLeftButtonPressed ||
            ((Grid)sender).Tag is not WorkspaceEntry entry) return;
        bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (!ctrl && !shift) {
            selectedPaths.Clear();
            selectedPaths.Add(entry.Path);
            selectionAnchor = entry.Path;
            UpdateSelectionVisuals();
            return;
        }
        var nodes = VisibleNodes().ToArray();
        var target = Array.FindIndex(nodes, n => n.Content is WorkspaceEntry e && e.Path.Equals(entry.Path, StringComparison.OrdinalIgnoreCase));
        if (target < 0) return;
        if (shift) {
            var anchor = Array.FindIndex(nodes, n => n.Content is WorkspaceEntry e && e.Path.Equals(selectionAnchor, StringComparison.OrdinalIgnoreCase));
            if (anchor < 0) anchor = target;
            if (!ctrl) selectedPaths.Clear();
            for (int i = Math.Min(anchor, target); i <= Math.Max(anchor, target); i++)
                selectedPaths.Add(((WorkspaceEntry)nodes[i].Content).Path);
        }
        else {
            if (!selectedPaths.Remove(entry.Path)) selectedPaths.Add(entry.Path);
            selectionAnchor = entry.Path;
        }
        changingSelection = true;
        try { tree.SelectedNode = selectedPaths.Contains(entry.Path) ? nodes[target] : nodes.FirstOrDefault(n => n.Content is WorkspaceEntry e && selectedPaths.Contains(e.Path)); }
        finally { changingSelection = false; }
        UpdateSelectionVisuals();
        args.Handled = true;
    }

    private void UpdateSelectionVisuals()
    {
        foreach (var node in WalkNodes()) {
            if (tree.ContainerFromNode(node) is TreeViewItem item && FindNodeGrid(item) is Grid grid)
                UpdateSelectionVisual(grid);
        }
    }

    private static Grid? FindNodeGrid(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Grid { Tag: WorkspaceEntry } grid) return grid;
            if (FindNodeGrid(child) is Grid found) return found;
        }
        return null;
    }

    private void UpdateSelectionVisual(Grid grid)
    {
        for (DependencyObject? parent = grid; parent != null; parent = VisualTreeHelper.GetParent(parent)) {
            if (parent is not TreeViewItem item) continue;
            if (FindSelectionIndicator(item) is { } indicator)
                indicator.Opacity = grid.Tag is WorkspaceEntry entry && selectedPaths.Contains(entry.Path) ? 1 : 0;
            break;
        }
    }

    private static Microsoft.UI.Xaml.Shapes.Rectangle? FindSelectionIndicator(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Microsoft.UI.Xaml.Shapes.Rectangle { Name: "SelectionIndicator" } indicator) return indicator;
            if (FindSelectionIndicator(child) is { } found) return found;
        }
        return null;
    }

    static readonly CompactIndentationConverter compactIndentation = new();

    sealed class CompactIndentationConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) =>
            value is Thickness indent
                ? new Thickness(indent.Left * 0.625, indent.Top, indent.Right * 0.625, indent.Bottom)
                : DependencyProperty.UnsetValue;

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotSupportedException();
    }

    public void SetWorkspace(string path, string? displayName = null)
    {
        path = string.IsNullOrWhiteSpace(path) ? "" : path;
        displayName = displayName?.Trim() ?? "";
        if (string.Equals(workspace, path, StringComparison.OrdinalIgnoreCase) && workspaceDisplayName == displayName) return;
        workspace = path;
        workspaceDisplayName = displayName;
        ToolTipService.SetToolTip(this, workspace);
        _ = ReloadAsync();
    }

    private void OnToggleSection(object sender, RoutedEventArgs args)
        => SetExpanded(!IsExpanded);

    public void SetExpanded(bool expanded)
    {
        IsExpanded = expanded;
        ExplorerTree.Visibility = IsExpanded ? Visibility.Visible : Visibility.Collapsed;
        ExplorerStatus.Visibility = IsExpanded && ExplorerStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ExplorerSectionChevron.Glyph = IsExpanded ? "\uE70D" : "\uE76C";
        RowSpacing = IsExpanded ? 6 : 0;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExplorerSectionToggle, IsExpanded ? "エクスプローラーを折りたたむ" : "エクスプローラーを展開");
        ExpansionChanged?.Invoke();
    }

    private async Task ReloadAsync(string? revealPath = null)
    {
        var expanded = WalkNodes().Where(node => node.IsExpanded).Select(node => ((WorkspaceEntry)node.Content).Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedPath = revealPath ?? (tree.SelectedNode?.Content as WorkspaceEntry)?.Path;
        var previousSelection = revealPath == null ? selectedPaths.ToArray() : Array.Empty<string>();
        var revision = ++version;
        tree.RootNodes.Clear(); loading.Clear(); status.Visibility = Visibility.Collapsed;
        if (workspace.Length == 0) return;
        try {
            var path = Path.GetFullPath(workspace);
            if (selectedPath != null) {
                for (var parent = Path.GetDirectoryName(selectedPath); parent != null && (parent.Equals(path, StringComparison.OrdinalIgnoreCase) || parent.StartsWith(Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)); parent = Path.GetDirectoryName(parent)) expanded.Add(parent);
                if (await Task.Run(() => Directory.Exists(selectedPath))) expanded.Add(selectedPath);
                if (revision != version) return;
            }
            var name = workspaceDisplayName.Length > 0 ? workspaceDisplayName : Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            var root = CreateNode(new WorkspaceEntry(name.Length == 0 ? path : name, path, true, false));
            tree.RootNodes.Add(root);
            await LoadNodeAsync(root, revision);
            if (revision != version) return;
            root.IsExpanded = true;
            await RestoreExpandedAsync(root, expanded, revision);
            if (revision == version && selectedPath != null)
                tree.SelectedNode = WalkNodes().FirstOrDefault(node => ((WorkspaceEntry)node.Content).Path.Equals(selectedPath, StringComparison.OrdinalIgnoreCase));
            if (revision == version && previousSelection.Length > 0) {
                var existing = WalkNodes().Select(node => ((WorkspaceEntry)node.Content).Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                selectedPaths.Clear();
                foreach (var item in previousSelection) if (existing.Contains(item)) selectedPaths.Add(item);
                UpdateSelectionVisuals();
            }
        }
        catch (Exception ex) { if (revision == version) ShowStatus(ex.Message); }
    }

    // Only inspect directories already shown in the tree; collapsed folders are
    // read when expanded. Avoid rebuilding the tree when nothing has changed.
    private async Task CheckForChangesAsync()
    {
        if (refreshChecking || operationRunning || loading.Count != 0 || !IsExpanded || workspace.Length == 0 || tree.RootNodes.Count == 0) return;
        refreshChecking = true;
        int revision = version;
        try {
            var nodes = WalkNodes().Where(node => node.IsExpanded && !node.HasUnrealizedChildren && node.Content is WorkspaceEntry { CanExpand: true })
                .Select(node => (Node: node, Path: ((WorkspaceEntry)node.Content).Path)).ToArray();
            bool changed = false;
            foreach (var item in nodes) {
                IReadOnlyList<WorkspaceEntry> entries;
                try { entries = await Task.Run(() => WorkspaceFiles.ReadDirectory(item.Path)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { changed = true; break; }
                if (revision != version || operationRunning || !refreshTimer.IsRunning) return;
                if (!item.Node.IsExpanded || item.Node.HasUnrealizedChildren || loading.Contains(item.Node)) continue;
                if (!item.Node.Children.Select(child => (WorkspaceEntry)child.Content).SequenceEqual(entries)) { changed = true; break; }
            }
            if (changed && revision == version && !operationRunning && loading.Count == 0 && IsExpanded && refreshTimer.IsRunning) await ReloadAsync();
        }
        finally { refreshChecking = false; }
    }

    private IEnumerable<TreeViewNode> WalkNodes()
    {
        foreach (var root in tree.RootNodes) foreach (var node in Walk(root)) yield return node;
        static IEnumerable<TreeViewNode> Walk(TreeViewNode node)
        {
            yield return node;
            foreach (var child in node.Children) foreach (var nested in Walk(child)) yield return nested;
        }
    }

    private async Task RestoreExpandedAsync(TreeViewNode node, HashSet<string> expanded, int revision)
    {
        foreach (var child in node.Children.ToArray()) {
            if (revision != version) return;
            if (child.Content is WorkspaceEntry { CanExpand: true } entry && expanded.Contains(entry.Path)) {
                await LoadNodeAsync(child, revision);
                if (revision != version) return;
                child.IsExpanded = true;
                await RestoreExpandedAsync(child, expanded, revision);
            }
        }
    }

    private static TreeViewNode CreateNode(WorkspaceEntry entry)
    {
        // RootNodes templates receive a TreeViewNode, whose Content must be data.
        return new TreeViewNode { Content = entry, HasUnrealizedChildren = entry.CanExpand };
    }

    private async Task LoadNodeAsync(TreeViewNode node, int revision)
    {
        if (!node.HasUnrealizedChildren || node.Content is not WorkspaceEntry entry || !loading.Add(node)) return;
        try {
            var entries = await Task.Run(() => WorkspaceFiles.ReadDirectory(entry.Path));
            if (revision != version) return;
            node.Children.Clear();
            foreach (var child in entries) node.Children.Add(CreateNode(child));
            node.HasUnrealizedChildren = false;
        }
        catch (Exception ex) { if (revision == version) ShowStatus(ex.Message); }
        finally { loading.Remove(node); }
    }

    private async void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (tree.SelectedNode is not { Content: WorkspaceEntry entry } node) return;
        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        Func<Task>? action = args.Key switch {
            VirtualKey.C when ctrl => () => CopyItemsAsync(SelectedEntries(entry), false),
            VirtualKey.X when ctrl => () => CopyItemsAsync(SelectedEntries(entry), true),
            VirtualKey.V when ctrl => () => PasteAsync(entry),
            VirtualKey.F2 when selectedPaths.Count <= 1 => () => RenameItemAsync(entry),
            VirtualKey.Delete => () => DeleteItemsAsync(SelectedEntries(entry)),
            _ => null
        };
        if (action != null) { args.Handled = true; await RunCommandAsync(action); return; }
        if (args.Key == VirtualKey.Enter) {
            args.Handled = true;
            if (entry.CanExpand) node.IsExpanded = !node.IsExpanded;
            else if (!entry.IsDirectory) OpenFile(entry);
        }
    }

    private void OpenFile(WorkspaceEntry entry)
    {
        try { FileOpenRequested?.Invoke(entry.Path); }
        catch (Exception ex) { ShowStatus(ex.Message); }
    }

    private void ShowStatus(string message) { status.Text = message; status.Visibility = IsExpanded ? Visibility.Visible : Visibility.Collapsed; }
}
