using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;

namespace FileExpImproved;

public partial class MainWindow : Window
{
    static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico", ".tif", ".tiff" };
    static readonly HashSet<string> ThumbExt = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".mp4", ".mov", ".mkv",
          ".avi", ".wmv", ".pdf", ".docx", ".xlsx", ".pptx", ".doc", ".xls", ".ppt", ".psd", ".svg" };

    // Back/forward history and the folder of the active tab; each tab keeps its own copy in _tabs.
    sealed class TabState
    {
        public string Path = "";
        public Stack<string> Back = new();
        public Stack<string> Forward = new();
    }
    readonly List<TabState> _tabs = new() { new TabState() };
    int _tab;
    Stack<string> _back = new();
    Stack<string> _forward = new();
    string _current = "";
    string _sortColumn = "Name";
    int _sortDir = 1;
    bool _showHidden;
    bool _searchMode;
    bool _searching;
    List<FileItem> _all = new();
    ListCollectionView _view;
    CancellationTokenSource _loadCts, _searchCts, _thumbCts;
    FileSystemWatcher _watch;
    readonly DispatcherTimer _debounce;
    Point _dragStart;
    bool _dragArmed;

    public MainWindow(string start)
    {
        InitializeComponent();
        _themeIndex = LoadThemeIndex();
        ApplyTheme();
        SetIconSizes(2);
        _viewReady = true;
        Icon = ExplorerIcon(); // the same icon Windows File Explorer uses, so the taskbar matches
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            if (!_searchMode && _current.Length > 0) _ = ReloadIfChangedAsync(_current);
        };
        DetailsList.ContextMenu = BuildMenu();
        IconList.ContextMenu = BuildMenu();
        // Mouse side buttons: XButton1 = back, XButton2 = forward (the same as Alt+Left / Alt+Right).
        PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.XButton1) { GoBack(); e.Handled = true; }
            else if (e.ChangedButton == MouseButton.XButton2) { GoForward(); e.Handled = true; }
        };
        foreach (var list in new[] { DetailsList, IconList })
            list.PreviewMouseRightButtonDown += (s, e) => SelectUnderMouse((ListView)s, e.GetPosition((ListView)s));
        _pins = LoadPins();
        FontSize = 12 * TextScales[LoadTextSize()];
        BuildSidebar();
        // async void on purpose: an exception here reaches the dispatcher log instead of vanishing.
        Loaded += async (_, _) => await NavigateAsync(string.IsNullOrWhiteSpace(start)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : start, push: false);
    }

    // ---- sidebar ---------------------------------------------------------
    void BuildSidebar()
    {
        Side.Items.Clear();
        AddSideHeader("Quick access");
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AddSidePlace("Home", home);
        AddSidePlace("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddSidePlace("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        AddSidePlace("Downloads", Path.Combine(home, "Downloads"));
        AddSidePlace("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        AddSidePlace("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        AddSidePlace("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        if (_pins.Count > 0)
        {
            AddSideHeader("Pinned");
            foreach (var pin in _pins)
            {
                string name = Path.GetFileName(pin.TrimEnd('\\'));
                AddSidePlace(name.Length > 0 ? name : pin, pin);
            }
        }
        AddSideHeader("This PC");
        foreach (var d in DriveInfo.GetDrives())
        {
            if (!d.IsReady) continue;
            string label = string.IsNullOrEmpty(d.VolumeLabel) ? "Local disk" : d.VolumeLabel;
            AddSidePlace($"{label} ({d.Name.TrimEnd('\\')})", d.RootDirectory.FullName);
        }
    }

    void AddSideHeader(string text)
    {
        var header = new ListBoxItem
        {
            Content = text.ToUpperInvariant(), IsEnabled = false, FontSize = 11, Margin = new Thickness(0, 10, 0, 2),
        };
        header.SetResourceReference(ForegroundProperty, "MutedFg");
        Side.Items.Add(header);
    }

    void AddSidePlace(string label, string path)
    {
        if (!Directory.Exists(path)) return;
        Side.Items.Add(new ListBoxItem { Content = label, Tag = path, ToolTip = path });
    }

    void Side_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Side.SelectedItem is ListBoxItem { Tag: string path }) Navigate(path);
    }

    // ---- navigation -------------------------------------------------------
    async Task<bool> NavigateAsync(string path, bool push = true)
    {
        string full;
        if (ZipBrowse.IsZipPath(path.Trim()))
        {
            full = path.Trim();
            if (!File.Exists(ZipBrowse.Split(full).Archive)) { SetStatus("That archive no longer exists."); return false; }
        }
        else if (FtpPath.IsFtp(path.Trim()))
        {
            full = FtpPath.Normalize(path.Trim());
            if (_ftp == null || !_ftp.Host.Equals(FtpPath.Host(full), StringComparison.OrdinalIgnoreCase))
            {
                SetStatus($"Not connected to {FtpPath.Host(full)}. Use the FTP button first.");
                return false;
            }
        }
        else
        {
            try { full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim())); }
            catch (Exception) { SetStatus($"Not a valid path: {path}"); return false; }
            if (!Directory.Exists(full)) { SetStatus($"Not a folder: {full}"); return false; }
        }

        Filter.Text = "";
        if (!await LoadFolderAsync(full)) return false;

        if (push && _current.Length > 0)
        {
            _back.Push(_current);
            _forward.Clear();
        }
        _current = full;
        Address.Text = full;
        RenderCrumbs();
        UpdateNav();
        RefreshTabBar();
        return true;
    }

    // ---- tabs and window pinning ------------------------------------------
    void SaveTab()
    {
        var t = _tabs[_tab];
        t.Path = _current;
        t.Back = _back;
        t.Forward = _forward;
    }

    Task NewTab() => NewTabAt(_current);

    async Task NewTabAt(string path)
    {
        SaveTab();
        _tabs.Add(new TabState { Path = path });
        await SwitchTab(_tabs.Count - 1);
    }

    async Task SwitchTab(int index)
    {
        if (index == _tab || index < 0 || index >= _tabs.Count) return;
        SaveTab();
        _tab = index;
        var t = _tabs[index];
        _back = t.Back;
        _forward = t.Forward;
        await NavigateAsync(t.Path, push: false);
        RefreshTabBar();
    }

    async Task CloseTab(int index)
    {
        if (_tabs.Count <= 1 || index < 0 || index >= _tabs.Count) return;
        bool wasActive = index == _tab;
        _tabs.RemoveAt(index);
        if (wasActive)
        {
            _tab = Math.Min(index, _tabs.Count - 1);
            var t = _tabs[_tab];
            _back = t.Back;
            _forward = t.Forward;
            await NavigateAsync(t.Path, push: false);
        }
        else if (index < _tab) _tab--;
        RefreshTabBar();
    }

    void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Max_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    void Close_Click(object sender, RoutedEventArgs e) => Close();

    void RefreshTabBar()
    {
        TabBar.Children.Clear();
        for (int i = 0; i < _tabs.Count; i++)
        {
            string path = i == _tab ? _current : _tabs[i].Path;
            string name = TabTitle(path);
            int index = i;
            var tab = new ToggleButton
            {
                Content = name, ToolTip = path, IsChecked = i == _tab, Style = (Style)FindResource("TabToggle"),
            };
            AutomationProperties.SetName(tab, $"Tab: {name}");
            tab.Click += async (_, _) => await SwitchTab(index);
            var close = new Button
            {
                Content = "×", ToolTip = "Close tab (Ctrl+W)", Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(0, 0, 0, 0),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            };
            close.SetValue(WindowChrome.IsHitTestVisibleInChromeProperty, true);
            AutomationProperties.SetName(close, $"Close tab {name}");
            close.Click += async (_, _) => await CloseTab(index);
            TabBar.Children.Add(tab);
            TabBar.Children.Add(close);
        }
        var add = new Button
        {
            Content = "+", ToolTip = "New tab (Ctrl+T)", Padding = new Thickness(8, 2, 8, 2),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(6, 0, 0, 4),
        };
        add.SetValue(WindowChrome.IsHitTestVisibleInChromeProperty, true);
        AutomationProperties.SetName(add, "New tab");
        add.Click += async (_, _) => await NewTab();
        TabBar.Children.Add(add);
    }

    static string TabTitle(string path)
    {
        if (string.IsNullOrEmpty(path)) return "New tab";
        string trimmed = path.TrimEnd('\\');
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    void Pin_Click(object sender, RoutedEventArgs e) => Topmost = PinToggle.IsChecked == true;

    async void Navigate(string path) => await NavigateAsync(path);

    void Back_Click(object sender, RoutedEventArgs e) => GoBack();
    void Forward_Click(object sender, RoutedEventArgs e) => GoForward();
    void Up_Click(object sender, RoutedEventArgs e) => GoUp();
    void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    async void GoBack()
    {
        if (_back.Count == 0) return;
        string prev = _back.Pop();
        string was = _current;
        if (await NavigateAsync(prev, push: false))
        {
            _forward.Push(was);
            UpdateNav();
        }
        else _back.Push(prev);
    }

    async void GoForward()
    {
        if (_forward.Count == 0) return;
        string next = _forward.Pop();
        string was = _current;
        if (await NavigateAsync(next, push: false))
        {
            _back.Push(was);
            UpdateNav();
        }
        else _forward.Push(next);
    }

    void GoUp()
    {
        if (ZipBrowse.IsZipPath(_current))
        {
            var (archive, inner) = ZipBrowse.Split(_current);
            if (inner.Length == 0) Navigate(Path.GetDirectoryName(archive)!);
            else
            {
                int cut = inner.LastIndexOf('\\');
                Navigate(ZipBrowse.Join(archive, cut < 0 ? "" : inner[..cut]));
            }
            return;
        }
        if (FtpPath.IsFtp(_current))
        {
            if (FtpPath.Parent(_current) != _current) Navigate(FtpPath.Parent(_current));
            return;
        }
        string parent = Path.GetDirectoryName(_current.TrimEnd('\\'));
        if (!string.IsNullOrEmpty(parent) && !parent.Equals(_current, StringComparison.OrdinalIgnoreCase))
            Navigate(parent.EndsWith(':') ? parent + "\\" : parent);
    }

    void Refresh() => _ = LoadFolderAsync(_current, keepSelection: true);

    void UpdateNav()
    {
        BackBtn.IsEnabled = _back.Count > 0;
        FwdBtn.IsEnabled = _forward.Count > 0;
        bool canUp = ZipBrowse.IsZipPath(_current) || (FtpPath.IsFtp(_current)
            ? FtpPath.Parent(_current) != _current
            : !string.IsNullOrEmpty(Path.GetDirectoryName(_current.TrimEnd('\\'))));
        UpBtn.IsEnabled = canUp;
    }

    // Breadcrumbs for a place inside an archive: the folders above the .zip, the archive, then its folders.
    void RenderZipCrumbs()
    {
        var (archive, inner) = ZipBrowse.Split(_current);
        var steps = new List<(string Label, string Target)>();
        string root = Path.GetPathRoot(archive) ?? "";
        steps.Add((root.TrimEnd('\\') + "\\", root));
        string running = root;
        foreach (var part in archive.Substring(root.Length).Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            running = Path.Combine(running, part);
            steps.Add((part, running == archive ? ZipBrowse.Join(archive, "") : running));
        }
        string acc = "";
        foreach (var part in inner.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            acc = acc.Length == 0 ? part : acc + "\\" + part;
            steps.Add((part, ZipBrowse.Join(archive, acc)));
        }
        Crumbs.Children.Clear();
        for (int i = 0; i < steps.Count; i++)
        {
            if (i > 0) Crumbs.Children.Add(new TextBlock { Text = " › ", Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center });
            AddCrumb(steps[i].Label, steps[i].Target);
        }
    }

    void RenderCrumbs()
    {
        Crumbs.Children.Clear();
        if (FtpPath.IsFtp(_current)) { RenderFtpCrumbs(); return; }
        if (ZipBrowse.IsZipPath(_current)) { RenderZipCrumbs(); return; }
        string root = Path.GetPathRoot(_current) ?? "";
        string running = root;
        var parts = _current.Substring(root.Length).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        AddCrumb(root.TrimEnd('\\') + "\\", root);
        foreach (var part in parts)
        {
            running = Path.Combine(running, part);
            Crumbs.Children.Add(new TextBlock { Text = " › ", Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center });
            AddCrumb(part, running);
        }
    }

    void RenderFtpCrumbs()
    {
        string host = FtpPath.Host(_current);
        string root = FtpPath.Root(host);
        AddCrumb(host, root);
        var parts = FtpPath.Remote(_current).Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            Crumbs.Children.Add(new TextBlock { Text = " › ", Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center });
            AddCrumb(parts[i], root + string.Join('/', parts.Take(i + 1)));
        }
    }

    void AddCrumb(string label, string target)
    {
        var btn = new Button { Content = label, Background = Brushes.Transparent, Padding = new Thickness(4, 1, 4, 1) };
        btn.Click += (_, e) => { e.Handled = true; Navigate(target); };
        Crumbs.Children.Add(btn);
    }

    void Crumbs_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1 && e.OriginalSource is not Button) EditAddress();
    }

    void EditAddress()
    {
        CrumbBorder.Visibility = Visibility.Collapsed;
        Address.Visibility = Visibility.Visible;
        Address.Text = _current;
        Address.Focus();
        Address.SelectAll();
    }

    void ShowCrumbs()
    {
        Address.Visibility = Visibility.Collapsed;
        CrumbBorder.Visibility = Visibility.Visible;
    }

    async void Address_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (await NavigateAsync(Address.Text)) ShowCrumbs();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ShowCrumbs();
        }
    }

    void Address_LostFocus(object sender, RoutedEventArgs e) => ShowCrumbs();

    // ---- loading ----------------------------------------------------------
    async Task<bool> LoadFolderAsync(string path, bool keepSelection = false)
    {
        _searchCts?.Cancel();
        _searchMode = false;
        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        var token = cts.Token;
        var keep = keepSelection ? new HashSet<string>(SelectedPaths()) : null;

        SetStatus("Loading…");
        List<FileItem> items;
        var sw = Stopwatch.StartNew();
        try
        {
            items = FtpPath.IsFtp(path)
                ? await Task.Run(() => _ftp.List(path, _showHidden), token)
                : ZipBrowse.IsZipPath(path)
                    ? await Task.Run(() => ZipBrowse.List(path, _showHidden), token)
                    : await Task.Run(() => ReadFolder(path, _showHidden, token), token);
            _lastLoadMs = sw.ElapsedMilliseconds;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   || (FtpPath.IsFtp(path) && ex is not OperationCanceledException))
        {
            if (!token.IsCancellationRequested)
                ThemedDialog.Info(this, "File Exp Improved", $"Can't open this folder.\n\n{path}\n\n{ex.Message}");
            return false;
        }
        if (token.IsCancellationRequested) return false;

        SetItems(items);
        if (keep != null)
            foreach (var item in items.Where(i => keep.Contains(i.FullPath)))
                ActiveList().SelectedItems.Add(item);
        if (_viewMode != 0) StartThumbnails(items);
        StartPerFileIcons(items);
        StartFolderSizes(items, path);
        if (FtpPath.IsFtp(path) || ZipBrowse.IsZipPath(path)) { _watch?.Dispose(); _watch = null; } // no watcher for remote or archive folders
        else WatchFolder(path);
        return true;
    }

    long _lastLoadMs = -1;
    CancellationTokenSource _iconCts;

    CancellationTokenSource _sizeCts;

    /// Works out each folder's total size on a worker thread, filling the Size column as each one finishes.
    void StartFolderSizes(List<FileItem> items, string path)
    {
        _sizeCts?.Cancel();
        if (FtpPath.IsFtp(path) || ZipBrowse.IsZipPath(path)) return;
        var folders = items.Where(i => i.IsDir).ToList();
        if (folders.Count == 0) return;
        var cts = _sizeCts = new CancellationTokenSource();
        var token = cts.Token;
        var dispatcher = Dispatcher;
        Task.Run(() =>
        {
            foreach (var folder in folders)
            {
                if (token.IsCancellationRequested) return;
                long total = FolderTools.FolderSize(folder.FullPath, token);
                if (total < 0) return;
                dispatcher.BeginInvoke(() => folder.FolderBytes = total);
            }
        }, token);
    }

    /// Real icons for .exe, .lnk and .ico files, filled in after the list is visible.
    void StartPerFileIcons(List<FileItem> items)
    {
        _iconCts?.Cancel();
        var cts = _iconCts = new CancellationTokenSource();
        var token = cts.Token;
        var work = items.Where(i => !i.IsDir && IconCache.IsPerFile(i.Name) && !FtpPath.IsFtp(i.FullPath) && !ZipBrowse.IsZipPath(i.FullPath)).ToList();
        if (work.Count == 0) return;
        var dispatcher = Dispatcher;
        Task.Run(() =>
        {
            foreach (var item in work)
            {
                if (token.IsCancellationRequested) return;
                var icon = IconCache.FileIcon(item.FullPath);
                if (icon != null) dispatcher.BeginInvoke(() => item.Icon = icon);
            }
        }, token);
    }

    /// Runs on a worker thread. Reads one folder in a single native pass.
    static List<FileItem> ReadFolder(string path, bool showHidden, CancellationToken t)
    {
        var list = new List<FileItem>(256);
        foreach (var e in Native.Enumerate(path))
        {
            if (t.IsCancellationRequested) break;
            bool isDir = (e.Attributes & Native.FILE_ATTRIBUTE_DIRECTORY) != 0;
            bool hidden = (e.Attributes & Native.FILE_ATTRIBUTE_HIDDEN) != 0;
            if (hidden && !showHidden) continue;
            var (icon, type) = IconCache.Get(e.Name, isDir);
            list.Add(new FileItem
            {
                Name = e.Name,
                FullPath = Path.Combine(path, e.Name),
                IsDir = isDir,
                Size = e.Size,
                Modified = e.Modified,
                Hidden = hidden,
                Icon = icon,
                TypeName = isDir ? "File folder" : type,
            });
        }
        return list;
    }

    void SetItems(List<FileItem> items)
    {
        _all = items;
        _view = new ListCollectionView(items)
        {
            CustomSort = new ItemComparer(_sortColumn, _sortDir),
            Filter = _searchMode ? null : FilterMatch,
        };
        DetailsList.ItemsSource = _view;
        IconList.ItemsSource = _view;
        UpdateStatus();
        if (ActiveList().SelectedItems.Count == 0) ShowPreview(null, 0);
    }

    bool FilterMatch(object o)
    {
        string q = Filter.Text;
        return q.Length == 0 || ((FileItem)o).Name.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    void Filter_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_view != null && !_searchMode)
        {
            _view.Refresh();
            UpdateStatus();
        }
    }

    void Filter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (Filter.Text.Trim().Length > 0) StartSearch(Filter.Text.Trim());
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_searchMode) ExitSearch();
            else Filter.Text = "";
        }
    }

    // ---- subfolder search ----------------------------------------------------
    void StartSearch(string query)
    {
        if (FtpPath.IsFtp(_current)) { SetStatus("Subfolder search is not available on FTP yet."); return; }
        if (ZipBrowse.IsZipPath(_current)) { SetStatus("Subfolder search works on folders on disk only."); return; }
        _loadCts?.Cancel();
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var token = cts.Token;
        _searchMode = true;
        _searching = true;
        string root = _current;
        bool showHidden = _showHidden;
        var dispatcher = Dispatcher;
        SetItems(new List<FileItem>());
        SetStatus($"Searching subfolders of {root}…");

        Task.Run(() =>
        {
            var found = new List<FileItem>();
            int reported = 0;
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0 && !token.IsCancellationRequested)
            {
                string dir = stack.Pop();
                List<Native.RawEntry> entries;
                try { entries = Native.Enumerate(dir).ToList(); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                foreach (var e in entries)
                {
                    bool isDir = (e.Attributes & Native.FILE_ATTRIBUTE_DIRECTORY) != 0;
                    bool hidden = (e.Attributes & Native.FILE_ATTRIBUTE_HIDDEN) != 0;
                    bool reparse = (e.Attributes & Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                    if (hidden && !showHidden) continue;
                    string full = Path.Combine(dir, e.Name);
                    if (isDir && !reparse) stack.Push(full); // junctions and links are skipped: no loops
                    if (e.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        var (icon, type) = IconCache.Get(e.Name, isDir);
                        found.Add(new FileItem
                        {
                            Name = e.Name, FullPath = full, IsDir = isDir, Size = e.Size, Modified = e.Modified,
                            Hidden = hidden, Location = dir, Icon = icon, TypeName = isDir ? "File folder" : type,
                        });
                    }
                }
                if (found.Count - reported >= 300 && !token.IsCancellationRequested)
                {
                    reported = found.Count;
                    var snapshot = found.ToList();
                    dispatcher.BeginInvoke(() => { if (!token.IsCancellationRequested) SetItems(snapshot); });
                }
            }
            var final = found.ToList();
            dispatcher.BeginInvoke(() =>
            {
                if (token.IsCancellationRequested) return;
                _searching = false;
                SetItems(final);
                SetStatus($"{final.Count} match(es) for “{query}” in subfolders");
            });
        }, token);
    }

    void ExitSearch()
    {
        _searchCts?.Cancel();
        _searching = false;
        Filter.Text = "";
        Refresh();
    }

    // ---- thumbnails (icon view) ------------------------------------------------
    // Thumbnails already made, keyed by path and size. Only the UI thread touches this.
    readonly Dictionary<(string Path, int Px), (long Size, DateTime Modified, ImageSource Thumb)> _thumbCache = new();

    void CacheThumb(FileItem item, int px, ImageSource thumb)
    {
        if (_thumbCache.Count >= 3000) _thumbCache.Clear(); // keep memory bounded
        _thumbCache[(item.FullPath, px)] = (item.Size, item.Modified, thumb);
    }

    void StartThumbnails(IEnumerable<FileItem> items)
    {
        _thumbCts?.Cancel();
        var cts = _thumbCts = new CancellationTokenSource();
        var token = cts.Token;
        var work = items.Where(i => !FtpPath.IsFtp(i.FullPath) && !ZipBrowse.IsZipPath(i.FullPath)).Take(600).ToList();
        var dispatcher = Dispatcher;
        // Shell thumbnail handlers need a single-threaded apartment.
        int thumbPx = _thumbPx;
        // Files seen before at this size come straight from the cache; only the rest are fetched.
        var todo = new List<FileItem>();
        foreach (var item in work)
        {
            if (_thumbCache.TryGetValue((item.FullPath, thumbPx), out var hit) && hit.Size == item.Size && hit.Modified == item.Modified)
                item.Thumb = hit.Thumb;
            else todo.Add(item);
        }
        if (todo.Count == 0) return;
        var thread = new Thread(() =>
        {
            foreach (var item in todo)
            {
                if (token.IsCancellationRequested) return;
                // Folders always get the shell's folder icon: a thumbnail would show each folder's contents at a different look.
                // Files use their picture or document thumbnail, falling back to their shell icon at the same size.
                var thumb = (item.IsDir ? null : (ImageSource)Native.Thumbnail(item.FullPath, thumbPx)) ?? Native.LargeIcon(item.FullPath, thumbPx);
                if (thumb != null) dispatcher.BeginInvoke(() => { item.Thumb = thumb; CacheThumb(item, thumbPx, thumb); });
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    // ---- watching the folder for changes ----------------------------------
    void WatchFolder(string path)
    {
        _watch?.Dispose();
        _watch = null;
        try
        {
            _watch = new FileSystemWatcher(path)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            _watch.Created += (_, _) => Touch();
            _watch.Deleted += (_, _) => Touch();
            _watch.Renamed += (_, _) => Touch();
            _watch.Changed += (_, _) => Touch();
        }
        catch (Exception) { _watch = null; } // unsupported location (e.g. some network shares)
    }

    void Touch() => Dispatcher.BeginInvoke(() => { _debounce.Stop(); _debounce.Start(); });

    // The watcher fires on any change, including metadata-only ones. Reload only when the names, sizes or dates differ,
    // so the list does not jump or lose its selection for nothing.
    async Task ReloadIfChangedAsync(string path)
    {
        if (FtpPath.IsFtp(path) || ZipBrowse.IsZipPath(path)) return;
        bool showHidden = _showHidden;
        var shown = _all.Select(i => (i.Name, i.Size, i.Modified)).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        bool changed = await Task.Run(() =>
        {
            var now = Native.Enumerate(path)
                .Where(e => showHidden || (e.Attributes & Native.FILE_ATTRIBUTE_HIDDEN) == 0)
                .Select(e => (e.Name, e.Size, e.Modified))
                .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
            return !now.SequenceEqual(shown);
        });
        if (changed && path == _current && !_searchMode) await LoadFolderAsync(path, keepSelection: true);
    }

    // ---- selection, status and preview ----------------------------------------
    ListView ActiveList() => _viewMode != 0 ? IconList : DetailsList;

    List<string> SelectedPaths() => ActiveList().SelectedItems.Cast<FileItem>().Select(i => i.FullPath).ToList();

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender != ActiveList()) return;
        UpdateStatus();
        var sel = ActiveList().SelectedItems.Cast<FileItem>().ToList();
        ShowPreview(sel.Count == 1 ? sel[0] : null, sel.Count);
    }

    void UpdateStatus()
    {
        if (_searching) return; // the search sets its own message
        int total = _view?.Count ?? 0;
        var sel = ActiveList().SelectedItems.Cast<FileItem>().ToList();
        string text = $"{total} item{(total == 1 ? "" : "s")}";
        if (_lastLoadMs >= 0) text += $" · loaded in {_lastLoadMs} ms";
        if (sel.Count > 0)
        {
            long bytes = sel.Where(f => !f.IsDir).Sum(f => f.Size);
            text += $" · {sel.Count} selected" + (bytes > 0 ? $" ({Format.Size(bytes)})" : "");
        }
        SetStatus(text);
    }

    void SetStatus(string text) => StatusText.Text = text;

    void ShowPreview(FileItem item, int selectedCount)
    {
        if (item != null && !item.IsDir && FtpPath.IsFtp(item.FullPath))
        {
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewText.Visibility = Visibility.Collapsed;
            PreviewMsg.Visibility = Visibility.Visible;
            ResetViewer();
            PreviewMsg.Text = "Preview is not available for FTP files yet. Double-click to download and open.";
            PreviewMeta.Text = $"{item.Name}\n{Format.Size(item.Size)}\n{item.FullPath}";
            return;
        }
        if (PreviewToggle.IsChecked != true) return;
        _previewPath = null;
        ResetViewer();
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewText.Visibility = Visibility.Collapsed;
        PreviewMsg.Visibility = Visibility.Visible;
        if (item == null)
        {
            PreviewMsg.Text = selectedCount > 1 ? $"{selectedCount} items selected" : "Select one file to preview it.";
            PreviewMeta.Text = "";
            return;
        }
        PreviewMeta.Text = $"{item.Name}\n{(item.IsDir ? "Folder" : Format.Size(item.Size))}\n" +
                           $"Modified {item.ModifiedText}\n{item.FullPath}";
        if (item.IsDir)
        {
            PreviewMsg.Text = "Folder. Double-click or press Enter to open it.";
            return;
        }
        string ext = Path.GetExtension(item.Name);
        try
        {
            if (MediaExts.Contains(ext.ToLowerInvariant()))
            {
                PreviewMedia.Source = new Uri(item.FullPath);
                PreviewMedia.Visibility = Visibility.Visible;
                PreviewMsg.Visibility = Visibility.Collapsed;
                ShowViewerBar(media: true);
                return;
            }
            if (ImageExt.Contains(ext))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(item.FullPath);
                bmp.DecodePixelWidth = 800;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                PreviewImage.Source = bmp;
                PreviewImage.Visibility = Visibility.Visible;
                PreviewMsg.Visibility = Visibility.Collapsed;
                ShowViewerBar(image: true);
                return;
            }
            if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                _previewPath = item.FullPath;
                PreviewMsg.Text = "Rendering first page…";
                ShowViewerBar(pdf: true);
                _ = ShowPdfPageAsync(item.FullPath, 0);
                return;
            }
            if (DocPreview.IsWordOrSlides(ext))
            {
                try
                {
                    PreviewText.Text = DocPreview.Text(item.FullPath);
                    PreviewText.Visibility = Visibility.Visible;
                    PreviewMsg.Visibility = Visibility.Collapsed;
                }
                catch (InvalidDataException)
                {
                    PreviewMsg.Text = "This file is damaged or not a valid Office document.";
                }
                return;
            }
            var head = new byte[200_000];
            int n;
            using (var fs = File.OpenRead(item.FullPath)) n = fs.Read(head, 0, head.Length);
            if (Array.IndexOf(head, (byte)0, 0, Math.Min(n, 8192)) >= 0)
            {
                PreviewMsg.Text = "No text preview for this file type.";
                return;
            }
            PreviewText.Text = System.Text.Encoding.UTF8.GetString(head, 0, n);
            PreviewText.Visibility = Visibility.Visible;
            PreviewMsg.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PreviewMsg.Text = $"Cannot read this file: {ex.Message}";
        }
    }

    // The file the preview pane is waiting on; a slow PDF render for an old selection is dropped.
    string _previewPath;

    async Task ShowPdfPageAsync(string path, int page)
    {
        try
        {
            var (image, pages) = await DocPreview.PdfPage(path, (uint)page, 800);
            if (_previewPath != path) return;
            _pdfPage = page;
            _pdfPageCount = (int)pages;
            PreviewImage.Source = image;
            PreviewImage.Visibility = Visibility.Visible;
            PreviewMsg.Visibility = Visibility.Collapsed;
            PageText.Text = $"Page {page + 1} of {pages}";
            PrevPageBtn.IsEnabled = page > 0;
            NextPageBtn.IsEnabled = page < _pdfPageCount - 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_previewPath == path) PreviewMsg.Text = $"Cannot render this PDF: {ex.Message}";
        }
    }

    // ---- preview viewer: page, zoom, rotate and media --------------------------
    int _pdfPage, _pdfPageCount;
    double _zoom = 1;
    int _rotation;
    static readonly string[] MediaExts = { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".mp3", ".wav", ".m4a", ".flac", ".aac", ".ogg" };

    // Shows only the controls that fit the open file: page buttons for PDFs, zoom and rotate for pictures and PDFs, play controls for media.
    void ShowViewerBar(bool image = false, bool pdf = false, bool media = false)
    {
        bool zoom = image || pdf;
        PrevPageBtn.Visibility = NextPageBtn.Visibility = PageText.Visibility = pdf ? Visibility.Visible : Visibility.Collapsed;
        ZoomOutBtn.Visibility = ZoomInBtn.Visibility = RotLeftBtn.Visibility = RotRightBtn.Visibility = zoom ? Visibility.Visible : Visibility.Collapsed;
        PlayBtn.Visibility = PauseBtn.Visibility = StopBtn.Visibility = media ? Visibility.Visible : Visibility.Collapsed;
        ViewerBar.Visibility = zoom || pdf || media ? Visibility.Visible : Visibility.Collapsed;
    }

    // Called for every new selection: stop any playing media and start pictures and pages at fit-to-pane, unrotated.
    void ResetViewer()
    {
        PreviewMedia.Stop();
        PreviewMedia.Source = null;
        PreviewMedia.Visibility = Visibility.Collapsed;
        _pdfPage = 0;
        _pdfPageCount = 0;
        _zoom = 1;
        _rotation = 0;
        ApplyViewerTransform();
        ShowViewerBar();
    }

    void ApplyViewerTransform()
    {
        var group = new TransformGroup();
        group.Children.Add(new RotateTransform(_rotation));
        group.Children.Add(new ScaleTransform(_zoom, _zoom));
        PreviewImage.LayoutTransform = group;
    }

    void PrevPage_Click(object sender, RoutedEventArgs e) { if (_pdfPage > 0) _ = ShowPdfPageAsync(_previewPath, _pdfPage - 1); }
    void NextPage_Click(object sender, RoutedEventArgs e) { if (_pdfPage < _pdfPageCount - 1) _ = ShowPdfPageAsync(_previewPath, _pdfPage + 1); }
    void ZoomIn_Click(object sender, RoutedEventArgs e) { _zoom = Math.Min(4, _zoom * 1.25); ApplyViewerTransform(); }
    void ZoomOut_Click(object sender, RoutedEventArgs e) { _zoom = Math.Max(0.25, _zoom / 1.25); ApplyViewerTransform(); }
    void RotLeft_Click(object sender, RoutedEventArgs e) { _rotation = (_rotation + 270) % 360; ApplyViewerTransform(); }
    void RotRight_Click(object sender, RoutedEventArgs e) { _rotation = (_rotation + 90) % 360; ApplyViewerTransform(); }
    void Play_Click(object sender, RoutedEventArgs e) => PreviewMedia.Play();
    void Pause_Click(object sender, RoutedEventArgs e) => PreviewMedia.Pause();
    void Stop_Click(object sender, RoutedEventArgs e) => PreviewMedia.Stop();

    void PreviewMedia_Failed(object sender, ExceptionRoutedEventArgs e)
    {
        PreviewMedia.Visibility = Visibility.Collapsed;
        ShowViewerBar();
        PreviewMsg.Visibility = Visibility.Visible;
        PreviewMsg.Text = $"Cannot play this file: {e.ErrorException?.Message}";
    }

    void Preview_Click(object sender, RoutedEventArgs e)
    {
        bool shown = PreviewToggle.IsChecked == true;
        PreviewCol.Width = shown ? new GridLength(300) : new GridLength(0);
        PreviewCol.MinWidth = shown ? 160 : 0; // the splitter can't drag a shown pane to nothing
        PreviewSplit.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    }

    void Hidden_Click(object sender, RoutedEventArgs e)
    {
        _showHidden = HiddenToggle.IsChecked == true;
        Refresh();
    }

    // View modes: 0 details, 1 small icons, 2 large icons, 3 extra large icons.
    int _viewMode;
    int _thumbPx = 96;
    static readonly int[] ThumbSizes = { 0, 48, 96, 192 };

    bool _viewReady; // the dropdown reports its first selection while the window is still loading

    void ViewCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewReady && ViewCombo.SelectedItem is ComboBoxItem item) SetViewMode(int.Parse((string)item.Tag));
    }

    void SetViewMode(int mode)
    {
        _viewMode = mode;
        if (ViewCombo.SelectedIndex != mode) ViewCombo.SelectedIndex = mode;
        DetailsList.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        IconList.Visibility = mode == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (mode != 0)
        {
            SetIconSizes(mode);
            StartThumbnails(_all);
        }
        UpdateStatus();
    }

    /// Sizes for the icon view. The cell and thumbnail templates bind to these resources, so they resize at once.
    void SetIconSizes(int mode)
    {
        int px = ThumbSizes[Math.Max(1, mode)];
        _thumbPx = px;
        Resources["ThumbPx"] = (double)px;
        Resources["IconPx"] = (double)Math.Round(px * 0.75);
        Resources["CellInner"] = (double)(px + 24);
        Resources["CellW"] = (double)(px + 40);
        Resources["CellH"] = (double)(px + 44);
    }

    void Header_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not GridViewColumnHeader { Column.Header: string column }) return;
        if (_sortColumn == column) _sortDir = -_sortDir;
        else { _sortColumn = column; _sortDir = 1; }
        if (_view != null)
        {
            _view.CustomSort = new ItemComparer(_sortColumn, _sortDir);
            _view.Refresh();
        }
    }

    // ---- opening --------------------------------------------------------------
    void OpenItem(FileItem item)
    {
        if (item == null) return;
        if (item.IsDir) Navigate(item.FullPath);
        else OpenFile(item.FullPath);
    }

    static void OpenFile(string path)
    {
        try
        {
            if (ZipBrowse.IsZipPath(path)) path = ZipBrowse.Extract(path); // open a copy from inside the archive
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception) { /* no app associated: nothing to open */ }
    }

    void OpenSelected()
    {
        if (FtpPath.IsFtp(_current))
        {
            var first = ActiveList().SelectedItems.Cast<FileItem>().FirstOrDefault();
            if (first == null) return;
            if (first.IsDir) Navigate(first.FullPath);
            else _ = OpenFtpFile(first.FullPath);
            return;
        }
        var sel = ActiveList().SelectedItems.Cast<FileItem>().ToList();
        if (sel.Count == 1) OpenItem(sel[0]);
        else foreach (var item in sel.Where(i => !i.IsDir)) OpenFile(item.FullPath);
    }

    void List_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        var item = ItemAt((ListView)sender, e.GetPosition((ListView)sender));
        if (item != null) OpenItem(item);
    }

    void List_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OpenSelected();
        }
    }

    // ---- clipboard, rename, delete, new folder -------------------------------
    void CopyOrCut(bool cut)
    {
        if (BlockedInZip()) return;
        if (FtpBlocked("Cut and copy")) return;
        var paths = SelectedPaths();
        if (paths.Count == 0) return;
        var files = new StringCollection();
        files.AddRange(paths.ToArray());
        var data = new DataObject();
        data.SetFileDropList(files);
        // Same clipboard format Explorer uses, so Ctrl+V works across both apps.
        data.SetData("Preferred DropEffect", new MemoryStream(new byte[] { (byte)(cut ? 2 : 1), 0, 0, 0 }));
        ClipboardRetry(() => Clipboard.SetDataObject(data, true));
        SetStatus($"{(cut ? "Cut" : "Copied")} {paths.Count} item(s). Ctrl+V to paste.");
    }

    /// Another program can hold the clipboard open for a moment (CLIPBRD_E_CANT_OPEN); retry instead of failing.
    static T ClipboardRetry<T>(Func<T> op)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return op(); }
            catch (System.Runtime.InteropServices.COMException) when (attempt < 10) { Thread.Sleep(60); }
        }
    }

    static void ClipboardRetry(Action op) => ClipboardRetry<bool>(() => { op(); return true; });

    void Paste()
    {
        if (BlockedInZip()) return;
        if (FtpPath.IsFtp(_current))
        {
            if (Clipboard.ContainsFileDropList()) _ = UploadToFtp(Clipboard.GetFileDropList().Cast<string>().ToList(), _current);
            else SetStatus("Nothing to paste.");
            return;
        }
        var paths = ClipboardRetry(() => Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList().Cast<string>().ToList() : null);
        if (paths == null) return;
        bool move = false;
        if (ClipboardRetry(() => Clipboard.GetData("Preferred DropEffect")) is MemoryStream ms) move = ms.ReadByte() == 2;
        DropInto(paths, _current, move);
    }

    /// Copies or moves items into a folder with the native Windows dialogs (progress, conflicts).
    bool DropInto(IReadOnlyList<string> sources, string dest, bool move)
    {
        if (sources.Any(FtpPath.IsFtp)) { SetStatus("Items on FTP can't be moved here. Use Download to copy them."); return false; }
        if (FtpPath.IsFtp(dest)) { _ = UploadToFtp(sources.ToList(), dest); return false; }
        string here = Path.GetFullPath(dest).TrimEnd('\\');
        var src = new List<string>();
        var dst = new List<string>();
        foreach (var s in sources)
        {
            if (!File.Exists(s) && !Directory.Exists(s)) continue;
            string full = Path.GetFullPath(s).TrimEnd('\\');
            if (move && string.Equals(Path.GetDirectoryName(full), here, StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(full) &&
                (here.Equals(full, StringComparison.OrdinalIgnoreCase) || here.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                ThemedDialog.Info(this, "File Exp Improved", $"Can't put a folder inside itself:\n{s}");
                return false;
            }
            src.Add(s);
            dst.Add(Path.Combine(dest, Path.GetFileName(s)));
        }
        if (src.Count == 0) return false;
        var handle = new WindowInteropHelper(this).Handle;
        if (!Native.CopyOrMove(handle, src, dst, move)) { SetStatus("Copy or move was cancelled or failed."); return false; }
        string destName = Path.GetFileName(dest.TrimEnd('\\'));
        if (destName.Length == 0) destName = dest;
        SetStatus($"{(move ? "Moved" : "Copied")} {src.Count} item(s) to {destName}.");
        if (move)
        {
            var back = src.Zip(dst, (s, d) => (From: d, To: s)).ToList();
            Record("move", () => back.Select(b => MoveBack(b.From, b.To)).ToList().All(ok => ok));
        }
        else
        {
            var copies = dst.ToList();
            Record("copy", () => copies.Where(c => File.Exists(c) || Directory.Exists(c)).ToList() is { Count: > 0 } now && Native.Recycle(handle, now));
        }
        return true;
    }

    void Rename()
    {
        if (BlockedInZip()) return;
        if (FtpPath.IsFtp(_current)) { RenameFtp(); return; }
        var paths = SelectedPaths();
        if (paths.Count != 1) return;
        string old = paths[0];
        string name = Path.GetFileName(old);
        string nn = (ThemedDialog.Prompt(this, "Rename", "New name:", name) ?? "").Trim();
        if (nn.Length == 0 || nn == name) return;
        if (nn is "." or ".." || nn.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ThemedDialog.Info(this, "Rename", "That name isn't allowed.");
            return;
        }
        string target = Path.Combine(Path.GetDirectoryName(old)!, nn);
        // Windows names are not case-sensitive, so "notes.txt" -> "Notes.txt" finds the file itself. That is a rename, not a clash.
        bool sameFileCaseChange = string.Equals(target, old, StringComparison.OrdinalIgnoreCase);
        if (!sameFileCaseChange && (File.Exists(target) || Directory.Exists(target)))
        {
            ThemedDialog.Info(this, "Rename", $"'{nn}' already exists here.");
            return;
        }
        try
        {
            if (Directory.Exists(old)) Directory.Move(old, target);
            else File.Move(old, target);
            Record("rename", () => MoveBack(target, old));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ThemedDialog.Info(this, "Rename", $"Rename failed: {ex.Message}");
        }
    }

    void Delete()
    {
        if (BlockedInZip()) return;
        if (FtpPath.IsFtp(_current))
        {
            DeleteFtp(ActiveList().SelectedItems.Cast<FileItem>().ToList());
            return;
        }
        var paths = SelectedPaths();
        if (paths.Count == 0) return;
        if (!ThemedDialog.Confirm(this, "Delete", $"Move {paths.Count} item(s) to the Recycle Bin?", "Move to Recycle Bin", "Cancel")) return;
        var handle = new WindowInteropHelper(this).Handle;
        var deleted = paths.ToList();
        if (Native.Recycle(handle, deleted)) Record("delete", () => Native.RestoreFromRecycleBin(deleted) == deleted.Count);
    }

    void NewFolder()
    {
        if (BlockedInZip()) return;
        if (FtpPath.IsFtp(_current)) { NewFolderFtp(); return; }
        string path = Path.Combine(_current, "New folder");
        for (int n = 2; Directory.Exists(path) || File.Exists(path); n++)
            path = Path.Combine(_current, $"New folder ({n})");
        try { Directory.CreateDirectory(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ThemedDialog.Info(this, "New folder", $"Could not create folder: {ex.Message}");
        }
    }

    void Properties(string path)
    {
        if (ZipBrowse.IsZipPath(path)) { SetStatus("Properties work on files on disk, not inside a zip."); return; }
        if (FtpPath.IsFtp(path)) { SetStatus("Properties are not available for FTP items yet."); return; }
        try
        {
            bool isDir = Directory.Exists(path);
            var info = isDir ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
            string size = isDir ? "Folder" : $"{Format.Size(((FileInfo)info).Length)} ({((FileInfo)info).Length:N0} bytes)";
            ThemedDialog.Info(this, "Properties", $"Name: {info.Name}\nLocation: {Path.GetDirectoryName(path)}\nSize: {size}\n" +
                $"Modified: {info.LastWriteTime:g}\nCreated: {info.CreationTime:g}\nAttributes: {info.Attributes}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ThemedDialog.Info(this, "Properties", ex.Message);
        }
    }

    // ---- undo ---------------------------------------------------------------
    // Each finished operation pushes a step that reverses it. Ctrl+Z pops the newest one.
    readonly Stack<(string Label, Func<bool> Undo)> _undoStack = new();

    void Record(string label, Func<bool> undo) => _undoStack.Push((label, undo));

    void Undo()
    {
        if (_undoStack.Count == 0) { SetStatus("Nothing to undo."); return; }
        var (label, undo) = _undoStack.Pop();
        try
        {
            bool ok = undo();
            SetStatus(ok ? $"Undid {label}." : $"Could not undo {label}. The items have been moved or deleted since.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            SetStatus($"Could not undo {label}.");
            ThemedDialog.Info(this, "Undo", $"Could not undo {label}.\n\n{ex.Message}");
        }
        Refresh();
    }

    // Moves an item back. False when it is no longer at 'from'.
    static bool MoveBack(string from, string to)
    {
        if (Directory.Exists(from)) Directory.Move(from, to);
        else if (File.Exists(from)) File.Move(from, to);
        else return false;
        return true;
    }

    // ---- background jobs ----------------------------------------------------
    CancellationTokenSource _job;

    // Runs work on a background thread with a progress bar and Cancel in the status bar. Esc also cancels.
    async Task<T> RunJob<T>(string what, Func<IProgress<int>, CancellationToken, T> work)
    {
        var job = new CancellationTokenSource();
        _job = job;
        var progress = new Progress<int>(n => SetStatus($"{what}... {n} file(s) done. Press Cancel or Esc to stop."));
        JobBar.Visibility = Visibility.Visible;
        JobCancel.Visibility = Visibility.Visible;
        SetStatus($"{what}...");
        try { return await Task.Run(() => work(progress, job.Token)); }
        finally
        {
            _job = null;
            JobBar.Visibility = Visibility.Collapsed;
            JobCancel.Visibility = Visibility.Collapsed;
            job.Dispose();
        }
    }

    void CancelJob() => _job?.Cancel();
    void JobCancel_Click(object sender, RoutedEventArgs e) => CancelJob();

    // ---- pinned folders (Quick access) ---------------------------------------
    List<string> _pins = new();

    static string PinFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileExpImproved", "pinned.txt");

    static List<string> LoadPins()
    {
        try { return File.Exists(PinFile) ? File.ReadAllLines(PinFile).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : new(); }
        catch (IOException) { return new(); }
    }

    void TogglePin(string path)
    {
        if (ZipBrowse.IsZipPath(path) || FtpPath.IsFtp(path) || !Directory.Exists(path))
        {
            SetStatus("Only folders on this PC can be pinned.");
            return;
        }
        bool pinned = _pins.Contains(path, StringComparer.OrdinalIgnoreCase);
        if (pinned) _pins.RemoveAll(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
        else _pins.Add(path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PinFile)!);
            File.WriteAllLines(PinFile, _pins);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Could not save the pinned folders.");
            return;
        }
        BuildSidebar();
        SetStatus($"{(pinned ? "Unpinned" : "Pinned")} {path}.");
    }

    // 7-Zip's programs live here when it is installed; the menu offers its items only then.
    static string SevenZipDir() =>
        new[] { @"C:\Program Files\7-Zip", @"C:\Program Files (x86)\7-Zip" }.FirstOrDefault(d => File.Exists(Path.Combine(d, "7zG.exe")));

    // ---- batch rename, duplicates and folder compare ---------------------------------
    static bool LocalOnly(IEnumerable<string> paths) => paths.All(p => !FtpPath.IsFtp(p) && !ZipBrowse.IsZipPath(p));

    // Renames the selection with one pattern: {n} is the number, {name} the old name, {ext} the extension.
    void BatchRename()
    {
        if (BlockedInZip()) return;
        var paths = SelectedPaths();
        if (paths.Count < 2 || !LocalOnly(paths) || FtpPath.IsFtp(_current)) { SetStatus("Select two or more items on this PC to rename."); return; }
        string pattern = ThemedDialog.Prompt(this, "Batch rename",
            "Pattern. {n} is the number, {name} is the old name without extension, {ext} is the extension. Example: photo_{n}", "photo_{n}");
        if (string.IsNullOrWhiteSpace(pattern)) return;

        int width = paths.Count.ToString().Length;
        var plan = new List<(string From, string To)>();
        for (int i = 0; i < paths.Count; i++)
        {
            string p = paths[i];
            bool isDir = Directory.Exists(p);
            string ext = isDir ? "" : Path.GetExtension(p);
            string name = pattern
                .Replace("{n}", (i + 1).ToString().PadLeft(width, '0'))
                .Replace("{name}", Path.GetFileNameWithoutExtension(p))
                .Replace("{ext}", ext.TrimStart('.'));
            if (!isDir && !pattern.Contains("{ext}")) name += ext;
            plan.Add((p, Path.Combine(Path.GetDirectoryName(p)!, name)));
        }
        if (plan.Any(x => Path.GetFileName(x.To).Trim().Length == 0 || Path.GetFileName(x.To).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            ThemedDialog.Info(this, "Batch rename", "Some new names are not allowed. Check the pattern.");
            return;
        }
        var sources = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var x in plan)
        {
            if (!names.Add(x.To))
            {
                ThemedDialog.Info(this, "Batch rename", $"Two items would both be called '{Path.GetFileName(x.To)}'. Use {{n}} in the pattern.");
                return;
            }
            if (!sources.Contains(x.To) && (File.Exists(x.To) || Directory.Exists(x.To)))
            {
                ThemedDialog.Info(this, "Batch rename", $"'{Path.GetFileName(x.To)}' already exists here.");
                return;
            }
        }
        string examples = string.Join("\n", plan.Take(4).Select(x => $"{Path.GetFileName(x.From)}  →  {Path.GetFileName(x.To)}"));
        if (!ThemedDialog.Confirm(this, "Batch rename", $"Rename {plan.Count} items?\n\n{examples}{(plan.Count > 4 ? "\n…" : "")}", "Rename", "Cancel")) return;

        // Two passes through temporary names, so a new name can safely be an old name of another item.
        var moves = new List<(string From, string Temp, string To, bool Done)>();
        try
        {
            foreach (var x in plan)
            {
                string temp = Path.Combine(Path.GetDirectoryName(x.From)!, "fe-tmp-" + Guid.NewGuid().ToString("N"));
                MoveBack(x.From, temp);
                moves.Add((x.From, temp, x.To, false));
            }
            for (int i = 0; i < moves.Count; i++)
            {
                MoveBack(moves[i].Temp, moves[i].To);
                moves[i] = (moves[i].From, moves[i].Temp, moves[i].To, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Put every item back where it started, as far as possible.
            foreach (var m in moves.AsEnumerable().Reverse())
            {
                try
                {
                    if (m.Done) MoveBack(m.To, m.Temp);
                    MoveBack(m.Temp, m.From);
                }
                catch (Exception) { }
            }
            Refresh();
            ThemedDialog.Info(this, "Batch rename", $"Rename stopped and the items were put back where they were.\n\n{ex.Message}");
            return;
        }
        var undoList = moves.Select(m => (m.From, m.To)).ToList();
        Record("batch rename", () => undoList.Select(u => MoveBack(u.To, u.From)).ToList().All(ok => ok));
        SetStatus($"Renamed {plan.Count} items.");
        Refresh();
    }

    // Finds files with identical content under this folder, then offers to recycle the extra copies.
    async void FindDuplicates()
    {
        if (BlockedInZip() || FtpPath.IsFtp(_current)) { SetStatus("Find duplicates works on folders on this PC."); return; }
        if (_job != null) { SetStatus("Wait for the current job to finish."); return; }
        string dir = _current;
        try
        {
            var groups = await RunJob("Looking for duplicates", (p, ct) => FolderTools.FindDuplicates(dir, p, ct));
            if (groups.Count == 0)
            {
                SetStatus("No duplicate files found.");
                ThemedDialog.Info(this, "Duplicates", "No duplicate files were found in this folder or its sub-folders.");
                return;
            }
            int extra = groups.Sum(g => g.Count - 1);
            var sb = new System.Text.StringBuilder();
            foreach (var g in groups)
            {
                sb.AppendLine($"{g.Count} identical files ({Format.Size(new FileInfo(g[0]).Length)} each):");
                foreach (var f in g) sb.AppendLine("  " + Path.GetRelativePath(dir, f));
                sb.AppendLine();
            }
            sb.AppendLine($"{extra} extra copies. The first file in each group is kept.");
            SetStatus($"Found {groups.Count} duplicate group(s), {extra} extra copies.");
            new ReportWindow(this, $"Duplicates: {groups.Count} group(s)", sb.ToString(),
                $"Recycle {extra} extra copies", () => RecycleExtras(groups)).ShowDialog();
        }
        catch (OperationCanceledException) { SetStatus("Duplicate search cancelled."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Duplicate search failed.");
            ThemedDialog.Info(this, "Duplicates", $"Could not finish the search.\n\n{ex.Message}");
        }
    }

    void RecycleExtras(List<List<string>> groups)
    {
        var extras = groups.SelectMany(g => g.Skip(1)).ToList();
        if (!ThemedDialog.Confirm(this, "Duplicates", $"Move {extras.Count} extra copies to the Recycle Bin? The first file in each group stays.", "Move to Recycle Bin", "Cancel")) return;
        if (!Native.Recycle(new WindowInteropHelper(this).Handle, extras)) { SetStatus("Recycle was cancelled or failed."); return; }
        Record("recycle duplicates", () => Native.RestoreFromRecycleBin(extras) == extras.Count);
        SetStatus($"Moved {extras.Count} extra copies to the Recycle Bin.");
        Refresh();
    }

    // Compares this folder with the one selected in the list, by name, size and date.
    void CompareFolders()
    {
        var sel = SelectedPaths();
        if (sel.Count != 1 || !Directory.Exists(sel[0]) || !LocalOnly(sel) || FtpPath.IsFtp(_current) || ZipBrowse.IsZipPath(_current))
        {
            SetStatus("Select one folder on this PC to compare with this folder.");
            return;
        }
        new ReportWindow(this, "Compare folders", FolderTools.Compare(_current, sel[0])).ShowDialog();
        SetStatus($"Compared with {sel[0]}.");
    }

    // ---- PDF tools ------------------------------------------------------------
    static bool IsLocalPdf(string p) =>
        p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && File.Exists(p) && !ZipBrowse.IsZipPath(p) && !FtpPath.IsFtp(p);

    async void MergeSelectedPdfs()
    {
        var pdfs = SelectedPaths();
        if (pdfs.Count < 2 || !pdfs.All(IsLocalPdf)) { SetStatus("Select two or more PDF files to merge."); return; }
        if (_job != null) { SetStatus("Wait for the current job to finish."); return; }
        string dir = _current;
        var handle = new WindowInteropHelper(this).Handle;
        try
        {
            string outPdf = await RunJob("Merging PDFs", (p, ct) => Converter.MergePdfs(pdfs, dir, p, ct));
            Record("merge", () => Native.Recycle(handle, new[] { outPdf }));
            SetStatus($"Merged {pdfs.Count} PDFs into {Path.GetFileName(outPdf)}.");
            Refresh();
        }
        catch (OperationCanceledException) { SetStatus("Merge cancelled."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            SetStatus("Merge failed.");
            ThemedDialog.Info(this, "Merge PDFs", $"Could not merge.\n\n{ex.Message}");
        }
    }

    async void SplitSelectedPdf()
    {
        var sel = SelectedPaths();
        if (sel.Count != 1 || !IsLocalPdf(sel[0])) { SetStatus("Select one PDF file to split."); return; }
        if (_job != null) { SetStatus("Wait for the current job to finish."); return; }
        string pdf = sel[0], dir = _current;
        var handle = new WindowInteropHelper(this).Handle;
        try
        {
            var made = await RunJob("Splitting PDF", (p, ct) => Converter.SplitPdf(pdf, dir, p, ct));
            Record("split", () => Native.Recycle(handle, made));
            SetStatus($"Split into {made.Count} PDF file(s).");
            Refresh();
        }
        catch (OperationCanceledException) { SetStatus("Split cancelled. Files already written were removed."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            SetStatus("Split failed.");
            ThemedDialog.Info(this, "Split PDF", $"Could not split.\n\n{ex.Message}");
        }
    }

    // Windows' own "Open with" chooser for one file on disk.
    void OpenWith(string path)
    {
        if (ZipBrowse.IsZipPath(path) || FtpPath.IsFtp(path) || Directory.Exists(path)) { SetStatus("Open with works on files on disk."); return; }
        Process.Start("rundll32.exe", $"shell32.dll,OpenAs_RunDLL \"{path}\"");
    }

    // Writes a .lnk to the target in folder, named like Windows does ("name - Shortcut.lnk").
    void CreateShortcut(string target, string folder)
    {
        if (ZipBrowse.IsZipPath(target) || FtpPath.IsFtp(target) || string.IsNullOrEmpty(folder)) { SetStatus("Shortcuts work on files on disk."); return; }
        try
        {
            string stem = Path.GetFileNameWithoutExtension(target);
            string lnk = Path.Combine(folder, stem + " - Shortcut.lnk");
            for (int n = 2; File.Exists(lnk); n++) lnk = Path.Combine(folder, $"{stem} - Shortcut ({n}).lnk");
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic sc = shell.CreateShortcut(lnk);
            sc.TargetPath = target;
            sc.WorkingDirectory = Path.GetDirectoryName(target);
            sc.Save();
            SetStatus($"Created shortcut {Path.GetFileName(lnk)}.");
            if (folder == _current) Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            SetStatus("Could not create shortcut.");
            ThemedDialog.Info(this, "Shortcut", $"Could not create the shortcut.\n\n{ex.Message}");
        }
    }

    void EditInNotepad(string path)
    {
        if (ZipBrowse.IsZipPath(path) || FtpPath.IsFtp(path) || Directory.Exists(path)) { SetStatus("Edit in Notepad works on files on disk."); return; }
        Process.Start("notepad.exe", $"\"{path}\"");
    }

    void Reveal(string path)
    {
        if (ZipBrowse.IsZipPath(path)) path = ZipBrowse.Split(path).Archive; // show the .zip itself
        if (FtpPath.IsFtp(path)) { SetStatus("Show in Explorer is not available for FTP items."); return; }
        Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    // ---- FTP -----------------------------------------------------------------
    FtpSession _ftp;

    bool FtpBlocked(string action)
    {
        if (!FtpPath.IsFtp(_current)) return false;
        SetStatus($"{action} is not available on FTP yet. Use Download to copy files to this PC.");
        return true;
    }

    async void Ftp_Click(object sender, RoutedEventArgs e)
    {
        var login = new FtpLoginWindow(this);
        if (login.ShowDialog() != true) return;
        string host = login.Host, user = login.User, pass = login.Password;
        bool ftps = login.Encrypted, acceptAny = login.AcceptAnyCertificate;
        SetStatus($"Connecting to {host}{(ftps ? " (encrypted)" : "")}…");
        try
        {
            var session = await Task.Run(() => FtpSession.Connect(host, user, pass, ftps, acceptAny));
            _ftp?.Dispose();
            _ftp = session;
            await NavigateAsync(FtpPath.Root(host), push: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus("Connection failed.");
            ThemedDialog.Info(this, "Connect to FTP server", $"Could not connect to {host}.\n\n{ex.Message}");
        }
    }

    async Task OpenFtpFile(string ftpFile)
    {
        string temp = Path.Combine(Path.GetTempPath(), "fe-ftp");
        Directory.CreateDirectory(temp);
        var session = _ftp;
        try
        {
            SetStatus($"Downloading {Path.GetFileName(ftpFile)}…");
            await Task.Run(() => session.Download(ftpFile, temp));
            string local = Path.Combine(temp, Path.GetFileName(ftpFile));
            Process.Start(new ProcessStartInfo(local) { UseShellExecute = true });
            SetStatus("Opened.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus("Download failed.");
            ThemedDialog.Info(this, "File Exp Improved", $"Could not open this file.\n\n{ex.Message}");
        }
    }

    /// Uploads local files into an FTP folder. Local files are never deleted, even for a move.
    async Task UploadToFtp(IReadOnlyList<string> sources, string ftpFolder)
    {
        var files = sources.Where(File.Exists).ToList();
        var folders = sources.Where(s => Directory.Exists(s) && !File.Exists(s)).ToList();
        if (files.Count + folders.Count == 0) { SetStatus("Nothing to upload."); return; }
        var session = _ftp;
        SetStatus($"Uploading {files.Count + folders.Count} item(s)…");
        try
        {
            await Task.Run(() =>
            {
                foreach (var f in files) session.Upload(f, ftpFolder);
                foreach (var d in folders) session.UploadFolder(d, ftpFolder);
            });
            SetStatus($"Uploaded {files.Count} file(s) and {folders.Count} folder(s). Local items were kept.");
            if (ftpFolder == _current) Refresh();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus("Upload failed.");
            ThemedDialog.Info(this, "File Exp Improved", $"Upload failed.\n\n{ex.Message}");
        }
    }

    void RenameFtp()
    {
        var items = ActiveList().SelectedItems.Cast<FileItem>().ToList();
        if (items.Count != 1) { SetStatus("Select one item to rename."); return; }
        var item = items[0];
        string nn = (ThemedDialog.Prompt(this, "Rename on FTP server", "New name:", item.Name) ?? "").Trim();
        if (nn.Length == 0 || nn == item.Name) return;
        var session = _ftp;
        try
        {
            SetStatus($"Renaming {item.Name}…");
            Task.Run(() => session.Rename(item.FullPath, item.IsDir, nn)).Wait();
            SetStatus($"Renamed to {nn}.");
            Refresh();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus("Rename failed.");
            ThemedDialog.Info(this, "Rename on FTP server", $"Rename failed.\n\n{ex.InnerException?.Message ?? ex.Message}");
        }
    }

    void NewFolderFtp()
    {
        var session = _ftp;
        var folder = _current;
        try
        {
            string name = Task.Run(() => session.NewFolder(folder)).GetAwaiter().GetResult();
            SetStatus($"Created {name}.");
            Refresh();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus("Could not create the folder.");
            ThemedDialog.Info(this, "New folder on FTP server", $"Could not create the folder.\n\n{ex.Message}");
        }
    }

    void UploadPick()
    {
        if (!FtpPath.IsFtp(_current)) { SetStatus("Upload works on FTP folders only."); return; }
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose files to upload", Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        _ = UploadToFtp(dlg.FileNames, _current);
    }

    void UploadFolderPick()
    {
        if (!FtpPath.IsFtp(_current)) { SetStatus("Upload works on FTP folders only."); return; }
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose a folder to upload" };
        if (dlg.ShowDialog(this) != true) return;
        _ = UploadToFtp(new[] { dlg.FolderName }, _current);
    }

    /// Permanently deletes items on the FTP server after an explicit confirmation.
    async void DeleteFtp(List<FileItem> items)
    {
        if (items.Count == 0) { SetStatus("Select items to delete."); return; }
        int folders = items.Count(i => i.IsDir);
        string what = folders > 0 ? $"{items.Count} item(s), including {folders} folder(s) with everything inside them" : $"{items.Count} file(s)";
        if (!ThemedDialog.Confirm(this, "Delete from FTP server",
            $"Permanently delete {what} from the FTP server?\n\nFTP has no Recycle Bin. This cannot be undone.",
            "Delete forever", "Cancel")) return;

        var session = _ftp;
        var targets = items.Select(i => (i.FullPath, i.IsDir)).ToList();
        SetStatus($"Deleting {items.Count} item(s)…");
        try
        {
            await Task.Run(() => { foreach (var (path, isDir) in targets) session.DeleteItem(path, isDir); });
            SetStatus($"Deleted {items.Count} item(s) from the server.");
            Refresh();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus("Delete failed.");
            ThemedDialog.Info(this, "Delete from FTP server", $"Delete failed. Some items may already be gone. Refreshing.\n\n{ex.Message}");
            Refresh();
        }
    }

    async void DownloadSelected()
    {
        if (!FtpPath.IsFtp(_current)) { SetStatus("Download works on FTP folders only."); return; }
        var files = ActiveList().SelectedItems.Cast<FileItem>().Where(f => !f.IsDir).ToList();
        if (files.Count == 0) { SetStatus("Select one or more files to download."); return; }
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose a folder to save to",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dlg.ShowDialog(this) != true) return;
        string dest = dlg.FolderName;
        var session = _ftp;
        SetStatus($"Downloading {files.Count} file(s)…");
        try
        {
            await Task.Run(() => { foreach (var f in files) session.Download(f.FullPath, dest); });
            SetStatus($"Downloaded {files.Count} file(s) to {dest}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus("Download failed.");
            ThemedDialog.Info(this, "File Exp Improved", $"Download failed.\n\n{ex.Message}");
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _ftp?.Dispose();
        base.OnClosed(e);
    }

    // ---- theme ------------------------------------------------------------------
    // ---- theme ------------------------------------------------------------------
    int _themeIndex; // index into Themes.All; 0 is Dark, the default

    // Windows File Explorer's own icon, read from explorer.exe. Falls back to the folder icon if that fails.
    static ImageSource ExplorerIcon()
    {
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        return Native.LargeIcon(exe, 256) ?? IconCache.Get("folder", true).Icon;
    }

    // F1: every keyboard shortcut in one list.
    // F1: the shortcut editor. Changes apply at once and are saved.
    void ShowShortcuts() => new HotkeysWindow(this).ShowDialog();

    // Text size, chosen in the wheel and remembered like the theme. Scales the base font of the whole window.
    static readonly double[] TextScales = { 1.0, 1.25, 1.5, 1.75 };
    static string TextSizeFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileExpImproved", "textsize.txt");

    static int LoadTextSize()
    {
        try
        {
            return int.TryParse(File.ReadAllText(TextSizeFile).Trim(), out int i) && i >= 0 && i < TextScales.Length ? i : 0;
        }
        catch (IOException) { return 0; }
    }

    void SetTextSize(int index)
    {
        FontSize = 12 * TextScales[index];
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(TextSizeFile)!);
            File.WriteAllText(TextSizeFile, index.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        SetStatus($"Text size {TextScales[index] * 100:0}%.");
    }

    WheelSlice[] TextSizeSlices()
    {
        var list = TextScales.Select((s, i) => new WheelSlice($"{s * 100:0}%", () => SetTextSize(i))).ToList();
        list.Add(new WheelSlice("◂ Back", () => ShowWheelPage(MainSlices(), "Actions"), Keep: true));
        return list.ToArray();
    }

    // The chosen theme is remembered in the user's AppData folder, so the next start uses it.
    static string ThemeFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileExpImproved", "theme.txt");

    static int LoadThemeIndex()
    {
        try
        {
            int i = Array.FindIndex(Themes.All, t => t.Name == File.ReadAllText(ThemeFile).Trim());
            return i < 0 ? 0 : i;
        }
        catch
        {
            return 0; // no saved theme yet
        }
    }

    void ApplyTheme()
    {
        var (name, colors) = Themes.All[_themeIndex];
        for (int i = 0; i < Themes.Keys.Length; i++)
            Resources[Themes.Keys[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
        // Lists and menus select with the system highlight colors. Point them at the theme too, or the selected row
        // keeps the Windows accent (pale blue) and the theme text on top of it becomes unreadable.
        var selected = Resources["SelectedBg"];
        var text = Resources["TextFg"];
        Resources[SystemColors.HighlightBrushKey] = selected;
        Resources[SystemColors.InactiveSelectionHighlightBrushKey] = selected;
        Resources[SystemColors.HighlightTextBrushKey] = text;
        Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = text;
        ThemeBtn.Content = $"Theme: {name}";
        AutomationProperties.SetName(ThemeBtn, $"Color theme: {name}. Activate to change.");
    }

    void SetTheme(int index)
    {
        int n = Themes.All.Length;
        _themeIndex = ((index % n) + n) % n;
        ApplyTheme();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ThemeFile));
            File.WriteAllText(ThemeFile, Themes.All[_themeIndex].Name);
        }
        catch
        {
            // Not saved, but the theme still applies for this session.
        }
        SetStatus($"Theme: {Themes.All[_themeIndex].Name}.");
    }

    void Theme_Click(object sender, RoutedEventArgs e) => SetTheme(_themeIndex + 1);

    // ---- action wheel: hold Q ----------------------------------------------------
    // Hold Q and the wheel opens under the pointer. Move onto a slice and release Q to run it. Slices that open a
    // sub-page (Convert, Theme) keep the wheel open. Arrow keys + Enter, or a click, also work. Esc or a right-click closes it.
    bool _wheelFromKey;

    void OpenWheel()
    {
        var p = Mouse.GetPosition(this);
        double m = RadialWheel.OuterRadius + 12;
        p = new Point(Math.Clamp(p.X, m, Math.Max(m, ActualWidth - m)), Math.Clamp(p.Y, m, Math.Max(m, ActualHeight - m)));
        Wheel.Open(p, MainSlices(), "Actions");
        SetStatus("Action wheel open. Move to a slice and release Q, or use the arrow keys and Enter. Esc closes it.");
    }

    void ShowWheelPage(WheelSlice[] slices, string title) => Wheel.SetPage(slices, title);

    void CloseWheel()
    {
        Wheel.Close();
        _wheelFromKey = false;
    }

    void PickWheel()
    {
        var slice = Wheel.HotSlice;
        if (slice == null) return;
        if (!slice.Keep) CloseWheel();
        slice.Run();
    }

    void AnnounceWheel() => SetStatus(Wheel.HotSlice is { } s ? $"Wheel: {s.Label}" : "Wheel: move to a slice");

    WheelSlice[] MainSlices() => new[]
    {
        new WheelSlice("Open", OpenSelected),
        new WheelSlice("Copy", () => CopyOrCut(false)),
        new WheelSlice("Cut", () => CopyOrCut(true)),
        new WheelSlice("Paste", Paste),
        new WheelSlice("Rename", Rename),
        new WheelSlice("Delete", Delete),
        new WheelSlice("Theme ▸", () => ShowWheelPage(ThemeSlices(), "Theme"), Keep: true),
        new WheelSlice("Convert ▸", () => ShowWheelPage(ConvertSlices(), "Convert to"), Keep: true),
        new WheelSlice("Text size ▸", () => ShowWheelPage(TextSizeSlices(), "Text size"), Keep: true),
    };

    static readonly (Converter.Target Target, string Label)[] ConvertChoices =
    {
        (Converter.Target.Pdf, "PDF"), (Converter.Target.Png, "PNG"), (Converter.Target.Jpg, "JPG"),
        (Converter.Target.Docx, "Word"), (Converter.Target.Pptx, "PowerPoint"), (Converter.Target.Txt, "Text"),
    };

    // The conversions that fit every selected file. Empty when nothing selected can be converted.
    List<Converter.Target> ConvertTargets()
    {
        var files = SelectedPaths().Where(p => !Directory.Exists(p)).ToList();
        if (files.Count == 0) return new List<Converter.Target>();
        // PDF, Word and PowerPoint files are converted one kind at a time; pictures and text may be mixed.
        bool document = files.Any(f => Converter.TargetsFor(f).Length > 0 && !Converter.IsImage(f) && !Converter.IsText(f));
        if (document && files.Select(f => Path.GetExtension(f).ToLowerInvariant()).Distinct().Count() > 1)
            return new List<Converter.Target>();
        IEnumerable<Converter.Target> fits = Converter.TargetsFor(files[0]);
        foreach (var f in files.Skip(1)) fits = fits.Intersect(Converter.TargetsFor(f));
        // A PDF holds only pictures or only text, so a mixed selection can't become one.
        if (files.Any(Converter.IsImage) && files.Any(Converter.IsText)) fits = fits.Where(t => t != Converter.Target.Pdf);
        return fits.ToList();
    }

    WheelSlice[] ConvertSlices()
    {
        var fits = ConvertTargets();
        var slices = ConvertChoices.Where(c => fits.Contains(c.Target))
            .Select(c => new WheelSlice(c.Label, () => ConvertSelectedTo(c.Target))).ToList();
        slices.Add(new WheelSlice("Zip", ZipSelected));
        slices.Add(new WheelSlice("Unzip", UnzipSelected));
        slices.Add(new WheelSlice("◂ Back", () => ShowWheelPage(MainSlices(), "Actions"), Keep: true));
        return slices.ToArray();
    }

    WheelSlice[] ThemeSlices()
    {
        var list = Themes.All.Select((t, i) => new WheelSlice(t.Name, () => SetTheme(i))).ToList();
        list.Add(new WheelSlice("◂ Back", () => ShowWheelPage(MainSlices(), "Actions"), Keep: true));
        return list.ToArray();
    }

    bool WheelKey(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Left:
            case Key.Up: Wheel.Step(-1); AnnounceWheel(); return true;
            case Key.Right:
            case Key.Down: Wheel.Step(1); AnnounceWheel(); return true;
            case Key.Enter: PickWheel(); return true;
            case Key.Escape: CloseWheel(); return true;
            default: return false;
        }
    }

    void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Q || !_wheelFromKey) return;
        e.Handled = true;
        _wheelFromKey = false;
        if (Wheel.HotSlice != null) PickWheel();
        else CloseWheel();
    }

    void Window_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!Wheel.IsOpen) return;
        int before = Wheel.Hot;
        if (Wheel.Hover(e.GetPosition(Wheel)) != before) AnnounceWheel();
    }

    void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!Wheel.IsOpen) return;
        e.Handled = true;
        if (Wheel.HotSlice != null) PickWheel();
        else CloseWheel();
    }

    void Window_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!Wheel.IsOpen) return;
        e.Handled = true;
        CloseWheel();
    }

    // ---- convert ------------------------------------------------------------------
    // Converts the selected local pictures or text files and saves the results in this folder, never overwriting.
    async void ConvertSelectedTo(Converter.Target target)
    {
        if (BlockedInZip()) return;
        if (FtpPath.IsFtp(_current)) { SetStatus("Convert works on local folders. Download the files first."); return; }
        var sources = SelectedPaths().Where(p => !Directory.Exists(p)).ToList();
        if (sources.Count == 0) { SetStatus("Select pictures or text files to convert first."); return; }
        try
        {
            SetStatus("Converting…");
            // PDF pages are rendered on a background thread so the window keeps responding.
            var (created, skipped) = await Task.Run(() => Converter.Run(sources, target, _current));
            string names = string.Join(", ", created.Select(p => Path.GetFileName(p)));
            SetStatus($"Created {created.Count} file(s): {names}." +
                (skipped > 0 ? $" Skipped {skipped} item(s) that can't be converted." : ""));
            Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            SetStatus("Conversion failed.");
            ThemedDialog.Info(this, "Convert", $"Could not convert.\n\n{ex.Message}");
        }
    }

    // ---- zip -------------------------------------------------------------------------
    // Zips the selected files and folders into one archive in this folder, never overwriting.
    // True (and says so) when the window shows the inside of an archive, which is read-only.
    bool BlockedInZip()
    {
        if (!ZipBrowse.IsZipPath(_current)) return false;
        SetStatus("Zip contents are read-only. Unzip the archive to change them.");
        return true;
    }

    async void ZipSelected()
    {
        if (BlockedInZip()) return;
        if (FtpPath.IsFtp(_current)) { SetStatus("Zip works on local folders. Download the files first."); return; }
        var paths = SelectedPaths();
        if (paths.Count == 0) { SetStatus("Select files or folders to zip first."); return; }
        if (_job != null) { SetStatus("Wait for the current job to finish."); return; }
        string dir = _current;
        var handle = new WindowInteropHelper(this).Handle;
        try
        {
            string zip = await RunJob("Zipping", (p, ct) => Archive.Zip(paths, dir, p, ct));
            Record("zip", () => Native.Recycle(handle, new[] { zip }));
            SetStatus($"Zipped {paths.Count} item(s) into {Path.GetFileName(zip)}.");
            Refresh();
        }
        catch (OperationCanceledException)
        {
            SetStatus("Zip cancelled. The partial archive was removed.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus("Zip failed.");
            ThemedDialog.Info(this, "Zip", $"Could not zip.\n\n{ex.Message}");
        }
    }

    // Unzips each selected .zip into a new folder beside it.
    async void UnzipSelected()
    {
        if (FtpPath.IsFtp(_current)) { SetStatus("Unzip works on local folders. Download the archive first."); return; }
        var zips = SelectedPaths().Where(p => File.Exists(p) && p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
        if (zips.Count == 0) { SetStatus("Select one or more .zip files to unzip first."); return; }
        if (_job != null) { SetStatus("Wait for the current job to finish."); return; }
        string dir = _current;
        var handle = new WindowInteropHelper(this).Handle;
        // Filled as each archive finishes, so a cancel still knows which folders exist.
        var made = new List<string>();
        try
        {
            await RunJob("Unzipping", (p, ct) =>
            {
                foreach (var z in zips) made.Add(Archive.Unzip(z, dir, p, ct));
                return made;
            });
            Record("unzip", () => Native.Recycle(handle, made));
            SetStatus($"Unzipped into {string.Join(", ", made.Select(m => Path.GetFileName(m)))}.");
            Refresh();
        }
        catch (OperationCanceledException)
        {
            if (made.Count > 0) Record("unzip", () => Native.Recycle(handle, made));
            SetStatus($"Unzip cancelled. {made.Count} archive(s) were already extracted.");
            Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus("Unzip failed.");
            ThemedDialog.Info(this, "Unzip", $"Could not unzip.\n\n{ex.Message}");
        }
    }

    void ConvertPdf_Click(object sender, RoutedEventArgs e) => ConvertToPdf(false);

    static readonly string[] ImageExts = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };

    // Saves every selected picture into one PDF (one page each); optionally opens it in the default PDF viewer.
    void ConvertToPdf(bool open)
    {
        var images = SelectedPaths().Where(p => ImageExts.Contains(Path.GetExtension(p).ToLowerInvariant())).ToList();
        if (images.Count == 0)
        {
            ThemedDialog.Info(this, "Convert to PDF", "Select one or more pictures (png, jpg, bmp, gif, tif) first.");
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "PDF document|*.pdf",
            FileName = images.Count == 1 ? Path.GetFileNameWithoutExtension(images[0]) + ".pdf" : "Pictures.pdf",
            InitialDirectory = _current,
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            PdfWriter.Save(images, dlg.FileName);
            if (open) Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or UriFormatException)
        {
            ThemedDialog.Info(this, "Convert to PDF", $"Could not create the PDF.\n{ex.Message}");
        }
    }

    // ---- context menu and right-click selection --------------------------------
    ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        MenuItem Add(string header, Action action, string gesture = null)
        {
            var item = new MenuItem { Header = gesture == null ? header : $"{header}\t{gesture}" };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
        Add("Open", OpenSelected, "Enter");
        Add("Open with...", () => { var p = SelectedPaths(); if (p.Count > 0) OpenWith(p[0]); });
        Add("Edit in Notepad", () => { var p = SelectedPaths(); if (p.Count > 0) EditInNotepad(p[0]); });
        menu.Items.Add(new Separator());
        // The gestures shown here come from the shortcut table, so they match what the keys really do.
        Add("Cut", () => CopyOrCut(true), Hotkeys.Describe("cut"));
        Add("Copy", () => CopyOrCut(false), Hotkeys.Describe("copy"));
        Add("Paste", Paste, Hotkeys.Describe("paste"));
        menu.Items.Add(new Separator());
        Add("Rename", Rename, Hotkeys.Describe("rename"));
        var deleteItem = Add("Move to Recycle Bin", Delete, Hotkeys.Describe("delete"));
        // The label must say what really happens: FTP has no Recycle Bin, so its delete is permanent.
        menu.Opened += (_, _) => deleteItem.Header = FtpPath.IsFtp(_current)
            ? $"Delete from FTP server (permanent)\t{Hotkeys.Describe("delete")}"
            : $"Move to Recycle Bin\t{Hotkeys.Describe("delete")}";
        Add("Show in Explorer", () => { var p = SelectedPaths(); if (p.Count > 0) Reveal(p[0]); });
        Add("Compress to zip", ZipSelected);
        var mergeItem = Add("Merge PDFs...", MergeSelectedPdfs);
        var splitItem = Add("Split PDF into one file per page", SplitSelectedPdf);
        menu.Opened += (_, _) =>
        {
            var sel = SelectedPaths();
            mergeItem.Visibility = sel.Count >= 2 && sel.All(IsLocalPdf) ? Visibility.Visible : Visibility.Collapsed;
            splitItem.Visibility = sel.Count == 1 && IsLocalPdf(sel[0]) ? Visibility.Visible : Visibility.Collapsed;
        };
        var pinItem = Add("Pin to Quick access", () => { var p = SelectedPaths(); if (p.Count > 0) TogglePin(p[0]); });
        menu.Opened += (_, _) =>
        {
            var p = SelectedPaths();
            pinItem.Header = p.Count == 1 && _pins.Contains(p[0], StringComparer.OrdinalIgnoreCase) ? "Unpin from Quick access" : "Pin to Quick access";
        };
        var batchItem = Add("Batch rename...", BatchRename);
        var compareItem = Add("Compare with selected folder...", CompareFolders);
        var duplicatesItem = Add("Find duplicate files here...", FindDuplicates);
        menu.Opened += (_, _) =>
        {
            var sel = SelectedPaths();
            bool local = LocalOnly(sel) && !FtpPath.IsFtp(_current) && !ZipBrowse.IsZipPath(_current);
            batchItem.Visibility = local && sel.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
            compareItem.Visibility = local && sel.Count == 1 && Directory.Exists(sel[0]) ? Visibility.Visible : Visibility.Collapsed;
            duplicatesItem.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        };
        if (SevenZipDir() is string sevenZip)
        {
            var sz = new MenuItem { Header = "7-Zip" };
            void SevenZipItem(string header, Func<List<string>, string> args, string exe)
            {
                var it = new MenuItem { Header = header };
                it.Click += (_, _) =>
                {
                    var p = SelectedPaths();
                    if (p.Count == 0 || p.Any(x => FtpPath.IsFtp(x) || ZipBrowse.IsZipPath(x))) { SetStatus("7-Zip works on files and folders on this PC."); return; }
                    Process.Start(Path.Combine(sevenZip, exe), args(p));
                };
                sz.Items.Add(it);
            }
            SevenZipItem("Add to archive...", p => "a -ad -- " + string.Join(" ", p.Select(x => $"\"{x}\"")), "7zG.exe");
            SevenZipItem("Open in 7-Zip", p => $"\"{p[0]}\"", "7zFM.exe");
            menu.Items.Add(sz);
        }
        Add("Open in new tab", () => { var p = SelectedPaths(); if (p.Count > 0 && Directory.Exists(p[0]) && !FtpPath.IsFtp(p[0]) && !ZipBrowse.IsZipPath(p[0])) _ = NewTabAt(p[0]); });
        Add("Open in new window", () => { var p = SelectedPaths(); if (p.Count > 0 && Directory.Exists(p[0]) && !FtpPath.IsFtp(p[0]) && !ZipBrowse.IsZipPath(p[0])) Process.Start(Environment.ProcessPath, $"\"{p[0]}\""); });
        Add("Create shortcut", () => { var p = SelectedPaths(); if (p.Count > 0) CreateShortcut(p[0], Path.GetDirectoryName(p[0])); });
        Add("Send to Desktop (shortcut)", () => { var p = SelectedPaths(); if (p.Count > 0) CreateShortcut(p[0], Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)); });
        Add("Copy path", () => { var p = SelectedPaths(); if (p.Count > 0) Clipboard.SetText(p[0]); });
        Add("Properties", () => { var p = SelectedPaths(); if (p.Count > 0) Properties(p[0]); });
        menu.Items.Add(new Separator());
        Add("Download to folder...", DownloadSelected);
        Add("Upload files here...", UploadPick);
        Add("Upload folder here...", UploadFolderPick);
        var pdfItems = new[]
        {
            Add("Convert to PDF...", () => ConvertToPdf(false)),
            Add("Convert to PDF and open", () => ConvertToPdf(true)),
        };
        var convert = new MenuItem { Header = "Convert to" };
        menu.Items.Add(convert);
        // Built each time the menu opens, so it only lists conversions that fit the current selection.
        menu.Opened += (_, _) =>
        {
            var fits = ConvertTargets();
            // These two items are the picture-only PDF tool, so they show only for a picture selection.
            bool pictures = SelectedPaths().Where(p => !Directory.Exists(p)).All(Converter.IsImage);
            foreach (var p in pdfItems) p.Visibility = fits.Contains(Converter.Target.Pdf) && pictures ? Visibility.Visible : Visibility.Collapsed;
            convert.Items.Clear();
            foreach (var (target, label) in ConvertChoices.Where(c => c.Target != Converter.Target.Pdf && fits.Contains(c.Target)))
            {
                var item = new MenuItem { Header = label };
                item.Click += (_, _) => ConvertSelectedTo(target);
                convert.Items.Add(item);
            }
            // Zip works on any selection, so the submenu always has at least these two.
            var zip = new MenuItem { Header = "Zip" };
            zip.Click += (_, _) => ZipSelected();
            var unzip = new MenuItem { Header = "Unzip" };
            unzip.Click += (_, _) => UnzipSelected();
            convert.Items.Add(zip);
            convert.Items.Add(unzip);
        };
        menu.Items.Add(new Separator());
        Add("New folder", NewFolder, "Ctrl+Shift+N");
        Add("Refresh", Refresh, "F5");
        return menu;
    }

    void SelectUnderMouse(ListView list, Point p)
    {
        var item = ItemAt(list, p);
        if (item != null && !list.SelectedItems.Contains(item))
        {
            list.SelectedItems.Clear();
            list.SelectedItems.Add(item);
        }
    }

    static FileItem ItemAt(ListView list, Point p)
    {
        if (list.InputHitTest(p) is not DependencyObject dep) return null;
        while (dep != null && dep is not ListViewItem)
            dep = VisualTreeHelper.GetParent(dep);
        return (dep as ListViewItem)?.Content as FileItem;
    }

    // ---- drag and drop ----------------------------------------------------------
    void List_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition((IInputElement)sender);
        _dragArmed = ItemAt((ListView)sender, _dragStart) != null;
    }

    void List_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
        var list = (ListView)sender;
        var now = e.GetPosition(list);
        if (Math.Abs(now.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(now.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragArmed = false;
        var paths = SelectedPaths();
        if (paths.Count == 0 || FtpPath.IsFtp(paths[0])) return;
        var data = new DataObject(DataFormats.FileDrop, paths.ToArray());
        DragDrop.DoDragDrop(list, data, DragDropEffects.Copy | DragDropEffects.Move);
    }

    static bool ShouldMove(DragEventArgs e, IEnumerable<string> sources, string dest)
    {
        if ((e.KeyStates & DragDropKeyStates.ControlKey) != 0) return false;
        if ((e.KeyStates & DragDropKeyStates.ShiftKey) != 0) return true;
        string first = sources.FirstOrDefault();
        return first != null && string.Equals(Path.GetPathRoot(first), Path.GetPathRoot(dest), StringComparison.OrdinalIgnoreCase);
    }

    void List_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.None; return; }
        var list = (ListView)sender;
        var target = ItemAt(list, e.GetPosition(list));
        string dest = target is { IsDir: true } ? target.FullPath : _current;
        var sources = (string[])e.Data.GetData(DataFormats.FileDrop);
        e.Effects = ShouldMove(e, sources, dest) ? DragDropEffects.Move : DragDropEffects.Copy;
    }

    void List_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
        var list = (ListView)sender;
        var target = ItemAt(list, e.GetPosition(list));
        string dest = target is { IsDir: true } ? target.FullPath : _current;
        var sources = (string[])e.Data.GetData(DataFormats.FileDrop);
        DropInto(sources, dest, ShouldMove(e, sources, dest));
    }

    void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effects = DragDropEffects.None; return; }
        var sources = (string[])e.Data.GetData(DataFormats.FileDrop);
        e.Effects = ShouldMove(e, sources, _current) ? DragDropEffects.Move : DragDropEffects.Copy;
        e.Handled = true;
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var sources = (string[])e.Data.GetData(DataFormats.FileDrop);
        DropInto(sources, _current, ShouldMove(e, sources, _current));
        e.Handled = true;
    }

    // ---- keyboard ------------------------------------------------------------------
    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return; // text boxes keep their own keys
        if (Wheel.IsOpen && WheelKey(e)) { e.Handled = true; return; }
        if (e.Key == Key.Q && Keyboard.Modifiers == ModifierKeys.None && !Wheel.IsOpen)
        {
            if (!e.IsRepeat) { OpenWheel(); _wheelFromKey = true; }
            e.Handled = true;
            return;
        }
        // Escape is fixed: it cancels a job first, then leaves search, then clears the selection.
        if (e.Key == Key.Escape)
        {
            if (_job != null) CancelJob();
            else if (_searchMode) ExitSearch();
            else ActiveList().SelectedItems.Clear();
            e.Handled = true;
            return;
        }
        // Every other shortcut comes from the editable table (see Hotkeys.cs).
        string id = Hotkeys.Find(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers);
        if (id == null) return;
        e.Handled = true;
        RunHotkey(id);
    }

    void RunHotkey(string id)
    {
        switch (id)
        {
            case "help": ShowShortcuts(); break;
            case "refresh": Refresh(); break;
            case "rename": Rename(); break;
            case "delete": Delete(); break;
            case "up": GoUp(); break;
            case "back": GoBack(); break;
            case "forward": GoForward(); break;
            case "address": EditAddress(); break;
            case "search": Filter.Focus(); Filter.SelectAll(); break;
            case "copy": CopyOrCut(false); break;
            case "cut": CopyOrCut(true); break;
            case "paste": Paste(); break;
            case "undo": Undo(); break;
            case "newfolder": NewFolder(); break;
            case "selectall": ActiveList().SelectAll(); break;
            case "newtab": _ = NewTab(); break;
            case "closetab": _ = CloseTab(_tab); break;
            case "nexttab": _ = SwitchTab((_tab + 1) % _tabs.Count); break;
            case "prevtab": _ = SwitchTab((_tab + _tabs.Count - 1) % _tabs.Count); break;
        }
    }
}

/// Shows the file's own icon in the icon view while its thumbnail has not arrived (or never will).
public sealed class NullToVisible : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value == null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
