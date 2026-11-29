using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Cleaner.Services;

/// <summary>
/// Background apps. Closing is always polite (the same as clicking the X), so the app can
/// save its work. Nothing is force-killed and Windows' own processes are never listed.
/// </summary>
public static class ProcessManager
{
    public sealed record AppProc(string Name, string Title, int Count, long RamBytes, double Cpu, bool HasWindow);

    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression", "smss", "csrss", "wininit", "winlogon", "services",
        "lsass", "svchost", "dwm", "explorer", "fontdrvhost", "sihost", "taskhostw", "ctfmon", "RuntimeBroker",
        "SearchHost", "SearchIndexer", "SearchApp", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost",
        "SecurityHealthSystray", "SecurityHealthService", "MsMpEng", "NisSrv", "audiodg", "conhost", "dllhost",
        "spoolsv", "WmiPrvSE", "LockApp", "ApplicationFrameHost", "SystemSettings", "WidgetService", "Widgets",
        "msedgewebview2", "Cleaner", "smartscreen", "backgroundTaskHost", "UserOOBEBroker", "CompPkgSrv",
        "PhoneExperienceHost", "LsaIso", "SgrmBroker", "MpDefenderCoreService", "SearchProtocolHost", "SearchFilterHost",
        "WUDFHost", "atiesrxx", "atieclxx", "RadeonSoftware", "NVDisplay.Container", "nvcontainer", "RtkAudUService64",
        "LenovoVantageService", "LenovoVantage-(LenovoServiceBridgeAddin)", "ImControllerService",
    };

    public static async Task<List<AppProc>> ListAsync()
    {
        int session = Process.GetCurrentProcess().SessionId;
        var win = SafeFs.WindowsDir;
        var procs = Process.GetProcesses().Where(p =>
        {
            try { return p.SessionId == session && p.Id != Environment.ProcessId && !Hidden.Contains(p.ProcessName); }
            catch { return false; }
        }).ToList();

        var t0 = new Dictionary<int, TimeSpan>();
        foreach (var p in procs) { try { t0[p.Id] = p.TotalProcessorTime; } catch { } }
        var sw = Stopwatch.StartNew();
        await Task.Delay(800);
        double elapsed = sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount;

        var rows = new List<(string name, string title, long ram, double cpu, bool win, string? path)>();
        foreach (var p in procs)
        {
            try
            {
                if (p.HasExited) continue;
                string? path = null;
                try { path = p.MainModule?.FileName; } catch { }
                if (path != null && path.StartsWith(win, StringComparison.OrdinalIgnoreCase)) continue;
                double cpu = 0;
                if (t0.TryGetValue(p.Id, out var before))
                    cpu = Math.Max(0, (p.TotalProcessorTime - before).TotalMilliseconds / elapsed * 100);
                string title = "";
                try
                {
                    if (path != null)
                    {
                        var vi = FileVersionInfo.GetVersionInfo(path);
                        title = !string.IsNullOrWhiteSpace(vi.FileDescription) ? vi.FileDescription! : vi.ProductName ?? "";
                    }
                }
                catch { }
                rows.Add((p.ProcessName, title, p.WorkingSet64, cpu, p.MainWindowHandle != IntPtr.Zero, path));
            }
            catch { }
        }

        return rows.GroupBy(r => r.name, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var title = g.Select(x => x.title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t) && t.Length <= 50) ?? g.Key;
                return new AppProc(g.Key, title, g.Count(), g.Sum(x => x.ram), Math.Round(g.Sum(x => x.cpu), 1), g.Any(x => x.win));
            })
            .Where(a => a.RamBytes > 30L * 1024 * 1024)
            .OrderByDescending(a => a.RamBytes)
            .Take(25)
            .ToList();
    }

    /// <summary>Asks every window of the app to close. Returns how many processes are still running.</summary>
    public static async Task<int> CloseGracefullyAsync(string name)
    {
        if (Hidden.Contains(name)) return -1;
        var procs = Process.GetProcessesByName(name);
        foreach (var p in procs)
        {
            try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); } catch { }
        }
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(500);
            if (Process.GetProcessesByName(name).Length == 0) break;
        }
        var left = Process.GetProcessesByName(name).Length;
        SettingsStore.Log($"Zamknięcie programu {name}: pozostało procesów {left}");
        return left;
    }

    // ---------- Game mode: switch the Windows power plan, remember the old one, restore it ----------

    private static readonly Regex Guid = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    private const string HighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

    public static async Task<string?> ActiveSchemeAsync()
    {
        var r = await Proc.RunAsync("powercfg", "/getactivescheme", 10_000);
        var m = Guid.Match(r.Output);
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    public static async Task<bool> GameModeOnAsync()
    {
        var s = SettingsStore.Load();
        return s.GameModePreviousScheme != null && await ActiveSchemeAsync() == HighPerformance;
    }

    public static async Task<(bool ok, string message)> SetGameModeAsync(bool on)
    {
        if (on)
        {
            var current = await ActiveSchemeAsync();
            if (current == HighPerformance) return (true, "Plan „Wysoka wydajność” jest już włączony.");
            var list = await Proc.RunAsync("powercfg", "/list", 10_000);
            if (!list.Output.Contains(HighPerformance, StringComparison.OrdinalIgnoreCase))
                return (false, "Ten laptop nie ma planu „Wysoka wydajność”. Użyj trybu wydajności w Lenovo Vantage (Fn+Q).");
            var r = await Proc.RunAsync("powercfg", $"/setactive {HighPerformance}", 10_000);
            if (r.ExitCode != 0) return (false, "Windows nie pozwolił zmienić planu zasilania.");
            SettingsStore.Update(x => x.GameModePreviousScheme = current);
            SettingsStore.Log($"Tryb gry: włączony (poprzedni plan {current})");
            return (true, "Włączono plan „Wysoka wydajność”.");
        }
        else
        {
            var prev = SettingsStore.Load().GameModePreviousScheme;
            if (prev != null) await Proc.RunAsync("powercfg", $"/setactive {prev}", 10_000);
            SettingsStore.Update(x => x.GameModePreviousScheme = null);
            SettingsStore.Log("Tryb gry: wyłączony");
            return (true, "Przywrócono poprzedni plan zasilania.");
        }
    }
}
