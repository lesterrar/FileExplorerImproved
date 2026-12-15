using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;

namespace FileExpImproved;

/// Zip and unzip for local files and folders, using the .NET zip support that ships with the runtime.
internal static class Archive
{
    /// Zips the given files and folders into one new .zip in outDir and returns its path. Never overwrites.
    /// progress receives the number of files added so far; cancelling stops at the next file and removes the partial zip.
    public static string Zip(IReadOnlyList<string> paths, string outDir, IProgress<int> progress = null, CancellationToken ct = default)
    {
        if (paths.Count == 0) throw new ArgumentException("Nothing to zip.");
        string stem = paths.Count == 1 ? NameOf(paths[0]) : "Archive";
        string zipPath = Converter.Unique(outDir, stem + ".zip");
        try
        {
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            var counter = new Counter { Progress = progress, Token = ct };
            // One folder: its contents go in at the top, so unzipping gives back that folder without a second copy of it.
            if (paths.Count == 1 && Directory.Exists(paths[0])) AddContents(zip, paths[0], "", counter);
            else
            {
                foreach (string p in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Directory.Exists(p)) AddFolder(zip, p, NameOf(p), counter);
                    else if (File.Exists(p)) { zip.CreateEntryFromFile(p, Path.GetFileName(p), CompressionLevel.Optimal); counter.Add(); }
                }
            }
        }
        catch
        {
            File.Delete(zipPath); // do not leave a half-written archive behind
            throw;
        }
        return zipPath;
    }

    /// Extracts a .zip into a new folder beside it (named after the archive) and returns that folder.
    /// Entries that would land outside that folder are refused.
    public static string Unzip(string zipPath, string outDir, IProgress<int> progress = null, CancellationToken ct = default)
    {
        string stem = Path.GetFileNameWithoutExtension(zipPath);
        string dest = Path.Combine(outDir, stem);
        for (int n = 2; Directory.Exists(dest) || File.Exists(dest); n++)
            dest = Path.Combine(outDir, $"{stem} ({n})");
        Directory.CreateDirectory(dest);
        string root = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            int n = 0;
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string target = Path.GetFullPath(Path.Combine(dest, entry.FullName));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Unsafe path in the archive: {entry.FullName}");
                if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: false);
                progress?.Report(++n);
            }
        }
        catch
        {
            Directory.Delete(dest, recursive: true); // remove the partly extracted folder, which we created
            throw;
        }
        return dest;
    }

    static string NameOf(string path)
    {
        string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (name.Length == 0) throw new ArgumentException("A drive root can't be zipped. Select a folder inside it.");
        return name;
    }

    // Adds a folder under its own name, followed by everything inside it. Entry names use '/'.
    static void AddFolder(ZipArchive zip, string folder, string entryName, Counter counter)
    {
        zip.CreateEntry(entryName + "/");
        AddContents(zip, folder, entryName + "/", counter);
    }

    // Adds every file and sub-folder of folder under the entry prefix (which is "" or ends with '/').
    static void AddContents(ZipArchive zip, string folder, string prefix, Counter counter)
    {
        foreach (string file in Directory.GetFiles(folder))
        {
            counter.Token.ThrowIfCancellationRequested();
            zip.CreateEntryFromFile(file, prefix + Path.GetFileName(file), CompressionLevel.Optimal);
            counter.Add();
        }
        foreach (string sub in Directory.GetDirectories(folder))
            AddFolder(zip, sub, prefix + Path.GetFileName(sub), counter);
    }

    // Counts files added and reports progress; carries the cancellation token down the recursion.
    sealed class Counter
    {
        public IProgress<int> Progress;
        public CancellationToken Token;
        int _n;
        public void Add() => Progress?.Report(++_n);
    }
}
