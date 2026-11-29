using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Cleaner.Services;

/// <summary>
/// Old installers and archives in the Downloads folder. Nothing is removed without the user
/// ticking it, and files only go to the Recycle Bin.
/// </summary>
public static class OldDownloads
{
    public sealed record Item(string Path, string Name, string Ext, long Size, string Date, int Days);
    public sealed record Result(int Moved, long Bytes, int Skipped);

    private const int MinDays = 30;
    private static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase)
        { ".exe", ".msi", ".msix", ".zip", ".7z", ".rar" };

    public static string Folder
    {
        get
        {
            // Respect a moved Downloads folder (Properties → Location in Explorer).
            try
            {
                var v = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
                    "{374DE290-123F-4565-9164-39C4925E467B}", null) as string;
                if (!string.IsNullOrWhiteSpace(v))
                {
                    var path = Environment.ExpandEnvironmentVariables(v);
                    if (Path.IsPathFullyQualified(path) && Directory.Exists(path) && path.TrimEnd('\\').Length > 3) return path;
                }
            }
            catch { }
            return Path.Combine(SafeFs.UserProfile, "Downloads");
        }
    }

    private static DateTime Age(FileInfo f)
    {
        // The newer of "created" and "modified" = when it landed in Downloads.
        try { return f.CreationTime > f.LastWriteTime ? f.CreationTime : f.LastWriteTime; }
        catch { return DateTime.Now; }
    }

    public static List<Item> Scan()
    {
        var cutoff = DateTime.Now.AddDays(-MinDays);
        var list = new List<Item>();
        if (!Directory.Exists(Folder)) return list;
        foreach (var f in SafeFs.Files(Folder))
        {
            if (!Exts.Contains(f.Extension)) continue;
            try
            {
                if ((f.Attributes & (FileAttributes.System | FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000)) != 0) continue;
                var when = Age(f);
                if (when > cutoff) continue;
                list.Add(new Item(f.FullName, f.Name, f.Extension.TrimStart('.').ToLowerInvariant(), f.Length,
                    when.ToString("yyyy-MM-dd"), (int)(DateTime.Now - when).TotalDays));
            }
            catch { }
        }
        return list.OrderByDescending(i => i.Size).ToList();
    }

    public static Result Recycle(IEnumerable<string> paths)
    {
        var root = Folder.TrimEnd('\\') + "\\";
        var cutoff = DateTime.Now.AddDays(-MinDays);
        int moved = 0, skipped = 0; long bytes = 0;
        foreach (var p in paths)
        {
            try
            {
                var full = Path.GetFullPath(p);
                var f = new FileInfo(full);
                // Re-check everything right before moving: still in Downloads, still old, still an installer/archive.
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !f.Exists || SafeFs.IsReparse(f)
                    || !Exts.Contains(f.Extension) || Age(f) > cutoff) { skipped++; continue; }
                var len = f.Length;
                if (Native.MoveToRecycleBin(full)) { moved++; bytes += len; } else skipped++;
            }
            catch { skipped++; }
        }
        SettingsStore.Log($"Stare pliki w Pobranych: do Kosza {moved} ({bytes} B), pominięto {skipped}");
        return new Result(moved, bytes, skipped);
    }
}
