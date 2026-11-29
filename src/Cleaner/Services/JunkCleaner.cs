using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Win32;

namespace Cleaner.Services;

/// <summary>
/// Junk categories. Every target is a folder of disposable cache/temp data that Windows or the
/// owning program rebuilds on its own. Files in use are skipped, links are never followed,
/// and age limits keep anything that might still be needed.
/// </summary>
public static class JunkCleaner
{
    public sealed record Target(string Root, string Pattern = "*", bool Recursive = true, int MinAgeDays = 0, bool PruneDirs = true);

    public sealed class Category
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Note { get; init; }
        public bool DefaultOn { get; init; } = true;
        public bool IsRecycleBin { get; init; }
        public Func<IEnumerable<Target>> Targets { get; init; } = () => Array.Empty<Target>();
    }

    public sealed record ScanItem(string Id, string Name, string Note, long Bytes, int Files, bool On);
    public sealed record CleanResult(long Freed, int Deleted, int Skipped);

    public static readonly IReadOnlyList<Category> Categories = new List<Category>
    {
        new()
        {
            Id = "winupdate", Name = "Pobrane aktualizacje Windows",
            Note = "pliki instalacyjne starsze niż 30 dni, już zainstalowane",
            Targets = () => new[] { new Target(Path.Combine(SafeFs.WindowsDir, "SoftwareDistribution", "Download"), MinAgeDays: 30) },
        },
        new()
        {
            Id = "temp", Name = "Pliki tymczasowe",
            Note = "Windows i programy · tylko starsze niż 1 dzień",
            Targets = () => new[]
            {
                new Target(Path.GetTempPath(), MinAgeDays: 1),
                new Target(Path.Combine(SafeFs.WindowsDir, "Temp"), MinAgeDays: 1),
            },
        },
        new()
        {
            Id = "browsers", Name = "Pamięć podręczna przeglądarek",
            Note = "Chrome, Edge, Brave, Opera, Firefox · hasła, historia i logowania zostają",
            Targets = BrowserTargets,
        },
        new()
        {
            Id = "steam", Name = "Steam: logi i pamięć podręczna",
            Note = "gry, zapisy i pobierane aktualizacje zostają",
            Targets = SteamTargets,
        },
        new()
        {
            Id = "shaders", Name = "Cache shaderów karty graficznej",
            Note = "odbuduje się sam · pierwsze uruchomienie gry może chwilę przycinać",
            DefaultOn = false,
            Targets = () => new[]
            {
                new Target(Path.Combine(SafeFs.LocalAppData, "NVIDIA", "DXCache")),
                new Target(Path.Combine(SafeFs.LocalAppData, "NVIDIA", "GLCache")),
                new Target(Path.Combine(SafeFs.LocalAppData, "AMD", "DxCache")),
                new Target(Path.Combine(SafeFs.LocalAppData, "AMD", "DxcCache")),
                new Target(Path.Combine(SafeFs.LocalAppData, "AMD", "GLCache")),
                new Target(Path.Combine(SafeFs.LocalAppData, "D3DSCache")),
            },
        },
        new()
        {
            Id = "dumps", Name = "Zrzuty awarii i raporty błędów",
            Note = "raporty, które Windows już wysłał albo których nie potrzebuje",
            Targets = () => new[]
            {
                new Target(Path.Combine(SafeFs.WindowsDir, "Minidump")),
                new Target(Path.Combine(SafeFs.WindowsDir, "LiveKernelReports"), "*.dmp"),
                new Target(SafeFs.WindowsDir, "MEMORY.DMP", Recursive: false, PruneDirs: false),
                new Target(Path.Combine(SafeFs.LocalAppData, "CrashDumps")),
                new Target(Path.Combine(SafeFs.ProgramData, "Microsoft", "Windows", "WER", "ReportArchive")),
                new Target(Path.Combine(SafeFs.ProgramData, "Microsoft", "Windows", "WER", "ReportQueue")),
            },
        },
        new()
        {
            Id = "thumbs", Name = "Miniatury zdjęć",
            Note = "Eksplorator utworzy je od nowa",
            Targets = () => new[]
            {
                new Target(Path.Combine(SafeFs.LocalAppData, "Microsoft", "Windows", "Explorer"), "thumbcache_*.db", Recursive: false, PruneDirs: false),
            },
        },
        new()
        {
            Id = "recycle", Name = "Kosz", Note = "domyślnie wyłączone · sprawdź Kosz, zanim go opróżnisz",
            DefaultOn = false, IsRecycleBin = true,
        },
    };

    private static IEnumerable<Target> BrowserTargets()
    {
        var local = SafeFs.LocalAppData;
        var chromium = new[]
        {
            Path.Combine(local, "Google", "Chrome", "User Data"),
            Path.Combine(local, "Microsoft", "Edge", "User Data"),
            Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"),
            Path.Combine(local, "Vivaldi", "User Data"),
        };
        foreach (var userData in chromium)
        {
            if (!Directory.Exists(userData)) continue;
            IEnumerable<string> profiles;
            try
            {
                profiles = Directory.GetDirectories(userData)
                    .Where(d => { var n = Path.GetFileName(d); return n == "Default" || n.StartsWith("Profile ", StringComparison.Ordinal); });
            }
            catch { continue; }
            foreach (var p in profiles)
            {
                yield return new Target(Path.Combine(p, "Cache"));
                yield return new Target(Path.Combine(p, "Code Cache"));
                yield return new Target(Path.Combine(p, "GPUCache"));
            }
        }
        // Opera keeps its cache in Local\Opera Software\<channel>\Cache
        var opera = Path.Combine(local, "Opera Software");
        if (Directory.Exists(opera))
        {
            string[] chans;
            try { chans = Directory.GetDirectories(opera); } catch { chans = Array.Empty<string>(); }
            foreach (var c in chans) yield return new Target(Path.Combine(c, "Cache"));
        }
        var ff = Path.Combine(local, "Mozilla", "Firefox", "Profiles");
        if (Directory.Exists(ff))
        {
            string[] profs;
            try { profs = Directory.GetDirectories(ff); } catch { profs = Array.Empty<string>(); }
            foreach (var p in profs) yield return new Target(Path.Combine(p, "cache2"));
        }
    }

    private static IEnumerable<Target> SteamTargets()
    {
        string? steam = null;
        try { steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string; } catch { }
        if (string.IsNullOrWhiteSpace(steam)) yield break;
        steam = steam.Replace('/', '\\');
        yield return new Target(Path.Combine(steam, "logs"));
        yield return new Target(Path.Combine(steam, "dumps"));
        yield return new Target(Path.Combine(steam, "appcache", "httpcache"));
        yield return new Target(Path.Combine(steam, "config", "htmlcache", "Cache"));
        yield return new Target(Path.Combine(steam, "config", "htmlcache", "Code Cache"));
        yield return new Target(Path.Combine(steam, "config", "htmlcache", "GPUCache"));
    }

    /// <summary>A target must be a full, specific path (never a drive root or a relative path).</summary>
    private static bool SafeRoot(string root)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) return false;
            var full = Path.GetFullPath(root).TrimEnd('\\');
            return full.Length > 3 && !full.Equals(Path.GetPathRoot(full)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static IEnumerable<FileInfo> Eligible(Target t, CancellationToken ct)
    {
        if (!SafeRoot(t.Root)) yield break;
        var cutoff = DateTime.Now.AddDays(-t.MinAgeDays);
        foreach (var f in SafeFs.Files(t.Root, t.Pattern, t.Recursive, ct))
        {
            if (t.MinAgeDays > 0)
            {
                DateTime last;
                try { last = f.LastWriteTime > f.CreationTime ? f.LastWriteTime : f.CreationTime; }
                catch { continue; }
                if (last > cutoff) continue;
            }
            yield return f;
        }
    }

    public static IReadOnlyList<string> EnabledIds()
    {
        var saved = SettingsStore.Load().CleanCategories;
        return saved ?? Categories.Where(c => c.DefaultOn).Select(c => c.Id).ToList();
    }

    public static List<ScanItem> Scan(CancellationToken ct = default)
    {
        var enabled = EnabledIds();
        var list = new List<ScanItem>();
        foreach (var c in Categories)
        {
            long bytes = 0; int files = 0;
            if (c.IsRecycleBin)
            {
                var info = new Native.SHQUERYRBINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.SHQUERYRBINFO>() };
                try
                {
                    if (Native.SHQueryRecycleBin(null, ref info) == 0) { bytes = info.i64Size; files = (int)Math.Min(int.MaxValue, info.i64NumItems); }
                }
                catch { }
            }
            else
            {
                foreach (var t in c.Targets())
                    foreach (var f in Eligible(t, ct))
                    {
                        try { bytes += f.Length; files++; } catch { }
                    }
            }
            list.Add(new ScanItem(c.Id, c.Name, c.Note, bytes, files, enabled.Contains(c.Id)));
        }
        return list;
    }

    public static CleanResult Clean(IEnumerable<string> ids, CancellationToken ct = default)
    {
        var set = new HashSet<string>(ids);
        long freed = 0; int deleted = 0, skipped = 0;
        foreach (var c in Categories.Where(c => set.Contains(c.Id)))
        {
            if (c.IsRecycleBin)
            {
                var info = new Native.SHQUERYRBINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.SHQUERYRBINFO>() };
                try
                {
                    Native.SHQueryRecycleBin(null, ref info);
                    if (info.i64NumItems > 0 &&
                        Native.SHEmptyRecycleBin(IntPtr.Zero, null, Native.SHERB_NOCONFIRMATION | Native.SHERB_NOPROGRESSUI | Native.SHERB_NOSOUND) == 0)
                    {
                        freed += info.i64Size; deleted += (int)Math.Min(int.MaxValue, info.i64NumItems);
                    }
                }
                catch { }
                continue;
            }
            foreach (var t in c.Targets())
            {
                foreach (var f in Eligible(t, ct).ToList())
                {
                    long len;
                    try { len = f.Length; } catch { len = 0; }
                    if (SafeFs.TryDelete(f)) { freed += len; deleted++; }
                    else skipped++;
                }
                if (t.PruneDirs && SafeRoot(t.Root)) SafeFs.RemoveEmptyDirs(t.Root, Math.Max(1, t.MinAgeDays));
            }
        }
        SettingsStore.Update(s => { s.LastClean = DateTime.Now; s.LastCleanBytes = freed; });
        SettingsStore.Log($"Czyszczenie: {string.Join(",", set)} → zwolniono {freed} B, usunięto {deleted}, pominięto {skipped} (w użyciu)");
        return new CleanResult(freed, deleted, skipped);
    }
}
