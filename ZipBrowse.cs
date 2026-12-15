using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace FileExpImproved;

/// Read-only browsing of a .zip as a folder. A location inside an archive is written as
/// "C:\folder\archive.zip|inner\folder". '|' cannot appear in a Windows file name, so the two parts never clash.
internal static class ZipBrowse
{
    const char Sep = '|';

    public static bool IsZipPath(string path) => path.IndexOf(Sep) >= 0;

    /// The archive file and the folder inside it ("" for the top of the archive).
    public static (string Archive, string Inner) Split(string path)
    {
        int i = path.IndexOf(Sep);
        return (path[..i], path[(i + 1)..].Trim('\\'));
    }

    public static string Join(string archive, string inner) => archive + Sep + inner.Trim('\\');

    /// Lists the items directly inside the given folder of the archive.
    public static List<FileItem> List(string path, bool showHidden)
    {
        var (archive, inner) = Split(path);
        string prefix = inner.Length == 0 ? "" : inner + "\\";
        var items = new List<FileItem>();
        var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName.Replace('/', '\\');
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || name.Length == prefix.Length) continue;
            string rest = name[prefix.Length..];
            int slash = rest.IndexOf('\\');
            if (slash >= 0)
            {
                // An item deeper down: show its top folder once.
                string folder = rest[..slash];
                if (!seenFolders.Add(folder)) continue;
                if (!showHidden && folder.StartsWith('.')) continue;
                items.Add(new FileItem
                {
                    Name = folder, IsDir = true, FullPath = Join(archive, prefix + folder),
                    TypeName = "File folder",
                });
                continue;
            }
            if (name.EndsWith('\\')) continue; // an empty folder entry, already shown by its parent
            if (!showHidden && rest.StartsWith('.')) continue;
            var (icon, type) = IconCache.Get(rest, false);
            items.Add(new FileItem
            {
                Name = rest, IsDir = false, FullPath = Join(archive, name), Size = entry.Length,
                Modified = entry.LastWriteTime.DateTime, TypeName = type,
            });
            items[^1].Icon = icon;
        }
        return items;
    }

    /// Extracts one file from the archive into a temporary folder, so that it can be opened.
    public static string Extract(string path)
    {
        var (archive, inner) = Split(path);
        using var zip = ZipFile.OpenRead(archive);
        var entry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('/', '\\').Equals(inner, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("That file is not in the archive.", inner);
        string dir = Path.Combine(Path.GetTempPath(), "FileExpImproved", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, Path.GetFileName(inner));
        entry.ExtractToFile(target);
        return target;
    }
}
