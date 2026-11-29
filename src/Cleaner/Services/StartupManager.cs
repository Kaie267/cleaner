using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace Cleaner.Services;

/// <summary>
/// Startup apps. Turning an entry off uses exactly the same switch as Task Manager's
/// "Startup apps" tab (the StartupApproved registry values), so nothing is deleted and
/// every change can be undone here or in Task Manager.
/// </summary>
public static class StartupManager
{
    public sealed record Entry(
        string Key, string Name, string Publisher, string Command, string Location,
        bool Enabled, bool Protected, string ProtectReason);

    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    private sealed record Source(RegistryHive Hive, RegistryView View, string? RunKey, string? Folder, string ApprovedSub, string Label);

    private static IEnumerable<Source> Sources()
    {
        yield return new(RegistryHive.CurrentUser, RegistryView.Default, @"Software\Microsoft\Windows\CurrentVersion\Run", null, "Run", "Rejestr (użytkownik)");
        yield return new(RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Run", null, "Run", "Rejestr (wszyscy)");
        yield return new(RegistryHive.LocalMachine, RegistryView.Registry32, @"Software\Microsoft\Windows\CurrentVersion\Run", null, "Run32", "Rejestr (wszyscy, 32-bit)");
        yield return new(RegistryHive.CurrentUser, RegistryView.Default, null,
            Environment.GetFolderPath(Environment.SpecialFolder.Startup), "StartupFolder", "Folder Autostart");
        yield return new(RegistryHive.LocalMachine, RegistryView.Registry64, null,
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "StartupFolder", "Folder Autostart (wszyscy)");
    }

    // Things that keep the laptop working properly: Windows itself, security, drivers and the
    // manufacturer's power/keyboard tools. These are shown but can't be switched off here.
    private static readonly string[] ProtectedPublishers =
    {
        "Microsoft Windows", "Realtek", "NVIDIA", "Advanced Micro Devices", "AMD", "Intel",
        "Synaptics", "ELAN", "Dolby", "Waves", "Lenovo", "Conexant", "Cirrus", "Qualcomm", "MediaTek",
    };

    private static readonly string[] ProtectedNames =
    {
        "SecurityHealth", "Windows Security", "OneDriveSetup", "ctfmon", "RtkAud", "Rtk", "igfx", "NvBackend", "Nahimic",
    };

    // Antivirus programs protect their own startup entry and must keep running.
    private static readonly System.Text.RegularExpressions.Regex Security = new(
        @"avast|\bavg\b|avira|\beset\b|egui|kaspersky|bitdefender|norton|mcafee|malwarebytes|sophos|trend ?micro|panda|f-secure|windows defender|webroot|comodo|gdata|g data",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static List<Entry> List()
    {
        var result = new List<Entry>();
        foreach (var src in Sources())
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(src.Hive, src.View);
                // Task Manager keeps all approvals (also for 32-bit "Run32") in the 64-bit view.
                using var approvedBase = RegistryKey.OpenBaseKey(src.Hive, ApprovedView(src.Hive));
                using var approved = approvedBase.OpenSubKey(Approved + src.ApprovedSub);
                if (src.RunKey != null)
                {
                    using var run = baseKey.OpenSubKey(src.RunKey);
                    if (run == null) continue;
                    foreach (var name in run.GetValueNames())
                    {
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        var cmd = run.GetValue(name)?.ToString() ?? "";
                        result.Add(Build(src, name, cmd, approved));
                    }
                }
                else if (src.Folder != null && Directory.Exists(src.Folder))
                {
                    foreach (var f in Directory.GetFiles(src.Folder))
                    {
                        var fn = Path.GetFileName(f);
                        if (fn.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                        result.Add(Build(src, fn, f, approved));
                    }
                }
            }
            catch { /* unreadable source: skip */ }
        }
        return result
            .GroupBy(e => e.Key).Select(g => g.First())
            .OrderBy(e => e.Protected).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static Entry Build(Source src, string valueName, string command, RegistryKey? approved)
    {
        bool enabled = true;
        if (approved?.GetValue(valueName) is byte[] b && b.Length > 0)
            enabled = (b[0] & 1) == 0; // 02/06 = on, 03/07 = off

        var exe = ExtractExe(command);
        string publisher = "", display = Path.GetFileNameWithoutExtension(valueName);
        try
        {
            if (exe != null && File.Exists(exe))
            {
                var vi = FileVersionInfo.GetVersionInfo(exe);
                publisher = vi.CompanyName?.Trim() ?? "";
                var desc = !string.IsNullOrWhiteSpace(vi.FileDescription) ? vi.FileDescription : vi.ProductName;
                if (!string.IsNullOrWhiteSpace(desc) && desc.Length <= 60) display = desc.Trim();
            }
        }
        catch { }

        string reason = "";
        var win = SafeFs.WindowsDir;
        var hay = valueName + " " + display + " " + publisher + " " + command;
        if (Security.IsMatch(hay)) reason = "antywirus, wyłączasz go tylko w jego ustawieniach";
        else
        if (exe != null && exe.StartsWith(win, StringComparison.OrdinalIgnoreCase)) reason = "część Windows";
        else if (ProtectedPublishers.Any(p => publisher.StartsWith(p, StringComparison.OrdinalIgnoreCase))) reason = "sterownik lub narzędzie producenta";
        else if (ProtectedNames.Any(n => valueName.StartsWith(n, StringComparison.OrdinalIgnoreCase))) reason = "element systemowy";
        else if (exe != null && exe.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase)) reason = "sterownik";

        var key = $"{(int)src.Hive}|{(int)src.View}|{src.ApprovedSub}|{valueName}";
        return new Entry(key, display, publisher, command, src.Label, enabled, reason != "", reason);
    }

    public static string? ExtractExe(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var c = Environment.ExpandEnvironmentVariables(command.Trim());
        if (c.StartsWith('"'))
        {
            var end = c.IndexOf('"', 1);
            return end > 1 ? c.Substring(1, end - 1) : null;
        }
        var idx = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (idx > 0) return c.Substring(0, idx + 4);
        var sp = c.IndexOf(' ');
        return sp > 0 ? c.Substring(0, sp) : c;
    }

    private static RegistryView ApprovedView(RegistryHive hive) =>
        hive == RegistryHive.LocalMachine ? RegistryView.Registry64 : RegistryView.Default;

    public static bool SetEnabled(string key, bool enabled)
    {
        var entry = List().FirstOrDefault(e => e.Key == key);
        if (entry == null || entry.Protected) return false;

        var parts = key.Split('|', 4);
        var hive = (RegistryHive)int.Parse(parts[0]);
        var sub = parts[2];
        var valueName = parts[3];

        var data = new byte[12];
        if (enabled) data[0] = 0x02;
        else
        {
            data[0] = 0x03;
            BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4);
        }
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, ApprovedView(hive));
            using var k = baseKey.CreateSubKey(Approved + sub, true);
            k.SetValue(valueName, data, RegistryValueKind.Binary);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is System.IO.IOException)
        {
            SettingsStore.Log($"Autostart: {entry.Name} – brak dostępu ({ex.Message})");
            throw new InvalidOperationException($"{entry.Name} nie pozwala zmienić swojego autostartu (zwykle robi tak antywirus). Wyłącz to w ustawieniach tego programu.");
        }
        SettingsStore.Log($"Autostart: {entry.Name} → {(enabled ? "włączony" : "wyłączony")}");
        return true;
    }
}
