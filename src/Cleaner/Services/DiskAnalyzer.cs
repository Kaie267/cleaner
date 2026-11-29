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
    public sealed record Analysis(string Root, long Total, long Free, List<Cat> Categories, List<Folder> Folders, long Scanned, TNode? Tree);

    /// <summary>One tile of the space map. Kind: dir, file, rest (other files in the folder), more (small items merged).</summary>
    public sealed record TNode(string Name, string Path, long Bytes, long Files, string Kind, List<TNode>? Kids);

    // Full folder tree of the last analysis, kept in memory so drilling down needs no new scan.
    private sealed class Node
    {
        public string Name = "";
        public long Own, OwnFiles, Bytes, Files;
        public Dictionary<string, Node>? Kids;
        public List<(string Name, long Len)>? Big;
    }

    private const int BigPerFolder = 5;
    private const long BigMin = 1L << 20; // only files from 1 MB get their own tile
    private static readonly object TreeLock = new();
    private static Node? _tree;
    private static string? _treeRoot;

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
        var top = new Node { Name = root };
        string? lastDir = null;
        Node lastNode = top;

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

            if (!string.Equals(dir, lastDir, StringComparison.Ordinal))
            {
                lastDir = dir;
                lastNode = Resolve(top, dir, rootLen);
            }
            lastNode.Own += len;
            lastNode.OwnFiles++;
            if (len >= BigMin) AddBig(lastNode, f.Name, len);

            if (sw.ElapsedMilliseconds > 400)
            {
                progress?.Invoke(scanned, dir);
                sw.Restart();
            }
        }

        Sum(top);
        lock (TreeLock) { _tree = top; _treeRoot = root; }

        return new Analysis(root, di.TotalSize, di.AvailableFreeSpace,
            cats.OrderByDescending(kv => kv.Value).Select(kv => new Cat(kv.Key, kv.Value)).ToList(),
            level2.OrderByDescending(kv => kv.Value).Take(10).Select(kv => new Folder(kv.Key, kv.Value)).ToList(),
            scanned,
            Export(top, root, 2));
    }

    private static Node Resolve(Node top, string dir, int rootLen)
    {
        if (dir.Length <= rootLen) return top;
        var node = top;
        foreach (var part in dir.Substring(rootLen).Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            node.Kids ??= new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            if (!node.Kids.TryGetValue(part, out var next))
            {
                next = new Node { Name = part };
                node.Kids[part] = next;
            }
            node = next;
        }
        return node;
    }

    private static void AddBig(Node n, string name, long len)
    {
        n.Big ??= new List<(string, long)>(BigPerFolder);
        if (n.Big.Count < BigPerFolder) { n.Big.Add((name, len)); return; }
        int min = 0;
        for (int i = 1; i < n.Big.Count; i++) if (n.Big[i].Len < n.Big[min].Len) min = i;
        if (len > n.Big[min].Len) n.Big[min] = (name, len);
    }

    private static void Sum(Node n)
    {
        n.Bytes = n.Own;
        n.Files = n.OwnFiles;
        if (n.Kids == null) return;
        foreach (var k in n.Kids.Values)
        {
            Sum(k);
            n.Bytes += k.Bytes;
            n.Files += k.Files;
        }
    }

    /// <summary>The map for one folder of the last analysis (two levels deep).</summary>
    public static TNode Tree(string path)
    {
        lock (TreeLock)
        {
            if (_tree == null || _treeRoot == null) throw new InvalidOperationException("Najpierw przeanalizuj dysk.");
            var rootT = _treeRoot.TrimEnd('\\');
            var p = (path ?? "").TrimEnd('\\');
            if (!p.StartsWith(rootT, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Ten folder nie należy do analizowanego dysku.");
            var node = _tree;
            var rel = p.Length > rootT.Length ? p.Substring(rootT.Length + 1) : "";
            foreach (var part in rel.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (node.Kids == null || !node.Kids.TryGetValue(part, out var next))
                    throw new InvalidOperationException("Nie ma tego folderu w wynikach. Przeanalizuj dysk ponownie.");
                node = next;
            }
            return Export(node, rel.Length == 0 ? _treeRoot : p, 2);
        }
    }

    private static string OtherFiles(long c)
    {
        if (c == 1) return "1 inny plik";
        long t = c % 10, h = c % 100;
        return t >= 2 && t <= 4 && (h < 12 || h > 14) ? $"{c} inne pliki" : $"{c} innych plików";
    }

    private static string Join(string dir, string name) => dir.TrimEnd('\\') + "\\" + name;

    private static TNode Export(Node n, string path, int depth)
    {
        List<TNode>? kids = null;
        if (depth > 0)
        {
            int limit = depth >= 2 ? 40 : 16;
            var items = new List<(Node? Dir, TNode? Leaf, long Bytes)>();
            if (n.Kids != null)
                foreach (var k in n.Kids.Values)
                    if (k.Bytes > 0) items.Add((k, null, k.Bytes));
            long bigSum = 0; int bigCount = 0;
            if (n.Big != null)
                foreach (var b in n.Big)
                {
                    items.Add((null, new TNode(b.Name, Join(path, b.Name), b.Len, 1, "file", null), b.Len));
                    bigSum += b.Len; bigCount++;
                }
            var restBytes = n.Own - bigSum;
            var restCount = n.OwnFiles - bigCount;
            if (restBytes > 0 && restCount > 0)
                items.Add((null, new TNode(OtherFiles(restCount), path, restBytes, restCount, "rest", null), restBytes));

            items.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            kids = new List<TNode>();
            long moreBytes = 0, moreFiles = 0; int moreCount = 0;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (i < limit)
                    kids.Add(it.Dir != null ? Export(it.Dir, Join(path, it.Dir.Name), depth - 1) : it.Leaf!);
                else
                {
                    moreBytes += it.Bytes; moreCount++;
                    moreFiles += it.Dir != null ? it.Dir.Files : it.Leaf!.Files;
                }
            }
            if (moreCount > 0)
                kids.Add(new TNode($"{moreCount} mniejszych", path, moreBytes, moreFiles, "more", null));
        }
        var name = ReferenceEquals(n, _tree) ? path : n.Name;
        return new TNode(name, path, n.Bytes, n.Files, "dir", kids);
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
