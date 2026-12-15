using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Input;

namespace FileExpImproved;

/// Keyboard shortcuts the user can change. The defaults are listed here; changes are saved in AppData
/// and apply at once. Esc and the Q key (action wheel) are fixed and not in this list.
internal static class Hotkeys
{
    public sealed record Info(string Id, string Label, Key Key, ModifierKeys Mods);

    public static readonly Info[] All =
    {
        new("help", "Keyboard shortcuts (this window)", Key.F1, ModifierKeys.None),
        new("refresh", "Refresh", Key.F5, ModifierKeys.None),
        new("rename", "Rename", Key.F2, ModifierKeys.None),
        new("delete", "Move to Recycle Bin", Key.Delete, ModifierKeys.None),
        new("up", "Up one folder", Key.Back, ModifierKeys.None),
        new("back", "Back", Key.Left, ModifierKeys.Alt),
        new("forward", "Forward", Key.Right, ModifierKeys.Alt),
        new("address", "Edit the address", Key.L, ModifierKeys.Control),
        new("search", "Search this folder", Key.F, ModifierKeys.Control),
        new("copy", "Copy", Key.C, ModifierKeys.Control),
        new("cut", "Cut", Key.X, ModifierKeys.Control),
        new("paste", "Paste", Key.V, ModifierKeys.Control),
        new("undo", "Undo", Key.Z, ModifierKeys.Control),
        new("newfolder", "New folder", Key.N, ModifierKeys.Control | ModifierKeys.Shift),
        new("selectall", "Select all", Key.A, ModifierKeys.Control),
        new("newtab", "New tab", Key.T, ModifierKeys.Control),
        new("closetab", "Close tab", Key.W, ModifierKeys.Control),
        new("nexttab", "Next tab", Key.Tab, ModifierKeys.Control),
        new("prevtab", "Previous tab", Key.Tab, ModifierKeys.Control | ModifierKeys.Shift),
    };

    static Dictionary<string, (Key Key, ModifierKeys Mods)> _current;

    static Dictionary<string, (Key Key, ModifierKeys Mods)> Current
    {
        get
        {
            if (_current != null) return _current;
            _current = All.ToDictionary(a => a.Id, a => (a.Key, a.Mods));
            Load();
            return _current;
        }
    }

    static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileExpImproved", "hotkeys.txt");

    // One line per shortcut: id=Key,Modifiers (for example "rename=F2,None" or "copy=C,Control").
    static void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            foreach (string line in File.ReadAllLines(FilePath))
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string id = line[..eq].Trim();
                var parts = line[(eq + 1)..].Split(',', 2);
                if (parts.Length == 2
                    && _current.ContainsKey(id)
                    && Enum.TryParse(parts[0].Trim(), out Key key)
                    && Enum.TryParse(parts[1].Trim(), out ModifierKeys mods))
                    _current[id] = (key, mods);
            }
        }
        catch (IOException) { }
    }

    static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllLines(FilePath, Current.Select(kv => $"{kv.Key}={kv.Value.Key},{kv.Value.Mods}"));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static (Key Key, ModifierKeys Mods) Get(string id) => Current[id];

    /// The shortcut id bound to this key and modifier set, or null.
    public static string Find(Key key, ModifierKeys mods) =>
        Current.FirstOrDefault(kv => kv.Value.Key == key && kv.Value.Mods == mods).Key;

    public static void Set(string id, Key key, ModifierKeys mods)
    {
        Current[id] = (key, mods);
        Save();
    }

    public static void ResetAll()
    {
        foreach (var a in All) Current[a.Id] = (a.Key, a.Mods);
        Save();
    }

    public static string Label(string id) => All.First(a => a.Id == id).Label;

    /// Readable text such as "Ctrl+Shift+N" or "Backspace".
    public static string Describe(Key key, ModifierKeys mods)
    {
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        parts.Add(key switch { Key.Back => "Backspace", Key.Escape => "Esc", _ => key.ToString() });
        return string.Join("+", parts);
    }

    public static string Describe(string id) => Describe(Get(id).Key, Get(id).Mods);
}
