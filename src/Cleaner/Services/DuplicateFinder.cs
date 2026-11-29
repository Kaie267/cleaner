using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace Cleaner.Services;

/// <summary>
/// Finds identical files (same content, checked with SHA-256) only in the user's own folders.
/// Copies go to the Recycle Bin, so everything can be restored.
/// </summary>
public static class DuplicateFinder
{
    public sealed record DupFile(string Path, long Size, DateTime Modified, bool Keep);
    public sealed record Group(string Name, long Size, List<DupFile> Files);
    public sealed record RecycleResult(int Moved, long Bytes, int Failed);

    private const long MinSize = 1024 * 1024;

    public static List<string> Roots()
    {
        var up = SafeFs.UserProfile;
        return new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(up, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        }.Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static bool IsInsideRoots(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); } catch { return false; }
        return Roots().Any(r => full.StartsWith(r.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }

    public static List<Group> Scan(Action<int, string>? progress, CancellationToken ct)
    {
        var bySize = new Dictionary<long, List<FileInfo>>();
        int seen = 0;
        foreach (var root in Roots())
            foreach (var f in SafeFs.Files(root, "*", true, ct))
            {
                long len;
                try { len = f.Length; } catch { continue; }
                if (len < MinSize) continue;
                // skip system files and cloud-only placeholders (reading them would download them)
                if ((f.Attributes & (FileAttributes.System | FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000)) != 0) continue;
                if (!bySize.TryGetValue(len, out var l)) bySize[len] = l = new List<FileInfo>();
                l.Add(f);
                if (++seen % 200 == 0) progress?.Invoke(seen, f.DirectoryName ?? "");
            }

        var groups = new List<Group>();
        foreach (var (size, files) in bySize.Where(kv => kv.Value.Count > 1))
        {
            ct.ThrowIfCancellationRequested();
            var byPartial = files.GroupBy(f => Hash(f.FullName, 1024 * 1024)).Where(g => g.Key != null && g.Count() > 1);
            foreach (var pg in byPartial)
            {
                var byFull = size <= 1024 * 1024 ? new[] { pg.ToList() }.AsEnumerable()
                    : pg.GroupBy(f => Hash(f.FullName, long.MaxValue)).Where(g => g.Key != null && g.Count() > 1).Select(g => g.ToList());
                foreach (var same in byFull)
                {
                    if (same.Count < 2) continue;
                    // Keep the oldest copy (the one most likely to be "the original").
                    var ordered = same.OrderBy(f => SafeTime(f)).ThenBy(f => f.FullName.Length).ToList();
                    var list = ordered.Select((f, i) => new DupFile(f.FullName, size, SafeTime(f), i == 0)).ToList();
                    groups.Add(new Group(ordered[0].Name, size, list));
                }
            }
        }
        return groups.OrderByDescending(g => g.Size * (g.Files.Count - 1)).ToList();
    }

    private static DateTime SafeTime(FileInfo f) { try { return f.LastWriteTime; } catch { return DateTime.MaxValue; } }

    private static string? Hash(string path, long maxBytes)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
            using var sha = SHA256.Create();
            if (maxBytes == long.MaxValue) return Convert.ToHexString(sha.ComputeHash(fs));
            var buf = new byte[(int)Math.Min(maxBytes, fs.Length)];
            int read = 0, n;
            while (read < buf.Length && (n = fs.Read(buf, read, buf.Length - read)) > 0) read += n;
            return Convert.ToHexString(sha.ComputeHash(buf, 0, read));
        }
        catch { return null; }
    }

    /// <summary>
    /// Moves copies to the Recycle Bin. Each copy is re-checked against the kept original right
    /// before it's moved: it must still exist, sit in the user's folders, and have identical content.
    /// </summary>
    public static RecycleResult Recycle(IEnumerable<(string copy, string original)> pairs)
    {
        int moved = 0, failed = 0; long bytes = 0;
        foreach (var (copy, original) in pairs)
        {
            try
            {
                if (string.Equals(Path.GetFullPath(copy), Path.GetFullPath(original), StringComparison.OrdinalIgnoreCase)) { failed++; continue; }
                if (!IsInsideRoots(copy) || !File.Exists(copy) || !File.Exists(original)) { failed++; continue; }
                var len = new FileInfo(copy).Length;
                if (len != new FileInfo(original).Length || Hash(copy, long.MaxValue) != Hash(original, long.MaxValue)) { failed++; continue; }
                if (Native.MoveToRecycleBin(copy)) { moved++; bytes += len; }
                else failed++;
            }
            catch { failed++; }
        }
        SettingsStore.Log($"Duplikaty: do Kosza {moved} plików ({bytes} B), pominięto {failed}");
        return new RecycleResult(moved, bytes, failed);
    }
}
