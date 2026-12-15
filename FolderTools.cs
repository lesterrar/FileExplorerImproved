using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace FileExpImproved;

/// Finds files with identical content (size first, then SHA-256), and compares two folders. Runs on a worker thread.
internal static class FolderTools
{
    /// Groups of identical files under root (sub-folders included). Each group has two or more paths; the first is the one kept.
    public static List<List<string>> FindDuplicates(string root, IProgress<int> progress, CancellationToken ct)
    {
        var bySize = AllFiles(root, ct)
            .Select(f => new FileInfo(f))
            .Where(fi => fi.Length > 0)
            .GroupBy(fi => fi.Length)
            .Where(g => g.Count() > 1);

        var groups = new List<List<string>>();
        int hashed = 0;
        foreach (var sizeGroup in bySize)
        {
            var byHash = new Dictionary<string, List<string>>();
            foreach (var fi in sizeGroup)
            {
                ct.ThrowIfCancellationRequested();
                string hash;
                try
                {
                    using var fs = File.OpenRead(fi.FullName);
                    hash = Convert.ToHexString(SHA256.HashData(fs));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (!byHash.TryGetValue(hash, out var list)) byHash[hash] = list = new List<string>();
                list.Add(fi.FullName);
                progress?.Report(++hashed);
            }
            groups.AddRange(byHash.Values.Where(l => l.Count > 1));
        }
        return groups;
    }

    /// Total bytes of every file under a folder. Returns -1 when cancelled.
    public static long FolderSize(string root, CancellationToken ct)
    {
        try
        {
            long total = 0;
            foreach (var f in AllFiles(root, ct))
            {
                ct.ThrowIfCancellationRequested();
                try { total += new FileInfo(f).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return total;
        }
        catch (OperationCanceledException) { return -1; }
    }

    /// Compares the top level of two folders by name. Returns a plain-text report.
    public static string Compare(string a, string b)
    {
        var left = Entries(a);
        var right = Entries(b);
        var both = left.Keys.Intersect(right.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var onlyLeft = left.Keys.Except(right.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var onlyRight = right.Keys.Except(left.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Left:  {a}");
        sb.AppendLine($"Right: {b}");
        sb.AppendLine();
        sb.AppendLine($"Only in left ({onlyLeft.Count}):");
        foreach (var n in onlyLeft) sb.AppendLine("  " + n);
        sb.AppendLine();
        sb.AppendLine($"Only in right ({onlyRight.Count}):");
        foreach (var n in onlyRight) sb.AppendLine("  " + n);
        sb.AppendLine();
        var differ = new List<string>();
        var same = new List<string>();
        foreach (var n in both)
        {
            var l = left[n];
            var r = right[n];
            // Folders count as the same when both are folders; files must match in size and time.
            bool equal = l.IsDir == r.IsDir && (l.IsDir || (l.Size == r.Size && l.Modified == r.Modified));
            (equal ? same : differ).Add(n);
        }
        sb.AppendLine($"In both and different ({differ.Count}):");
        foreach (var n in differ) sb.AppendLine($"  {n}  (left {Describe(left[n])}, right {Describe(right[n])})");
        sb.AppendLine();
        sb.AppendLine($"In both and the same ({same.Count}):");
        foreach (var n in same) sb.AppendLine("  " + n);
        return sb.ToString();
    }

    static string Describe(Entry e) => e.IsDir ? "folder" : $"{Format.Size(e.Size)}, {e.Modified:g}";

    sealed record Entry(bool IsDir, long Size, DateTime Modified);

    static Dictionary<string, Entry> Entries(string folder)
    {
        var map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Native.Enumerate(folder))
        {
            bool isDir = (e.Attributes & Native.FILE_ATTRIBUTE_DIRECTORY) != 0;
            map[e.Name] = new Entry(isDir, e.Size, e.Modified);
        }
        return map;
    }

    // Every file under root. Skips folders that can't be read and reparse points (junctions), so links can't loop.
    static IEnumerable<string> AllFiles(string root, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            string[] files, subs;
            try
            {
                files = Directory.GetFiles(dir);
                subs = Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var f in files) yield return f;
            foreach (var s in subs)
            {
                if ((new DirectoryInfo(s).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                stack.Push(s);
            }
        }
    }
}
