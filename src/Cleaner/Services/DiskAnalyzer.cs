using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Cleaner.Services;

/// <summary>Read-only: shows what takes up space. It never deletes anything.</summary>
public static class DiskAnalyzer
{
    public sealed record Drive(string Root, string Label, long Total, long Free, bool System);
    public sealed record Cat(string Name, long Bytes);
    public sealed record Folder(string Path, long Bytes);
    public sealed record Analysis(string Root, long Total, long Free, List<Cat> Categories, List<Folder> Folders, long Scanned);

    public static List<Drive> Drives()
    {
        var sys = Path.GetPathRoot(SafeFs.WindowsDir) ?? "C:\\";
        var list = new List<Drive>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable)) continue;
                var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? (d.DriveType == DriveType.Removable ? "Dysk zewnętrzny" : "Dysk lokalny") : d.VolumeLabel;
                list.Add(new Drive(d.RootDirectory.FullName, label, d.TotalSize, d.AvailableFreeSpace,
                    d.RootDirectory.FullName.Equals(sys, StringComparison.OrdinalIgnoreCase)));
            }
            catch { }
        }
        return list;
    }

    private static readonly Dictionary<string, string> Ext = BuildExt();

    private static Dictionary<string, string> BuildExt()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string cat, params string[] exts) { foreach (var e in exts) d["." + e] = cat; }
        Add("Wideo", "mp4", "mkv", "avi", "mov", "wmv", "webm", "flv", "m4v");
        Add("Zdjęcia", "jpg", "jpeg", "png", "gif", "bmp", "heic", "webp", "raw", "cr2", "nef", "psd", "tif", "tiff");
        Add("Muzyka", "mp3", "flac", "wav", "aac", "ogg", "m4a", "wma");
        Add("Dokumenty", "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "odt", "ods", "csv", "epub");
        Add("Archiwa i instalatory", "zip", "rar", "7z", "iso", "msi", "exe", "tar", "gz", "img");
        Add("Gry i programy", "dll", "pak", "vpk", "bundle", "ggpk", "bin", "dat", "assets", "uasset", "bik", "sys");
        return d;
    }

    public static Analysis Analyze(string root, Action<long, string>? progress, CancellationToken ct)
    {
        var di = new DriveInfo(root);
        var cats = new Dictionary<string, long>();
        var level2 = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long scanned = 0;
        var sw = Stopwatch.StartNew();
        var rootLen = root.TrimEnd('\\').Length + 1;

        foreach (var f in SafeFs.Files(root, "*", true, ct))
        {
            long len;
            try { len = f.Length; } catch { continue; }
            scanned++;
            var cat = Ext.TryGetValue(f.Extension, out var c) ? c : "Inne";
            cats[cat] = cats.GetValueOrDefault(cat) + len;

            var dir = f.DirectoryName ?? root;
            string key;
            if (dir.Length <= rootLen) key = root;
            else
            {
                var rel = dir.Substring(rootLen);
                var parts = rel.Split('\\');
                key = root.TrimEnd('\\') + "\\" + (parts.Length >= 2 ? parts[0] + "\\" + parts[1] : parts[0]);
            }
            level2[key] = level2.GetValueOrDefault(key) + len;

            if (sw.ElapsedMilliseconds > 400)
            {
                progress?.Invoke(scanned, dir);
                sw.Restart();
            }
        }

        return new Analysis(root, di.TotalSize, di.AvailableFreeSpace,
            cats.OrderByDescending(kv => kv.Value).Select(kv => new Cat(kv.Key, kv.Value)).ToList(),
            level2.OrderByDescending(kv => kv.Value).Take(10).Select(kv => new Folder(kv.Key, kv.Value)).ToList(),
            scanned);
    }

    public static void Reveal(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch { }
    }
}
