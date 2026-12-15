using System;
using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media;

namespace FileExpImproved;

/// One file or folder shown in a list.
public sealed class FileItem : INotifyPropertyChanged
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public bool IsDir { get; init; }
    public long Size { get; init; }
    public DateTime Modified { get; init; }
    public bool Hidden { get; init; }
    public string Location { get; init; } = "";   // parent folder, set for search results
    public string TypeName { get; set; } = "";

    ImageSource _icon;
    public ImageSource Icon { get => _icon; set { _icon = value; Raise(); } }

    ImageSource _thumb;
    public ImageSource Thumb { get => _thumb; set { _thumb = value; Raise(); } }

    // A folder's total size, filled in by a background job. -1 until it is known.
    long _folderBytes = -1;
    public long FolderBytes { get => _folderBytes; set { _folderBytes = value; Raise(); Raise(nameof(SizeText)); } }

    public string SizeText => IsDir ? (FolderBytes >= 0 ? Format.Size(FolderBytes) : "") : Format.Size(Size);
    public long SortBytes => IsDir ? Math.Max(0, FolderBytes) : Size;
    public string ModifiedText => Modified == DateTime.MinValue ? "" : Modified.ToString("g");

    public event PropertyChangedEventHandler PropertyChanged;
    void Raise([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class Format
{
    static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };

    public static string Size(long bytes)
    {
        double n = bytes;
        int i = 0;
        while (n >= 1024 && i < Units.Length - 1) { n /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{n:0.#} {Units[i]}";
    }
}

/// Sort order used everywhere: folders first, then Explorer's natural (StrCmpLogicalW) order.
public sealed class ItemComparer : IComparer
{
    readonly string _column;
    readonly int _dir;

    public ItemComparer(string column, int dir) { _column = column; _dir = dir; }

    public int Compare(object x, object y)
    {
        var a = (FileItem)x;
        var b = (FileItem)y;
        if (a.IsDir != b.IsDir) return a.IsDir ? -1 : 1;
        int r = _column switch
        {
            "Modified" => a.Modified.CompareTo(b.Modified),
            "Type" => string.Compare(a.TypeName, b.TypeName, StringComparison.OrdinalIgnoreCase),
            "Size" => a.SortBytes.CompareTo(b.SortBytes),
            _ => Natural.Compare(a.Name, b.Name),
        };
        return r * _dir;
    }
}

public static class Natural
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int StrCmpLogicalW(string a, string b);

    public static int Compare(string a, string b) => StrCmpLogicalW(a, b);
}

/// Shell icons and type names, cached per extension. Only the first lookup per extension touches the shell.
public static class IconCache
{
    static readonly ConcurrentDictionary<string, (System.Windows.Media.ImageSource Icon, string Type)> Cache = new();

    // Icons that differ per file, so they are looked up per file instead of per extension.
    static readonly string[] PerFileExt = { ".exe", ".lnk", ".ico" };

    /// Cached icon and type. Per-file icons (see IsPerFile) get the extension's generic icon here,
    /// and the real one is loaded after the list is already on screen.
    public static (ImageSource Icon, string Type) Get(string name, bool isDir)
    {
        if (isDir) return Cache.GetOrAdd("<dir>", _ => Native.ShellIcon(name, true, byAttributes: true));
        string ext = Path.GetExtension(name).ToLowerInvariant();
        return Cache.GetOrAdd(ext, _ => Native.ShellIcon(name, false, byAttributes: true));
    }

    public static bool IsPerFile(string name) =>
        Array.IndexOf(PerFileExt, Path.GetExtension(name).ToLowerInvariant()) >= 0;

    /// The file's own icon (slow: reads the file's resources), used off the UI thread.
    public static ImageSource FileIcon(string path) => Native.ShellIcon(path, false, byAttributes: false).Icon;
}
