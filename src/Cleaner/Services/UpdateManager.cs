using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Cleaner.Services;

/// <summary>
/// App updates through winget, Microsoft's own package manager built into Windows 10/11.
/// Installers come from the publishers. Drivers are never touched: they belong to
/// Windows Update and the graphics card app.
/// </summary>
public static class UpdateManager
{
    public sealed record Upgrade(string Name, string Id, string Version, string Available);

    private static readonly Regex DriverLike = new(
        @"driver|sterownik|chipset|firmware|bios|nvidia\.(physx|graphics)|amd\.(chipset|software)|intel\.|realtek|synaptics|lenovo\.(vantage|systemupdate)",
        RegexOptions.IgnoreCase);

    public static async Task<bool> AvailableAsync()
    {
        try { return (await Proc.RunAsync("winget", "--version", 15_000)).ExitCode == 0; }
        catch { return false; }
    }

    public static async Task<List<Upgrade>> ListAsync()
    {
        var r = await Proc.RunAsync("winget", "upgrade --accept-source-agreements --disable-interactivity", 180_000);
        return Parse(r.Output).Where(u => !DriverLike.IsMatch(u.Id) && !DriverLike.IsMatch(u.Name)).ToList();
    }

    /// <summary>Parses winget's table. Works in any Windows language because it uses the
    /// column positions of the header line, not its words.</summary>
    public static List<Upgrade> Parse(string output)
    {
        var lines = output.Replace("\r", "\n").Split('\n')
            .Select(l => StripProgress(l)).Where(l => l.Length > 0).ToList();
        int sep = lines.FindIndex(l => l.Trim().Length > 10 && l.Trim().All(ch => ch == '-'));
        var result = new List<Upgrade>();
        if (sep < 1) return result;
        var header = lines[sep - 1];
        var starts = Regex.Matches(header, @"\S+").Select(m => m.Index).ToList();
        if (starts.Count < 4) return result;

        for (int i = sep + 1; i < lines.Count; i++)
        {
            var l = lines[i];
            if (l.Length < starts[Math.Min(3, starts.Count - 1)]) break; // summary line ("5 upgrades available.")
            string Col(int c)
            {
                int a = starts[c];
                int b = c + 1 < starts.Count ? starts[c + 1] : l.Length;
                if (a >= l.Length) return "";
                return l.Substring(a, Math.Min(b, l.Length) - a).Trim();
            }
            var name = Col(0); var id = Col(1); var ver = Col(2); var avail = Col(3);
            if (string.IsNullOrEmpty(id) || id.Contains(' ') || string.IsNullOrEmpty(avail)) continue;
            result.Add(new Upgrade(name.TrimEnd('…'), id.TrimEnd('…'), ver, avail));
        }
        return result;
    }

    private static string StripProgress(string l)
    {
        // winget draws spinners and progress bars with backspaces and block characters
        var idx = l.LastIndexOf('\b');
        if (idx >= 0) l = l[(idx + 1)..];
        if (l.Contains('█') || l.Contains('▒')) return "";
        return l.TrimEnd();
    }

    public static async Task<(bool ok, string message)> UpgradeAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !Regex.IsMatch(id, @"^[\w.\-+]+$")) return (false, "Nieprawidłowy identyfikator.");
        if (DriverLike.IsMatch(id)) return (false, "Sterowników Cleaner nie aktualizuje.");
        var r = await Proc.RunAsync("winget",
            $"upgrade --id {id} -e --silent --accept-source-agreements --accept-package-agreements --disable-interactivity",
            20 * 60_000);
        SettingsStore.Log($"Aktualizacja {id}: kod {r.ExitCode}");
        if (r.ExitCode == 0) return (true, "Zaktualizowano.");
        if (r.Output.Contains("0x8A15002B") || r.Output.Contains("No applicable upgrade", StringComparison.OrdinalIgnoreCase))
            return (true, "Już aktualne.");
        return (false, "Nie udało się. Zamknij ten program i spróbuj ponownie.");
    }
}
