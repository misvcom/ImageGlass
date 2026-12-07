/*
ImageGlass - A Fast, Seamless Photo Viewer
Copyright (C) 2010 - 2027 DUONG DIEU PHAP
Project homepage: https://imageglass.org

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ImageGlass.Common;
using ImageGlass.Common.Localization;
using ImageGlass.Common.Photoing;
using ImageGlass.Common.ServiceProviders;
using ImageGlass.Common.Types;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace ImageGlass.UI;

/// <summary>
/// The folder browser displayed above the gallery: the folder tree of the file system,
/// selecting a folder raises <see cref="FolderActivated"/>.
/// </summary>
public partial class GalleryFolderBrowser : PhControl
{
    private static readonly StringComparison PATH_COMPARISON = OperatingSystem.IsLinux()
        ? StringComparison.Ordinal
        : StringComparison.OrdinalIgnoreCase;


    // true while the tree selection is changed in code, to ignore the selection event
    private bool _isUpdatingSelection;

    // a newer selection wins over the running one
    private int _selectGeneration;

    // the tree node of the current folder
    private TreeViewItem? _selectedItem;

    // null = no folder is shown
    private string? _currentDir;

    // the folder the tree may browse from, null = the whole file system
    private string? _browsingRoot;

    // the nodes whose sub-folders are fully loaded
    private readonly HashSet<TreeViewItem> _loadedItems = [];

    // the running sub-folder enumerations
    private readonly Dictionary<TreeViewItem, Task> _loadingTasks = [];

    private bool _isInitialized;


    // events
    public event TEventHandler<GalleryFolderBrowser, GalleryFolderEventArgs>? FolderActivated;


    public GalleryFolderBrowser()
    {
        InitializeComponent();

        // the arrow keys browse the gallery instead of the tree: the tree's own keyboard
        // navigation would move the selection, which opens that folder
        PART_Tree.AddHandler(KeyDownEvent, PART_Tree_KeyDown, RoutingStrategies.Tunnel);
    }



    #region Override Methods

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        Core.Photos.PropertyChanged += Photos_PropertyChanged;
        Core.Config.PropertyChanged += Config_PropertyChanged;

        // the tree is rebuilt only when the browsing root changes
        var root = Core.Config.DefaultDirectoryRoot;
        if (!_isInitialized || !IsSameRoot(root, _browsingRoot))
        {
            _isInitialized = true;
            _browsingRoot = root;
            BuildTree();
        }

        // show the folder of the loaded photos, else the one selected last time (or the
        // default directory), without starting a load
        _currentDir = GetInitialDir();
        UpdatePathText();
        _ = SelectFolderAsync(_currentDir);
    }


    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);

        Core.Photos.PropertyChanged -= Photos_PropertyChanged;
        Core.Config.PropertyChanged -= Config_PropertyChanged;
    }


    protected override void OnIgLanguageChanged()
    {
        base.OnIgLanguageChanged();

        ToolTip.SetTip(PART_BtnUp, Core.Lang[LangId._FolderBrowserParent]);
        ToolTip.SetTip(PART_BtnBrowse, Core.Lang[LangId._Browse]);

        UpdatePathText();
    }

    #endregion // Override Methods



    #region Photo Sync

    private void Photos_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PhotoManager.DistinctDirs)) return;

        // the property is assigned from the file-searching thread
        Dispatcher.UIThread.Post(SyncToPhotoDir);
    }


    /// <summary>
    /// Follows the folder of the loaded photos, e.g. after a file is opened from somewhere else.
    /// </summary>
    private void SyncToPhotoDir()
    {
        var dir = GetPhotoDir();
        if (string.IsNullOrEmpty(dir) || IsSamePath(dir, _currentDir) || !IsBrowsable(dir)) return;

        _currentDir = dir;
        SaveLastSelectedFolder(dir);
        UpdatePathText();
        _ = SelectFolderAsync(dir);
    }


    /// <summary>
    /// Gets the folder of the loaded photos.
    /// </summary>
    private static string? GetPhotoDir()
    {
        var dir = Core.Photos.DistinctDirs.FirstOrDefault();

        if (string.IsNullOrEmpty(dir))
        {
            var filePath = Core.Photos.CurrentFilePath;
            dir = string.IsNullOrEmpty(filePath) ? null : Path.GetDirectoryName(filePath);
        }

        // the app directory holds built-in files such as the welcome image, never a photo folder
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir) || IsAppDirPath(dir)) return null;

        return dir;
    }


    /// <summary>
    /// Checks whether the path is located in the app directory, which only holds built-in files
    /// such as the welcome image.
    /// </summary>
    private static bool IsAppDirPath(string? path)
    {
        return BHelper.IsPathContainedIn(path, BHelper.BaseDir());
    }


    /// <summary>
    /// Gets the folder to show when no photo is opened: the folder selected in the previous
    /// session while it is still reachable, else the default directory. No other location is
    /// guessed, so an empty result leaves the browser empty.
    /// </summary>
    private string? GetFallbackDir()
    {
        // the folder selected last time, when it survived and stays reachable
        var lastDir = Core.Config.LastSelectedFolder;
        if (!string.IsNullOrEmpty(lastDir)
            && Directory.Exists(lastDir)
            && !IsAppDirPath(lastDir)
            && IsBrowsable(lastDir))
        {
            return lastDir;
        }

        // the restricted root is always reachable, so it is the next best starting point
        if (_browsingRoot is not null) return _browsingRoot;

        return null;
    }

    #endregion // Photo Sync



    #region Browsing Root

    private void Config_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Config.DefaultDirectory)) return;

        Dispatcher.UIThread.Post(RefreshBrowsingRoot);
    }


    /// <summary>
    /// Applies a changed default directory: rebuilds the tree, and moves out of a folder that is
    /// no longer reachable.
    /// </summary>
    private void RefreshBrowsingRoot()
    {
        var root = Core.Config.DefaultDirectoryRoot;
        if (IsSameRoot(root, _browsingRoot)) return;

        _browsingRoot = root;
        BuildTree();

        if (!IsBrowsable(_currentDir))
        {
            _currentDir = GetPhotoDir();
            if (!IsBrowsable(_currentDir)) _currentDir = GetFallbackDir();
        }

        UpdatePathText();
        _ = SelectFolderAsync(_currentDir);
    }


    /// <summary>
    /// Gets the folder to show: the folder of the loaded photos when reachable, else the folder
    /// selected last time, else the default directory.
    /// </summary>
    private string? GetInitialDir()
    {
        var dir = GetPhotoDir();

        return IsBrowsable(dir) ? dir : GetFallbackDir();
    }


    /// <summary>
    /// Checks whether the browsing root allows reaching <paramref name="dir"/>.
    /// </summary>
    private bool IsBrowsable(string? dir)
    {
        if (_browsingRoot is null) return true;

        return BHelper.IsPathContainedIn(dir, _browsingRoot);
    }


    /// <summary>
    /// Checks whether two browsing roots are the same; unset and empty mean the same thing.
    /// </summary>
    private static bool IsSameRoot(string? root1, string? root2)
    {
        if (string.IsNullOrEmpty(root1) && string.IsNullOrEmpty(root2)) return true;

        return IsSamePath(root1, root2);
    }

    #endregion // Browsing Root



    #region Control Events

    /// <summary>
    /// Switches the displayed photo with the arrow keys, and keeps the folder tree selection
    /// where it is. Runs before the tree's own keyboard navigation, so the keys never open
    /// the folder next to the selected one.
    /// </summary>
    private void PART_Tree_KeyDown(object? sender, KeyEventArgs e)
    {
        // a modified arrow keeps its app hotkey (Ctrl: frames, Alt: panning)
        if (e.KeyModifiers != KeyModifiers.None) return;

        var api = e.Key switch
        {
            Key.Left or Key.Up => API.IG_ViewPrevious,
            Key.Right or Key.Down => API.IG_ViewNext,
            _ => (API?)null,
        };
        if (api is null) return;

        e.Handled = true;
        _ = Core.API.RunApiAsync(api.Value);
    }


    private void Node_PropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != TreeViewItem.IsSelectedProperty || e.NewValue is not true) return;
        if (_isUpdatingSelection || sender is not TreeViewItem item || item.Tag is not FolderNode node) return;

        HandleNodeSelected(item, node);
    }


    private void HandleNodeSelected(TreeViewItem item, FolderNode node)
    {
        _selectedItem = item;

        // a newer selection wins over the running one
        _selectGeneration++;

        if (IsSamePath(node.FullPath, _currentDir)) return;

        // load the photos of the selected folder, like File > Open folder
        _currentDir = node.FullPath;
        SaveLastSelectedFolder(node.FullPath);
        UpdatePathText();

        FolderActivated?.Invoke(this, new GalleryFolderEventArgs(node.FullPath));
    }


    private void TreeViewItem_Expanded(object? sender, RoutedEventArgs e)
    {
        // the event bubbles up, so load the sub-folders of the node that was expanded
        if (e.Source is TreeViewItem item && item.Tag is FolderNode)
        {
            _ = EnsureChildrenAsync(item);
        }
    }


    private async void PART_BtnUp_Click(object? sender, RoutedEventArgs e)
    {
        if (_currentDir is null) return;

        var parentDir = Directory.GetParent(_currentDir)?.FullName;
        if (parentDir is null) return;

        // the default directory is as far up as the browser can go
        if (!IsBrowsable(parentDir)) return;

        // load the photos first, the tree update takes longer
        _currentDir = parentDir;
        SaveLastSelectedFolder(parentDir);
        UpdatePathText();

        FolderActivated?.Invoke(this, new GalleryFolderEventArgs(parentDir));

        await SelectFolderAsync(parentDir);
    }


    private void PART_BtnBrowse_Click(object? sender, RoutedEventArgs e)
    {
        _ = Core.API.RunApiAsync(API.IG_OpenFolder);
    }

    #endregion // Control Events



    #region Tree Building

    /// <summary>
    /// Rebuilds the tree from the current browsing root; every loaded node is dropped.
    /// </summary>
    private void BuildTree()
    {
        // a running selection belongs to the nodes dropped below
        _selectGeneration++;

        PART_Tree.Items.Clear();
        _loadedItems.Clear();
        _loadingTasks.Clear();
        _selectedItem = null;

        foreach (var folder in GetRootFolders())
        {
            var item = CreateNode(folder.Name, folder.FullPath);
            PART_Tree.Items.Add(item);

            // a restricted tree has a single root, show its content right away
            if (_browsingRoot is not null) item.IsExpanded = true;
        }
    }


    /// <summary>
    /// Creates a tree node of the given folder, with a placeholder child
    /// that shows the expander arrow until the node is expanded.
    /// </summary>
    private TreeViewItem CreateNode(string name, string fullPath)
    {
        var icon = new ShapePath
        {
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform,
            Data = Resx.GetIcon(ResxIconId.IconFolderOpen),
        };
        icon[!ShapePath.FillProperty] = Resx.CreateBinding(ResxId.IG_TextAccentColor);

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        header.Children.Add(icon);
        header.Children.Add(new TextBlock
        {
            Text = name,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var item = new TreeViewItem
        {
            Header = header,
            Tag = new FolderNode(name, fullPath),
        };
        item.Items.Add(CreatePlaceholder());
        item.Expanded += TreeViewItem_Expanded;
        item.PropertyChanged += Node_PropertyChanged;

        return item;
    }


    private static TreeViewItem CreatePlaceholder()
    {
        return new TreeViewItem
        {
            Header = new TextBlock
            {
                Text = "…",
                Opacity = 0.5,
            },
            IsEnabled = false,
        };
    }


    /// <summary>
    /// Loads the sub-folders of the node once, returns the running task on repeat calls.
    /// </summary>
    private Task EnsureChildrenAsync(TreeViewItem item)
    {
        if (_loadedItems.Contains(item)) return Task.CompletedTask;
        if (_loadingTasks.TryGetValue(item, out var runningTask)) return runningTask;

        var task = LoadChildrenAsync(item);
        _loadingTasks[item] = task;

        return task;
    }


    private async Task LoadChildrenAsync(TreeViewItem item)
    {
        if (item.Tag is not FolderNode node) return;

        // read the setting on the UI thread
        var includeHidden = Core.Config.EnableHiddenImagesLoading;
        var folders = new List<FolderNode>();

        try
        {
            folders = await Task.Run(() => GetSubFolders(node.FullPath, includeHidden));
        }
        catch { }

        _loadingTasks.Remove(item);
        _loadedItems.Add(item);

        item.Items.Clear();
        foreach (var folder in folders)
        {
            item.Items.Add(CreateNode(folder.Name, folder.FullPath));
        }
    }


    /// <summary>
    /// Expands the tree along <paramref name="dir"/> and returns its deepest found node.
    /// </summary>
    private async Task<TreeViewItem?> ExpandToFolderAsync(string dir)
    {
        // a restricted browser never walks out of its root
        if (!IsBrowsable(dir)) return null;

        var root = _browsingRoot ?? Path.GetPathRoot(dir);
        if (string.IsNullOrEmpty(root)) return null;

        var item = FindChild(PART_Tree.Items, root);
        if (item is null) return null;

        // the root folder itself is the deepest node
        if (IsSamePath(dir, root)) return item;

        var currentDir = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var separatorChars = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

        foreach (var part in dir[currentDir.Length..].Split(separatorChars, StringSplitOptions.RemoveEmptyEntries))
        {
            // the sub-folders are needed for the search below
            await EnsureChildrenAsync(item);
            item.IsExpanded = true;

            currentDir = Path.Combine(currentDir, part);
            var child = FindChild(item.Items, currentDir);
            if (child is null) break;

            item = child;
        }

        return item;
    }


    /// <summary>
    /// Expands the tree along <paramref name="dir"/> and selects its node.
    /// </summary>
    private async Task SelectFolderAsync(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;

        var generation = ++_selectGeneration;
        var item = await ExpandToFolderAsync(dir);

        // a newer selection won meanwhile
        if (generation != _selectGeneration) return;

        // the folder may be hidden and missing from the tree, keep the current selection then
        if (item is null || item.Tag is not FolderNode node || !IsSamePath(node.FullPath, dir)) return;

        _isUpdatingSelection = true;
        try
        {
            if (_selectedItem is not null && _selectedItem != item) _selectedItem.IsSelected = false;

            _selectedItem = item;
            item.IsSelected = true;
        }
        finally { _isUpdatingSelection = false; }

        Dispatcher.UIThread.Post(() => item.BringIntoView(), DispatcherPriority.Background);
    }


    /// <summary>
    /// Finds the child node of the given folder, the placeholders are skipped by the tag check.
    /// </summary>
    private static TreeViewItem? FindChild(IEnumerable items, string fullPath)
    {
        foreach (var raw in items)
        {
            if (raw is TreeViewItem item && item.Tag is FolderNode node && IsSamePath(node.FullPath, fullPath))
            {
                return item;
            }
        }

        return null;
    }


    /// <summary>
    /// Gets the tree roots: the default directory when one is set, else the drives on Windows
    /// and the file system root otherwise.
    /// </summary>
    private List<FolderNode> GetRootFolders()
    {
        if (_browsingRoot is not null)
        {
            return [new FolderNode(GetDirName(_browsingRoot), _browsingRoot)];
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                var separatorChars = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

                return Environment.GetLogicalDrives()
                    .Select(drive => new FolderNode(drive.TrimEnd(separatorChars), drive))
                    .ToList();
            }
            catch { }
        }

        if (Directory.Exists("/")) return [new FolderNode("/", "/")];

        return [];
    }


    /// <summary>
    /// Enumerates the visible sub-folders of <paramref name="dir"/>.
    /// </summary>
    private static List<FolderNode> GetSubFolders(string dir, bool includeHidden)
    {
        var options = BHelper.GetEnumerationOptions(includeHidden);

        try
        {
            return new DirectoryInfo(dir)
                .EnumerateDirectories("*", options)
                .OrderBy(info => info.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(info => new FolderNode(info.Name, info.FullName))
                .ToList();
        }
        catch { return []; }
    }

    #endregion // Tree Building



    #region Helpers

    private void UpdatePathText()
    {
        // empty when no folder is selected, or none could be restored
        var text = _currentDir ?? string.Empty;

        PART_PathText.Text = text;
        ToolTip.SetTip(PART_PathText, text);
    }


    /// <summary>
    /// Remembers the selected folder, restored on the next launch.
    /// </summary>
    private static void SaveLastSelectedFolder(string dir)
    {
        Core.Config.LastSelectedFolder = dir;
    }


    private static bool IsSamePath(string? path1, string? path2)
    {
        if (string.IsNullOrEmpty(path1) || string.IsNullOrEmpty(path2)) return false;

        return string.Equals(TrimDirSeparator(path1), TrimDirSeparator(path2), PATH_COMPARISON);
    }


    private static string TrimDirSeparator(string path)
    {
        return path.Length > 1
            ? path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : path;
    }


    /// <summary>
    /// Gets the last segment of a folder path, or the path itself for a drive or file system root.
    /// </summary>
    private static string GetDirName(string path)
    {
        var name = Path.GetFileName(TrimDirSeparator(path));

        return string.IsNullOrEmpty(name) ? path : name;
    }

    #endregion // Helpers

}



/// <summary>
/// The event data of <see cref="GalleryFolderBrowser.FolderActivated"/>.
/// </summary>
public class GalleryFolderEventArgs(string dirPath) : EventArgs
{
    /// <summary>
    /// Gets the activated folder path.
    /// </summary>
    public string DirPath => dirPath;
}



/// <summary>
/// A folder node of the folder browser.
/// </summary>
public sealed class FolderNode(string name, string fullPath)
{
    /// <summary>
    /// Gets the display name.
    /// </summary>
    public string Name => name;


    /// <summary>
    /// Gets the absolute folder path.
    /// </summary>
    public string FullPath => fullPath;
}
