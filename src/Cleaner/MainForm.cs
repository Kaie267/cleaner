using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Cleaner.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Cleaner;

internal sealed class MainForm : Form
{
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(238, 241, 244) };
    private Bridge? _bridge;

    public MainForm()
    {
        Text = "Cleaner";
        ClientSize = new Size(1200, 800);
        MinimumSize = new Size(980, 660);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(238, 241, 244);
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Cleaner.cleaner.ico");
            if (s != null) Icon = new Icon(s);
        }
        catch { }
        Controls.Add(_web);
        Load += async (_, _) => await InitAsync();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Dark title bar to match the sidebar (Windows 10 20H1+ / 11; ignored elsewhere).
        try { int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, sizeof(int)); } catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private async Task InitAsync()
    {
        var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Cleaner");
        var uiDir = Path.Combine(dataDir, "ui");
        Directory.CreateDirectory(uiDir);
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Cleaner.index.html"))
        using (var f = File.Create(Path.Combine(uiDir, "index.html")))
            s!.CopyTo(f);

        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataDir, "WebView2"));
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            var r = MessageBox.Show(
                "Do działania Cleaner potrzebuje składnika Microsoft Edge WebView2 (jest w Windows 11 i większości Windows 10).\n\nOtworzyć stronę pobierania?",
                "Cleaner", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r == DialogResult.Yes)
                Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true });
            Close();
            return;
        }

        var core = _web.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
#if !DEBUG
        core.Settings.AreDevToolsEnabled = false;
#endif
        core.SetVirtualHostNameToFolderMapping("app.cleaner", uiDir, CoreWebView2HostResourceAccessKind.DenyCors);

        // Only our own page may talk to the program, and it may not navigate anywhere else.
        core.NavigationStarting += (_, e) =>
        {
            if (!e.Uri.StartsWith("https://app.cleaner/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
        };
        core.NewWindowRequested += (_, e) => e.Handled = true;

        _bridge = new Bridge(json =>
        {
            if (IsDisposed) return;
            try { BeginInvoke(new Action(() => { if (!IsDisposed) _web.CoreWebView2?.PostWebMessageAsJson(json); })); }
            catch { }
        });

        core.WebMessageReceived += (_, e) =>
        {
            if (!e.Source.StartsWith("https://app.cleaner/", StringComparison.OrdinalIgnoreCase)) return;
            string msg;
            try { msg = e.WebMessageAsJson; } catch { return; }
            _ = Task.Run(() => _bridge.HandleAsync(msg));
        };

        core.Navigate("https://app.cleaner/index.html");
    }
}
