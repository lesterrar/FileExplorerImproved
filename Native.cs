using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FileExpImproved;

/// Win32 / shell interop. Everything here is the public Windows API.
internal static class Native
{
    public const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    public const uint FILE_ATTRIBUTE_HIDDEN = 0x2;
    public const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    const int FIND_FIRST_EX_LARGE_FETCH = 0x2;
    const int INVALID_HANDLE_VALUE = -1;
    const int ERROR_FILE_NOT_FOUND = 2;
    const int ERROR_NO_MORE_FILES = 18;

    // ---- Fast directory enumeration (FindFirstFileEx, basic info, large fetch) ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr FindFirstFileExW(string lpFileName, int fInfoLevelId, out WIN32_FIND_DATAW lpFindFileData,
        int fSearchOp, IntPtr lpSearchFilter, int dwAdditionalFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

    [DllImport("kernel32.dll")]
    static extern bool FindClose(IntPtr hFindFile);

    /// One raw entry from the directory, without any extra stat calls.
    public readonly record struct RawEntry(string Name, uint Attributes, long Size, DateTime Modified);

    /// Streams entries of a folder. Throws IOException on failure (e.g. access denied).
    public static IEnumerable<RawEntry> Enumerate(string folder)
    {
        string pattern = Path.Combine(folder, "*");
        IntPtr h = FindFirstFileExW(pattern, 1 /* FindExInfoBasic */, out WIN32_FIND_DATAW data,
            0 /* FindExSearchNameMatch */, IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);
        if (h.ToInt64() == INVALID_HANDLE_VALUE)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ERROR_FILE_NOT_FOUND || err == ERROR_NO_MORE_FILES) yield break;
            throw new IOException(new System.ComponentModel.Win32Exception(err).Message, err);
        }
        try
        {
            do
            {
                if (data.cFileName != "." && data.cFileName != "..")
                {
                    long size = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
                    long ft = ((long)data.ftLastWriteTime.dwHighDateTime << 32) | (uint)data.ftLastWriteTime.dwLowDateTime;
                    DateTime modified = ft > 0 ? DateTime.FromFileTime(ft) : DateTime.MinValue;
                    yield return new RawEntry(data.cFileName, data.dwFileAttributes, size, modified);
                }
            } while (FindNextFileW(h, out data));
        }
        finally
        {
            FindClose(h);
        }
    }

    // ---- Shell icons and type names (cached per extension by the caller) ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    const uint SHGFI_ICON = 0x100, SHGFI_TYPENAME = 0x400, SHGFI_USEFILEATTRIBUTES = 0x10, SHGFI_SMALLICON = 0x1;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);

    /// Shell icon and display type for a file name or folder, using attributes only (no disk access).
    public static (ImageSource Icon, string TypeName) ShellIcon(string nameOrPath, bool isDir, bool byAttributes)
    {
        var info = new SHFILEINFO();
        uint flags = SHGFI_ICON | SHGFI_TYPENAME | SHGFI_SMALLICON;
        uint attr = 0;
        if (byAttributes)
        {
            // Icon from name + attributes only: no disk access, so it is cheap and cacheable.
            flags |= SHGFI_USEFILEATTRIBUTES;
            attr = isDir ? FILE_ATTRIBUTE_DIRECTORY : 0x80u; // FILE_ATTRIBUTE_NORMAL
        }
        SHGetFileInfo(nameOrPath, attr, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
        ImageSource icon = null;
        if (info.hIcon != IntPtr.Zero)
        {
            icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                info.hIcon, System.Windows.Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            icon.Freeze();
            DestroyIcon(info.hIcon);
        }
        return (icon, info.szTypeName ?? "");
    }

    // ---- Thumbnails (IShellItemImageFactory: images, videos, PDFs, Office files) ----
    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObject);

    const int SIIGBF_RESIZETOFIT = 0x0, SIIGBF_ICONONLY = 0x4, SIIGBF_THUMBNAILONLY = 0x8;

    /// Returns a thumbnail of the given size, or null if the shell has none.
    public static ImageSource Thumbnail(string path, int size) => Shell(path, size, SIIGBF_THUMBNAILONLY);

    /// The shell's own icon at the given size. Every folder gets this, so folders look alike.
    public static ImageSource LargeIcon(string path, int size) => Shell(path, size, SIIGBF_ICONONLY);

    static ImageSource Shell(string path, int size, int mode)
    {
        try
        {
            Guid iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
            if (factory.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_RESIZETOFIT | mode, out IntPtr hbm) != 0
                || hbm == IntPtr.Zero)
                return null;
            var src = Imaging.CreateBitmapSourceFromHBitmap(hbm, IntPtr.Zero, System.Windows.Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            DeleteObject(hbm);
            src.Freeze();
            return src;
        }
        catch
        {
            return null; // no handler for this file type
        }
    }

    // ---- Native file operations: progress dialog, Recycle Bin, and undo support ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string lpszProgressTitle;
    }

    const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3, FO_RENAME = 4;
    const ushort FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMATION = 0x10, FOF_MULTIDESTFILES = 0x1, FOF_NOCONFIRMMKDIR = 0x200;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperationW(ref SHFILEOPSTRUCT lpFileOp);

    static string DoubleNull(IEnumerable<string> paths)
    {
        return string.Join("\0", paths) + "\0\0";
    }

    /// Copy or move with the native Windows progress dialog. Returns false if cancelled or failed.
    public static bool CopyOrMove(IntPtr owner, IReadOnlyList<string> sources, IReadOnlyList<string> destinations, bool move)
    {
        var op = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = move ? FO_MOVE : FO_COPY,
            pFrom = DoubleNull(sources),
            pTo = DoubleNull(destinations),
            fFlags = (ushort)(FOF_ALLOWUNDO | FOF_MULTIDESTFILES | FOF_NOCONFIRMMKDIR),
        };
        return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    /// Restores items from the Recycle Bin to where they were deleted from. Returns how many were restored.
    /// Items are matched by their original full path, so other items in the bin are left alone.
    public static int RestoreFromRecycleBin(IReadOnlyList<string> originals)
    {
        var shellType = System.Type.GetTypeFromProgID("Shell.Application");
        if (shellType == null) return 0;
        var wanted = new System.Collections.Generic.HashSet<string>(originals, System.StringComparer.OrdinalIgnoreCase);
        dynamic shell = System.Activator.CreateInstance(shellType);
        dynamic bin = shell.Namespace(10); // CSIDL_BITBUCKET: the Recycle Bin
        dynamic items = bin.Items();
        int restored = 0;
        for (int i = 0; i < items.Count; i++)
        {
            dynamic item = items.Item(i);
            string original = System.IO.Path.Combine((string)bin.GetDetailsOf(item, 1), (string)item.Name); // column 1: original location
            if (!wanted.Contains(original)) continue;
            item.InvokeVerb("Restore");
            restored++;
        }
        return restored;
    }

    /// Move to the Recycle Bin (undoable by the user from the Recycle Bin).
    public static bool Recycle(IntPtr owner, IReadOnlyList<string> paths)
    {
        var op = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = FO_DELETE,
            pFrom = DoubleNull(paths),
            fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION),
        };
        return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted;
    }
}
