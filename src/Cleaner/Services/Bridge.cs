using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Cleaner.Services;

/// <summary>Routes requests from the interface ({id, cmd, args}) to the services.</summary>
public sealed class Bridge
{
    private readonly Action<string> _post;
    private CancellationTokenSource? _longJob;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public Bridge(Action<string> post) => _post = post;

    public void Emit(string evt, object data) =>
        _post(JsonSerializer.Serialize(new { @event = evt, data }, Json));

    public async Task HandleAsync(string message)
    {
        int id = 0;
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            id = root.GetProperty("id").GetInt32();
            var cmd = root.GetProperty("cmd").GetString() ?? "";
            var args = root.TryGetProperty("args", out var a) ? a.Clone() : default;
            var data = await Dispatch(cmd, args);
            _post(JsonSerializer.Serialize(new { id, ok = true, data }, Json));
        }
        catch (OperationCanceledException)
        {
            _post(JsonSerializer.Serialize(new { id, ok = false, error = "Przerwano." }, Json));
        }
        catch (Exception ex)
        {
            SettingsStore.Log("Błąd: " + ex);
            _post(JsonSerializer.Serialize(new { id, ok = false, error = ex.Message }, Json));
        }
    }

    private static string S(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool B(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private CancellationToken NewLongJob()
    {
        _longJob?.Cancel();
        _longJob = new CancellationTokenSource();
        return _longJob.Token;
    }

    private async Task<object?> Dispatch(string cmd, JsonElement a)
    {
        switch (cmd)
        {
            case "sysinfo":
                return SystemInfo.Get();

            case "settings.get":
            {
                var s = SettingsStore.Load();
                return new { s.Schedule, s.ScheduleTime, s.RestorePointBeforeUninstall, s.LastClean, s.LastCleanBytes, Exe = Environment.ProcessPath };
            }
            case "settings.restorePoint":
                SettingsStore.Update(s => s.RestorePointBeforeUninstall = B(a, "on"));
                return true;
            case "schedule.set":
                return Pack(await Scheduler.ApplyAsync(S(a, "schedule"), S(a, "time")));
            case "restore.open":
                AppManager.OpenSystemRestore();
                return true;

            case "junk.scan":
                return await Task.Run(() => JunkCleaner.Scan());
            case "junk.select":
            {
                var ids = a.GetProperty("ids").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                SettingsStore.Update(s => s.CleanCategories = ids);
                return true;
            }
            case "junk.clean":
            {
                var ids = a.GetProperty("ids").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                SettingsStore.Update(s => s.CleanCategories = ids);
                return await Task.Run(() => JunkCleaner.Clean(ids));
            }

            case "dl.scan":
                return await Task.Run(() => new { folder = OldDownloads.Folder, items = OldDownloads.Scan() });
            case "dl.recycle":
            {
                var paths = a.GetProperty("paths").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
                return await Task.Run(() => OldDownloads.Recycle(paths));
            }

            case "startup.list":
                return await Task.Run(StartupManager.List);
            case "startup.set":
                return StartupManager.SetEnabled(S(a, "key"), B(a, "enabled"));

            case "proc.list":
                return await ProcessManager.ListAsync();
            case "proc.close":
                return await ProcessManager.CloseGracefullyAsync(S(a, "name"));
            case "game.get":
                return await ProcessManager.GameModeOnAsync();
            case "game.set":
                return Pack(await ProcessManager.SetGameModeAsync(B(a, "on")));

            case "updates.available":
                return await UpdateManager.AvailableAsync();
            case "updates.list":
                return await UpdateManager.ListAsync();
            case "updates.upgrade":
                return Pack(await UpdateManager.UpgradeAsync(S(a, "id")));

            case "drivers.installed":
                return await DriverManager.InstalledAsync();
            case "drivers.scan":
                return await DriverManager.ScanAsync();
            case "drivers.install":
            {
                var r = await DriverManager.InstallAsync(S(a, "id"));
                return new { r.ok, r.message, r.reboot };
            }

            case "open.nvidia":
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://www.nvidia.com/pl-pl/software/nvidia-app/") { UseShellExecute = true });
                return true;

            case "disk.drives":
                return DiskAnalyzer.Drives();
            case "disk.analyze":
            {
                var ct = NewLongJob();
                var root = S(a, "root");
                if (!DiskAnalyzer.Drives().Any(d => d.Root.Equals(root, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Nieznany dysk.");
                return await Task.Run(() => DiskAnalyzer.Analyze(root, (n, dir) => Emit("disk.progress", new { n, dir }), ct), ct);
            }
            case "disk.tree":
                return await Task.Run(() => DiskAnalyzer.Tree(S(a, "path")));
            case "reveal":
            {
                var path = S(a, "path");
                DiskAnalyzer.Reveal(path);
                return true;
            }

            case "dup.scan":
            {
                var ct = NewLongJob();
                return await Task.Run(() => DuplicateFinder.Scan((n, dir) => Emit("dup.progress", new { n, dir }), ct), ct);
            }
            case "dup.recycle":
            {
                var pairs = a.GetProperty("pairs").EnumerateArray()
                    .Select(p => (p.GetProperty("copy").GetString() ?? "", p.GetProperty("original").GetString() ?? "")).ToList();
                return await Task.Run(() => DuplicateFinder.Recycle(pairs));
            }
            case "update.check":
                return await Updater.CheckAsync();
            case "update.install":
            {
                var ct = NewLongJob();
                return Pack(await Updater.InstallAsync(pct => Emit("update.progress", new { pct }), ct));
            }
            case "cancel":
                _longJob?.Cancel();
                return true;

            case "apps.list":
                return await Task.Run(AppManager.List);
            case "apps.uninstall":
                return Pack(await AppManager.UninstallAsync(S(a, "key")));

            default:
                throw new InvalidOperationException("Nieznane polecenie: " + cmd);
        }
    }

    private static object Pack((bool ok, string message) r) => new { r.ok, r.message };
}
