using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Cleaner.Services;

/// <summary>
/// Self-update from this program's GitHub releases. The new Cleaner.exe is downloaded next to
/// the current one, the running file is renamed (Windows allows that), the new one takes its
/// place and starts. The old copy is deleted on the next start.
/// </summary>
public static class Updater
{
    private const string Api = "https://api.github.com/repos/Kaie267/cleaner/releases/latest";
    private static readonly HttpClient Http = CreateClient();

    public sealed record Info(string Current, string? Latest, bool Available, string? Notes, long Size);

    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Cleaner-Updater/1.0");
        return h;
    }

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

    public static string CurrentText => $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    private static string? _url;
    private static long _size;

    public static async Task<Info> CheckAsync()
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(Api));
            var root = doc.RootElement;
            var tag = (root.GetProperty("tag_name").GetString() ?? "").TrimStart('v', 'V');
            string? url = null; long size = 0;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                if (!string.Equals(a.GetProperty("name").GetString(), "Cleaner.exe", StringComparison.OrdinalIgnoreCase)) continue;
                url = a.GetProperty("browser_download_url").GetString();
                size = a.GetProperty("size").GetInt64();
            }
            // Only accept downloads from this repository on GitHub.
            if (url == null || !url.StartsWith("https://github.com/Kaie267/cleaner/releases/download/", StringComparison.OrdinalIgnoreCase))
                return new Info(CurrentText, tag, false, null, 0);
            bool newer = Version.TryParse(tag, out var latest) &&
                         new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build)) >
                         new Version(CurrentVersion.Major, CurrentVersion.Minor, Math.Max(0, CurrentVersion.Build));
            _url = url; _size = size;
            var notes = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            return new Info(CurrentText, tag, newer, notes, size);
        }
        catch
        {
            return new Info(CurrentText, null, false, null, 0); // offline: just skip
        }
    }

    public static async Task<(bool ok, string message)> InstallAsync(Action<int> progress, CancellationToken ct)
    {
        if (_url == null) { var i = await CheckAsync(); if (!i.Available) return (false, "Masz najnowszą wersję."); }
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return (false, "Nie znaleziono pliku programu.");
        var dir = Path.GetDirectoryName(exe)!;
        var newPath = Path.Combine(dir, "Cleaner.new.exe");
        var oldPath = Path.Combine(dir, "Cleaner.old.exe");

        try
        {
            using (var resp = await Http.GetAsync(_url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? _size;
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(newPath);
                var buf = new byte[1 << 16];
                long done = 0; int last = -1, n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    if (total > 0) { var p = (int)(done * 100 / total); if (p != last) { last = p; progress(p); } }
                }
            }
            if (_size > 0 && new FileInfo(newPath).Length != _size)
            {
                File.Delete(newPath);
                return (false, "Pobieranie przerwało się. Spróbuj jeszcze raz.");
            }
            // Must be a Windows program (starts with "MZ").
            using (var f = File.OpenRead(newPath))
                if (f.ReadByte() != 'M' || f.ReadByte() != 'Z') { f.Close(); File.Delete(newPath); return (false, "Pobrany plik jest uszkodzony."); }

            if (File.Exists(oldPath)) File.Delete(oldPath);
            File.Move(exe, oldPath);          // the running file can be renamed
            File.Move(newPath, exe);
        }
        catch (Exception ex)
        {
            try { if (!File.Exists(exe) && File.Exists(oldPath)) File.Move(oldPath, exe); } catch { }
            try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }
            SettingsStore.Log("Aktualizacja programu: błąd " + ex.Message);
            return (false, "Aktualizacja nie powiodła się: " + ex.Message);
        }

        SettingsStore.Log("Aktualizacja programu: zainstalowano nową wersję, restart");
        Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = true, WorkingDirectory = dir });
        _ = Task.Run(async () => { await Task.Delay(400); Environment.Exit(0); });
        return (true, "Uruchamiam nową wersję…");
    }

    /// <summary>Removes the previous copy left after an update.</summary>
    public static void CleanupOld()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            var old = Path.Combine(Path.GetDirectoryName(exe)!, "Cleaner.old.exe");
            for (int i = 0; i < 10 && File.Exists(old); i++)
            {
                try { File.Delete(old); } catch { Thread.Sleep(500); }
            }
        }
        catch { }
    }
}
