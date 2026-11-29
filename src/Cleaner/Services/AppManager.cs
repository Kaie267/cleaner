using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Cleaner.Services;

/// <summary>
/// Installed programs. Uninstalling always runs the program's own uninstaller, so you see its
/// normal window. Drivers, runtimes and the laptop maker's system tools are hidden so they can't
/// be removed by accident.
/// </summary>
public static class AppManager
{
    public sealed record App(string Key, string Name, string Publisher, string Version, long Bytes, string? Installed);

    private static readonly Regex Hidden = new(
        @"redistributable|runtime|driver|sterownik|\.net|visual c\+\+|\bsdk\b|update for|hotfix|security update|" +
        @"chipset|audio|realtek|physx|nvidia (graphics|hd audio|frameview|usbc|install)|amd (chipset|software|ryzen)|" +
        @"intel\(r\)|\bintel\b|synaptics|\belan\b|dolby|nahimic|lenovo (vantage service|system interface|hotkeys|utility|power|pm|smart|service bridge)|" +
        @"webview2|microsoft edge|windows (sdk|subsystem|pc health|app runtime)|microsoft update health|vcredist|directx|bonjour|" +
        @"\bcleaner\b",
        RegexOptions.IgnoreCase);

    private sealed record Src(RegistryHive Hive, RegistryView View);

    private static readonly Src[] Sources =
    {
        new(RegistryHive.LocalMachine, RegistryView.Registry64),
        new(RegistryHive.LocalMachine, RegistryView.Registry32),
        new(RegistryHive.CurrentUser, RegistryView.Default),
    };

    private const string Uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    public static List<App> List()
    {
        var apps = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Sources)
        {
            try
            {
                using var bk = RegistryKey.OpenBaseKey(s.Hive, s.View);
                using var root = bk.OpenSubKey(Uninstall);
                if (root == null) continue;
                foreach (var sub in root.GetSubKeyNames())
                {
                    using var k = root.OpenSubKey(sub);
                    if (k == null) continue;
                    var name = k.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (k.GetValue("ParentKeyName") != null) continue;
                    var rt = k.GetValue("ReleaseType") as string ?? "";
                    if (rt.Contains("Update", StringComparison.OrdinalIgnoreCase) || rt.Contains("Hotfix", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrWhiteSpace(k.GetValue("UninstallString") as string)) continue;
                    var publisher = (k.GetValue("Publisher") as string ?? "").Trim();
                    if (Hidden.IsMatch(name) || Hidden.IsMatch(publisher + " " + name)) continue;

                    long bytes = 0;
                    if (k.GetValue("EstimatedSize") is int kb) bytes = (long)kb * 1024;
                    string? installed = null;
                    if (k.GetValue("InstallDate") is string d && DateTime.TryParseExact(d, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                        installed = dt.ToString("yyyy-MM-dd");

                    var key = $"{(int)s.Hive}|{(int)s.View}|{sub}";
                    var app = new App(key, name.Trim(), publisher, (k.GetValue("DisplayVersion") as string ?? "").Trim(), bytes, installed);
                    if (!apps.ContainsKey(app.Name)) apps[app.Name] = app;
                }
            }
            catch { }
        }
        return apps.Values.OrderByDescending(a => a.Bytes).ToList();
    }

    private static (string? cmd, string? name) Read(string key)
    {
        var parts = key.Split('|', 3);
        if (parts.Length != 3) return (null, null);
        using var bk = RegistryKey.OpenBaseKey((RegistryHive)int.Parse(parts[0]), (RegistryView)int.Parse(parts[1]));
        using var k = bk.OpenSubKey(Uninstall + "\\" + parts[2]);
        return (k?.GetValue("UninstallString") as string, k?.GetValue("DisplayName") as string);
    }

    public static async Task CreateRestorePointAsync(string description)
    {
        // Windows allows one restore point per 24 h by default; failure here is fine.
        var ps = $"-NoProfile -NonInteractive -Command \"Checkpoint-Computer -Description '{description.Replace("'", "")}' -RestorePointType APPLICATION_UNINSTALL\"";
        try { await Proc.RunAsync("powershell.exe", ps, 120_000); } catch { }
    }

    public static async Task<(bool ok, string message)> UninstallAsync(string key)
    {
        var listed = List().FirstOrDefault(a => a.Key == key);
        if (listed == null) return (false, "Tego programu nie można odinstalować z Cleanera.");
        var (cmd, name) = Read(key);
        if (string.IsNullOrWhiteSpace(cmd)) return (false, "Program nie ma deinstalatora.");

        if (SettingsStore.Load().RestorePointBeforeUninstall)
            await CreateRestorePointAsync($"Cleaner: przed odinstalowaniem {name}");

        cmd = cmd.Trim();
        // MSI: "MsiExec.exe /I{GUID}" opens repair; /X is uninstall.
        var msi = Regex.Match(cmd, @"msiexec(\.exe)?\s+/[IX]\s*(\{[0-9A-Fa-f\-]+\})", RegexOptions.IgnoreCase);
        ProcessStartInfo psi = msi.Success
            ? new ProcessStartInfo("msiexec.exe", $"/X{msi.Groups[2].Value}") { UseShellExecute = true }
            : new ProcessStartInfo("cmd.exe", $"/c \"{cmd}\"") { UseShellExecute = false, CreateNoWindow = true };
        try
        {
            using var p = Process.Start(psi);
            if (p != null) await p.WaitForExitAsync();
        }
        catch (Exception ex) { return (false, "Nie udało się uruchomić deinstalatora: " + ex.Message); }

        // Some uninstallers hand off to a child process and exit at once; give them time.
        for (int i = 0; i < 60; i++)
        {
            if (!List().Any(a => a.Key == key)) break;
            await Task.Delay(2000);
        }
        var gone = !List().Any(a => a.Key == key);
        SettingsStore.Log($"Odinstalowanie {name}: {(gone ? "usunięty" : "nadal zainstalowany")}");
        return gone ? (true, "Odinstalowano.") : (false, "Program nadal jest zainstalowany (deinstalator został anulowany albo jeszcze trwa).");
    }

    public static void OpenSystemRestore()
    {
        try { Process.Start(new ProcessStartInfo("rstrui.exe") { UseShellExecute = true }); } catch { }
    }
}
