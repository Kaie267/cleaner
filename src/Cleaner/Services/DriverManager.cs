using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Cleaner.Services;

/// <summary>
/// Drivers, the safe way:
///  • scanning is read-only (installed drivers and their age);
///  • updates come only from Windows Update — drivers Microsoft and the laptop maker
///    published and tested for this kind of hardware, signed by Microsoft;
///  • graphics drivers and firmware/BIOS are never installed here (graphics card → its own
///    app; BIOS → Lenovo Vantage), because a bad one can break the picture or the laptop;
///  • a restore point is made before every install.
/// </summary>
public static class DriverManager
{
    public sealed record Installed(string Device, string Provider, string Version, string? Date, string Class);
    public sealed record Available(string Id, string Title, string Manufacturer, string Model, string Class, string? Date, long Size, bool Blocked, string BlockReason);

    private static async Task<string> RunPs(string script, int timeoutMs)
    {
        var full = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; $ErrorActionPreference='Stop'; " + script;
        var b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
        var r = await Proc.RunAsync("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {b64}", timeoutMs);
        return r.Output;
    }

    private static JsonElement? ParseJson(string output)
    {
        // Take the last line that looks like JSON (PowerShell may print warnings before it).
        var line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("[") || l.StartsWith("{"));
        if (line == null) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var el = doc.RootElement.Clone();
            if (el.ValueKind == JsonValueKind.Object) // a single item comes back as an object
            {
                using var arr = JsonDocument.Parse("[" + line + "]");
                return arr.RootElement.Clone();
            }
            return el;
        }
        catch { return null; }
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";

    private static readonly Dictionary<string, string> ClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DISPLAY"] = "Karta graficzna", ["NET"] = "Sieć i Wi-Fi", ["MEDIA"] = "Dźwięk", ["BLUETOOTH"] = "Bluetooth",
        ["SYSTEM"] = "System i chipset", ["HIDCLASS"] = "Klawiatura i touchpad", ["MOUSE"] = "Mysz i touchpad",
        ["KEYBOARD"] = "Klawiatura", ["USB"] = "USB", ["CAMERA"] = "Kamera", ["IMAGE"] = "Kamera", ["BIOMETRIC"] = "Czytnik linii papilarnych",
        ["SCSIADAPTER"] = "Dyski", ["HDC"] = "Dyski", ["FIRMWARE"] = "Firmware / BIOS", ["SOFTWARECOMPONENT"] = "Składnik sterownika",
        ["EXTENSION"] = "Rozszerzenie sterownika", ["MONITOR"] = "Monitor", ["PRINTER"] = "Drukarka", ["BATTERY"] = "Bateria",
        ["AUDIOENDPOINT"] = "Dźwięk", ["SENSOR"] = "Czujniki",
    };

    public static string ClassName(string cls) => ClassNames.TryGetValue(cls ?? "", out var n) ? n : (string.IsNullOrWhiteSpace(cls) ? "Inne" : cls);

    /// <summary>Read-only list of the drivers that matter (real devices, not Microsoft's generic ones).</summary>
    public static async Task<List<Installed>> InstalledAsync()
    {
        var output = await RunPs(
            "Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.DeviceName -and $_.DriverProviderName -and $_.DriverProviderName -notmatch '^(Microsoft|\\(Standard)' } | " +
            "Select-Object DeviceName,DriverProviderName,DriverVersion,@{n='Date';e={ if($_.DriverDate){ $_.DriverDate.ToString('yyyy-MM-dd') } }},DeviceClass | ConvertTo-Json -Compress",
            120_000);
        var list = new List<Installed>();
        if (ParseJson(output) is not { } arr) return list;
        foreach (var e in arr.EnumerateArray())
            list.Add(new Installed(Str(e, "DeviceName"), Str(e, "DriverProviderName"), Str(e, "DriverVersion"), NullIfEmpty(Str(e, "Date")), ClassName(Str(e, "DeviceClass"))));
        return list
            .GroupBy(d => d.Device + "|" + d.Version).Select(g => g.First())
            .Where(d => d.Class != "Składnik sterownika" && d.Class != "Rozszerzenie sterownika")
            .OrderBy(d => d.Date ?? "9999").ToList();
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static (bool blocked, string reason) Block(string cls, string title)
    {
        if (cls.Equals("Display", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(title, @"nvidia|geforce|radeon|amd.*graphics|intel.*graphics", RegexOptions.IgnoreCase))
            return (true, "Kartę graficzną aktualizuj w aplikacji NVIDIA albo AMD. Windows Update często daje starszą wersję.");
        if (cls.Equals("Firmware", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(title, @"\b(bios|firmware|uefi)\b", RegexOptions.IgnoreCase))
            return (true, "BIOS i firmware aktualizuj tylko w Lenovo Vantage, na zasilaczu. Przerwana aktualizacja może uszkodzić laptopa.");
        return (false, "");
    }

    /// <summary>Asks Windows Update for driver updates that fit this laptop.</summary>
    public static async Task<List<Available>> ScanAsync()
    {
        var output = await RunPs(
            "$s=New-Object -ComObject Microsoft.Update.Session; $q=$s.CreateUpdateSearcher(); " +
            "$r=$q.Search(\"IsInstalled=0 and Type='Driver' and IsHidden=0\"); " +
            "@($r.Updates | ForEach-Object { [pscustomobject]@{ Id=$_.Identity.UpdateID; Title=$_.Title; Manufacturer=$_.DriverManufacturer; Model=$_.DriverModel; Cls=$_.DriverClass; " +
            "Date=$(if($_.DriverVerDate){ ([datetime]$_.DriverVerDate).ToString('yyyy-MM-dd') }); Size=[int64]$_.MaxDownloadSize } }) | ConvertTo-Json -Compress",
            6 * 60_000);
        var list = new List<Available>();
        if (output.Contains("0x8024", StringComparison.OrdinalIgnoreCase) && ParseJson(output) == null)
            throw new InvalidOperationException("Windows Update jest teraz zajęty albo wyłączony. Spróbuj za chwilę.");
        if (ParseJson(output) is not { } arr) return list;
        foreach (var e in arr.EnumerateArray())
        {
            var cls = Str(e, "Cls"); var title = Str(e, "Title");
            var (blocked, reason) = Block(cls, title);
            long.TryParse(Str(e, "Size"), out var size);
            list.Add(new Available(Str(e, "Id"), title, Str(e, "Manufacturer"), Str(e, "Model"), ClassName(cls), NullIfEmpty(Str(e, "Date")), size, blocked, reason));
        }
        return list.OrderBy(a => a.Blocked).ThenBy(a => a.Title).ToList();
    }

    public static async Task<(bool ok, string message, bool reboot)> InstallAsync(string id)
    {
        if (!Regex.IsMatch(id ?? "", @"^[0-9a-fA-F\-]{36}$")) return (false, "Nieprawidłowy identyfikator.", false);
        var current = (await ScanAsync()).FirstOrDefault(a => a.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (current == null) return (false, "Tej aktualizacji już nie ma (może jest zainstalowana).", false);
        if (current.Blocked) return (false, current.BlockReason, false);

        await AppManager.CreateRestorePointAsync("Cleaner: przed aktualizacją sterownika " + current.Model);

        var output = await RunPs(
            "$s=New-Object -ComObject Microsoft.Update.Session; $q=$s.CreateUpdateSearcher(); " +
            "$r=$q.Search(\"IsInstalled=0 and Type='Driver' and IsHidden=0\"); " +
            "$c=New-Object -ComObject Microsoft.Update.UpdateColl; " +
            $"foreach($u in $r.Updates){{ if($u.Identity.UpdateID -eq '{id}'){{ if(-not $u.EulaAccepted){{ $u.AcceptEula() }}; [void]$c.Add($u) }} }}; " +
            "if($c.Count -eq 0){ '{\"Code\":-1,\"Reboot\":false}'; exit }; " +
            "$d=$s.CreateUpdateDownloader(); $d.Updates=$c; [void]$d.Download(); " +
            "$i=$s.CreateUpdateInstaller(); $i.Updates=$c; $res=$i.Install(); " +
            "[pscustomobject]@{ Code=[int]$res.ResultCode; Reboot=[bool]$res.RebootRequired } | ConvertTo-Json -Compress",
            30 * 60_000);
        int code = -2; bool reboot = false;
        if (ParseJson(output) is { } arr && arr.GetArrayLength() > 0)
        {
            var e = arr[0];
            int.TryParse(Str(e, "Code"), out code);
            reboot = Str(e, "Reboot").Equals("True", StringComparison.OrdinalIgnoreCase);
        }
        SettingsStore.Log($"Sterownik {current.Title}: wynik {code}, restart {reboot}");
        return code switch
        {
            2 or 3 => (true, reboot ? "Zainstalowano. Uruchom komputer ponownie, żeby zadziałał." : "Zainstalowano.", reboot),
            -1 => (false, "Tej aktualizacji już nie ma.", false),
            _ => (false, "Windows Update nie zainstalował sterownika. Nic nie zostało zmienione.", false),
        };
    }
}
