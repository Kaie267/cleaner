using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Cleaner.Services;

public sealed class AppSettings
{
    /// <summary>off | day | week | month</summary>
    public string Schedule { get; set; } = "off";
    public string ScheduleTime { get; set; } = "19:00";
    /// <summary>Junk categories the user left switched on. Null = defaults.</summary>
    public List<string>? CleanCategories { get; set; }
    public bool RestorePointBeforeUninstall { get; set; } = true;
    public string? GameModePreviousScheme { get; set; }
    public DateTime? LastClean { get; set; }
    public long LastCleanBytes { get; set; }
}

public static class SettingsStore
{
    private static readonly object Gate = new();

    public static string Dir
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cleaner");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    private static string FilePath => Path.Combine(Dir, "settings.json");

    public static AppSettings Load()
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            }
            catch { /* broken file: start fresh */ }
            return new AppSettings();
        }
    }

    public static void Save(AppSettings s)
    {
        lock (Gate)
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, true);
        }
    }

    public static void Update(Action<AppSettings> change)
    {
        lock (Gate)
        {
            var s = Load();
            change(s);
            Save(s);
        }
    }

    public static void Log(string line)
    {
        try
        {
            lock (Gate)
                File.AppendAllText(Path.Combine(Dir, "log.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}");
        }
        catch { }
    }
}
