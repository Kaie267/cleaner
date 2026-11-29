using System;
using System.IO;
using Microsoft.Win32;

namespace Cleaner.Services;

public static class SystemInfo
{
    public sealed record Info(string Computer, string Windows, long RamTotal, long RamUsed, double Cpu,
        long SysTotal, long SysFree, double UptimeHours);

    private static ulong _lastIdle, _lastTotal;

    public static Info Get()
    {
        var mem = new Native.MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        Native.GlobalMemoryStatusEx(ref mem);

        double cpu = 0;
        if (Native.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            ulong i = idle.Value, total = kernel.Value + user.Value;
            if (_lastTotal != 0 && total > _lastTotal)
                cpu = Math.Clamp(100.0 * (1.0 - (double)(i - _lastIdle) / (total - _lastTotal)), 0, 100);
            _lastIdle = i; _lastTotal = total;
        }

        string model = Reg(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "SystemFamily");
        if (string.IsNullOrWhiteSpace(model) || model.Contains("To be filled", StringComparison.OrdinalIgnoreCase))
            model = Reg(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "SystemProductName");
        var maker = Reg(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "SystemManufacturer");
        var computer = string.IsNullOrWhiteSpace(model) ? Environment.MachineName
            : (maker.Length > 0 && !model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) ? maker + " " + model : model);

        var build = Reg(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber");
        var winName = int.TryParse(build, out var b) && b >= 22000 ? "Windows 11" : "Windows 10";
        var ver = Reg(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion");

        long sysTotal = 0, sysFree = 0;
        try
        {
            var d = new DriveInfo(Path.GetPathRoot(SafeFs.WindowsDir) ?? "C:\\");
            sysTotal = d.TotalSize; sysFree = d.AvailableFreeSpace;
        }
        catch { }

        return new Info(computer, (winName + " " + ver).Trim(), (long)mem.ullTotalPhys, (long)(mem.ullTotalPhys - mem.ullAvailPhys),
            Math.Round(cpu, 0), sysTotal, sysFree, Math.Round(Environment.TickCount64 / 3_600_000.0, 1));
    }

    private static string Reg(string key, string value)
    {
        try { return (Registry.GetValue(key, value, "") as string ?? "").Trim(); } catch { return ""; }
    }
}
