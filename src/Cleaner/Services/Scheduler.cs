using System;
using System.IO;
using System.Security;
using System.Text;
using System.Threading.Tasks;

namespace Cleaner.Services;

/// <summary>Automatic cleaning through Windows Task Scheduler (only on mains power).</summary>
public static class Scheduler
{
    private const string TaskName = @"Cleaner\Automatyczne czyszczenie";

    public static async Task<(bool ok, string message)> ApplyAsync(string schedule, string time)
    {
        if (schedule == "off")
        {
            await Proc.RunAsync("schtasks", $"/Delete /TN \"{TaskName}\" /F", 20_000);
            SettingsStore.Update(s => s.Schedule = "off");
            return (true, "Automatyczne czyszczenie wyłączone.");
        }
        if (!TimeSpan.TryParse(time, out var t)) t = new TimeSpan(19, 0, 0);
        var exe = Environment.ProcessPath ?? "";
        if (exe.Length == 0) return (false, "Nie znaleziono pliku programu.");

        var start = DateTime.Today.Add(t).ToString("yyyy-MM-ddTHH:mm:ss");
        string schedXml = schedule switch
        {
            "day" => "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>",
            "month" => "<ScheduleByMonth><DaysOfMonth><Day>1</Day></DaysOfMonth><Months><January/><February/><March/><April/><May/><June/><July/><August/><September/><October/><November/><December/></Months></ScheduleByMonth>",
            _ => "<ScheduleByWeek><WeeksInterval>1</WeeksInterval><DaysOfWeek><Friday/></DaysOfWeek></ScheduleByWeek>",
        };
        var xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo><Description>Cleaner: automatyczne czyszczenie śmieci</Description></RegistrationInfo>
  <Triggers><CalendarTrigger><StartBoundary>{start}</StartBoundary><Enabled>true</Enabled>{schedXml}</CalendarTrigger></Triggers>
  <Principals><Principal id=""Author""><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>true</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>true</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <ExecutionTimeLimit>PT30M</ExecutionTimeLimit>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""Author""><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>--auto-clean</Arguments></Exec></Actions>
</Task>";
        var tmp = Path.Combine(Path.GetTempPath(), "cleaner-task.xml");
        File.WriteAllText(tmp, xml, Encoding.Unicode);
        var r = await Proc.RunAsync("schtasks", $"/Create /TN \"{TaskName}\" /XML \"{tmp}\" /F", 20_000);
        try { File.Delete(tmp); } catch { }
        if (r.ExitCode != 0) return (false, "Harmonogram zadań Windows odmówił utworzenia zadania.");
        SettingsStore.Update(s => { s.Schedule = schedule; s.ScheduleTime = t.ToString(@"hh\:mm"); });
        SettingsStore.Log($"Harmonogram: {schedule} {t:hh\\:mm}");
        return (true, "Zapisano.");
    }
}
