using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Cleaner.Services;

public static class SafeFs
{
    /// <summary>
    /// Enumerates files under <paramref name="root"/> without ever following junctions or
    /// symbolic links (a classic way cleaners delete things outside the folder they meant to).
    /// Folders we can't read are skipped silently.
    /// </summary>
    public static IEnumerable<FileInfo> Files(string root, string pattern = "*", bool recursive = true, CancellationToken ct = default)
    {
        var stack = new Stack<DirectoryInfo>();
        DirectoryInfo start;
        try
        {
            start = new DirectoryInfo(root);
            if (!start.Exists || IsReparse(start)) yield break;
        }
        catch { yield break; }
        stack.Push(start);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            FileInfo[] files;
            try { files = dir.GetFiles(pattern); }
            catch { files = Array.Empty<FileInfo>(); }
            foreach (var f in files)
            {
                if (IsReparse(f)) continue;
                yield return f;
            }
            if (!recursive) continue;
            DirectoryInfo[] subs;
            try { subs = dir.GetDirectories(); }
            catch { subs = Array.Empty<DirectoryInfo>(); }
            foreach (var s in subs)
                if (!IsReparse(s)) stack.Push(s);
        }
    }

    public static bool IsReparse(FileSystemInfo i)
    {
        try { return (i.Attributes & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    public static bool TryDelete(FileInfo f)
    {
        try
        {
            if ((f.Attributes & FileAttributes.ReadOnly) != 0)
                f.Attributes &= ~FileAttributes.ReadOnly;
            f.Delete();
            return true;
        }
        catch { return false; }
    }

    /// <summary>Removes empty sub-folders of root (never root itself, never through links).</summary>
    public static void RemoveEmptyDirs(string root, int minAgeDays = 0)
    {
        try
        {
            var d = new DirectoryInfo(root);
            if (!d.Exists || IsReparse(d)) return;
            var cutoff = DateTime.Now.AddDays(-minAgeDays);
            foreach (var sub in d.GetDirectories())
                RemoveEmpty(sub, cutoff, minAgeDays > 0);
        }
        catch { }
    }

    private static void RemoveEmpty(DirectoryInfo d, DateTime cutoff, bool checkAge)
    {
        if (IsReparse(d)) return;
        try
        {
            foreach (var sub in d.GetDirectories()) RemoveEmpty(sub, cutoff, checkAge);
            d.Refresh();
            if (checkAge && d.CreationTime > cutoff) return;
            if (d.GetFileSystemInfos().Length == 0) d.Delete(false);
        }
        catch { }
    }

    public static string Env(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
    public static string LocalAppData => Env(Environment.SpecialFolder.LocalApplicationData);
    public static string RoamingAppData => Env(Environment.SpecialFolder.ApplicationData);
    public static string ProgramData => Env(Environment.SpecialFolder.CommonApplicationData);
    public static string WindowsDir => Env(Environment.SpecialFolder.Windows);
    public static string UserProfile => Env(Environment.SpecialFolder.UserProfile);
}

public static class Proc
{
    public sealed record Result(int ExitCode, string Output);

    public static async Task<Result> RunAsync(string file, string args, int timeoutMs = 120_000, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var p = new Process { StartInfo = psi };
        var sb = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            return new Result(-1, sb.ToString());
        }
        p.WaitForExit();
        lock (sb) return new Result(p.ExitCode, sb.ToString());
    }
}
