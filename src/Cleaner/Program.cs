using System;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Cleaner.Services;

namespace Cleaner;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Scheduled run from Task Scheduler: clean the categories the user chose, then exit.
        if (args.Any(a => a.Equals("--auto-clean", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var ids = JunkCleaner.EnabledIds().Where(id => id != "recycle").ToList();
                JunkCleaner.Clean(ids);
                return 0;
            }
            catch (Exception ex)
            {
                SettingsStore.Log("Automatyczne czyszczenie: błąd " + ex.Message);
                return 1;
            }
        }

        using var single = new Mutex(true, "Cleaner.SingleInstance.7f3a", out bool first);
        if (!first)
        {
            MessageBox.Show("Cleaner jest już uruchomiony.", "Cleaner", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
        return 0;
    }
}
