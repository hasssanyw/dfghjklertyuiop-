using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WIFIAnalyst.Windows;

public sealed class MainForm : Form
{
    private readonly WebView2 browser = new() { Dock = DockStyle.Fill };
    private readonly WindowsBridge bridge;
    private bool isFullScreen;
    private FormBorderStyle previousBorderStyle;
    private FormWindowState previousWindowState;
    private Rectangle previousBounds;

    public MainForm()
    {
        Text = "WIFI Analyst";
        Width = 1420;
        Height = 940;
        MinimumSize = new Size(980, 680);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(5, 11, 22);
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        Controls.Add(browser);
        bridge = new WindowsBridge(this, browser);
        Shown += async (_, _) => await InitializeBrowserAsync();
    }

    // F11 toggles a true borderless fullscreen window and restores the previous window state.
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F11)
        {
            ToggleFullScreen();
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void ToggleFullScreen()
    {
        if (IsDisposed || !IsHandleCreated) return;

        if (!isFullScreen)
        {
            previousBorderStyle = FormBorderStyle;
            previousWindowState = WindowState;
            previousBounds = Bounds;
            var screen = Screen.FromControl(this);
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = screen.Bounds;
            SetWindowPos(Handle, IntPtr.Zero, screen.Bounds.X, screen.Bounds.Y,
                screen.Bounds.Width, screen.Bounds.Height, SWP_NOZORDER | SWP_FRAMECHANGED);
            isFullScreen = true;
        }
        else
        {
            FormBorderStyle = previousBorderStyle;
            Bounds = previousBounds;
            WindowState = previousWindowState;
            SetWindowPos(Handle, IntPtr.Zero, Bounds.X, Bounds.Y, Bounds.Width, Bounds.Height,
                SWP_NOZORDER | SWP_FRAMECHANGED);
            isFullScreen = false;
        }
    }

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_FRAMECHANGED = 0x0020;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    protected override void WndProc(ref Message m)
    {
        const int WM_SYSCOMMAND = 0x0112;
        const int SC_MAXIMIZE = 0xF030;
        if (m.Msg == WM_SYSCOMMAND && (m.WParam.ToInt64() & 0xFFF0) == SC_MAXIMIZE)
        {
            if (!isFullScreen) ToggleFullScreen();
            return;
        }
        base.WndProc(ref m);
    }

    private async Task InitializeBrowserAsync()
    {
        try
        {
            var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WIFI Analyst");
            var userData = Path.Combine(appData, "WebView2");
            Directory.CreateDirectory(userData);
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await browser.EnsureCoreWebView2Async(env);
            browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            browser.CoreWebView2.Settings.AreDevToolsEnabled = false;
            browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            browser.CoreWebView2.Settings.IsZoomControlEnabled = true;
            // WebView2 may consume F11 before WinForms receives it.
            browser.CoreWebView2Controller.AcceleratorKeyPressed += (_, e) =>
            {
                if (e.VirtualKey == (uint)Keys.F11 && e.KeyEventKind == CoreWebView2KeyEventKind.KeyDown)
                {
                    e.Handled = true;
                    BeginInvoke((Action)ToggleFullScreen);
                }
            };
            browser.CoreWebView2.AddHostObjectToScript("AndroidBridge", bridge);
            await browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(@"
(() => {
  const host = chrome.webview.hostObjects.sync.AndroidBridge;
  window.AndroidBridge = new Proxy({}, { get: (_, name) => (...args) => {
    try { return host[name](...args); }
    catch (error) { console.error('Native bridge error:', name, error); }
  }});
})();");
            var page = Path.Combine(appData, "index.html");
            if (!File.Exists(page))
            {
                var resource = typeof(MainForm).Assembly.GetManifestResourceNames().Single(n => n.EndsWith(".wwwroot.index.html", StringComparison.OrdinalIgnoreCase));
                using var input = typeof(MainForm).Assembly.GetManifestResourceStream(resource) ?? throw new FileNotFoundException("Embedded interface resource is missing.");
                using var output = File.Create(page);
                await input.CopyToAsync(output);
            }
            browser.CoreWebView2.Navigate(new Uri(page).AbsoluteUri);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "تعذر تشغيل واجهة التطبيق. تأكد من تثبيت Microsoft Edge WebView2 Runtime.\n\n" + ex.Message,
                "WIFI Analyst", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    public void RunOnUi(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(action); else action();
    }

    public void ExecuteJs(string script)
    {
        RunOnUi(() =>
        {
            if (browser.CoreWebView2 != null)
                _ = browser.CoreWebView2.ExecuteScriptAsync(script);
        });
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        bridge.Dispose();
        base.OnFormClosing(e);
    }
}

[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDual)]
public sealed class WindowsBridge : IDisposable
{
    private readonly MainForm form;
    private readonly WebView2 web;
    private readonly WindowsNetworkService network = new();
    private readonly CancellationTokenSource lifetime = new();

    public WindowsBridge(MainForm form, WebView2 web) { this.form = form; this.web = web; }

    private void Js(string expression) => form.ExecuteJs(expression);
    private static string Q(object? value) => JsonSerializer.Serialize(value);

    public void requestDnsVpn(string ip) => _ = Task.Run(() =>
    {
        try { network.SetDns(ip); Js($"window.dnsVpnStateCb(true,{Q(ip)},null)"); }
        catch (Exception ex) { Js($"window.dnsVpnStateCb(false,'',{Q(ex.Message)})"); }
    });

    public void stopDnsVpn() => _ = Task.Run(() =>
    {
        try { network.RestoreDns(); Js("window.dnsVpnStateCb(false,'',null)"); }
        catch (Exception ex) { Js($"window.dnsVpnStateCb(true,'',{Q(ex.Message)})"); }
    });

    public void getDnsVpnState()
    {
        var state = network.GetDnsState();
        Js($"window.dnsVpnStateCb({(state.Active ? "true" : "false")},{Q(state.Dns ?? "")},null)");
    }

    public void testDns(string ip) => _ = Task.Run(() =>
    {
        var ms = WindowsNetworkService.TestDns(ip);
        Js($"window.dnsCb({Q(ip)},{ms})");
    });

    public void testMtu(string host) => _ = Task.Run(() =>
    {
        var rows = new List<object>(); int best = 0;
        foreach (var mtu in new[] { 576, 1000, 1200, 1280, 1300, 1350, 1400, 1420, 1440, 1450, 1460, 1472, 1480, 1492, 1500 })
        {
            var vals = Enumerable.Range(0, 3).Select(_ => WindowsNetworkService.Ping(host, mtu - 28, true)).ToArray();
            var ok = vals.Where(v => v >= 0).ToArray();
            rows.Add(new { mtu, min = ok.Length > 0 ? ok.Min().ToString() : "—", avg = ok.Length > 0 ? Math.Round(ok.Average()).ToString() : "—", max = ok.Length > 0 ? ok.Max().ToString() : "—", loss = (3 - ok.Length) * 100 / 3 });
            if (ok.Length == 3) best = mtu;
        }
        Js($"window.mtuCb({Q(host)},{Q(rows)},{best})");
    });

    public void packetLoss(string host, object requestedCount) => _ = Task.Run(async () =>
    {
        int count = Convert.ToInt32(requestedCount);
        int sent = count is 30 or 40 or 50 ? count : 20, received = 0;
        var times = new List<long>();
        for (int i = 0; i < sent; i++)
        {
            long value = WindowsNetworkService.Ping(host, 32, false);
            if (value >= 0) { received++; times.Add(value); }
            await Task.Delay(150);
        }
        int lost = sent - received;
        Js($"window.packetCb({Q(host)},{sent},{received},{lost},{(times.Count > 0 ? times.Min() : 0)},{(times.Count > 0 ? Math.Round(times.Average()) : 0)},{(times.Count > 0 ? times.Max() : 0)})");
    });

    public void speedTest() => _ = Task.Run(async () =>
    {
        double? down = null, up = null;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using (var response = await client.GetAsync("https://speed.cloudflare.com/__down?bytes=5000000", HttpCompletionOption.ResponseHeadersRead))
            using (var stream = await response.Content.ReadAsStreamAsync())
            {
                response.EnsureSuccessStatusCode(); byte[] buffer = new byte[32768]; long bytes = 0; int n;
                while ((n = await stream.ReadAsync(buffer)) > 0) bytes += n;
                down = bytes * 8d / sw.Elapsed.TotalSeconds / 1_000_000d;
            }
            var data = new byte[1_000_000]; Random.Shared.NextBytes(data);
            sw.Restart(); using var content = new ByteArrayContent(data);
            using var upload = await client.PostAsync("https://speed.cloudflare.com/__up", content);
            upload.EnsureSuccessStatusCode(); up = data.Length * 8d / sw.Elapsed.TotalSeconds / 1_000_000d;
        }
        catch { }
        string d = down.HasValue ? down.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "null";
        string u = up.HasValue ? up.Value.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "null";
        string msg = down.HasValue ? "Cloudflare speed test completed" : "Speed test failed; check internet connection";
        Js($"window.speedCb({d},{u},{Q(msg)})");
    });

    public void scanDevices() => _ = Task.Run(async () =>
    {
        var list = new System.Collections.Concurrent.ConcurrentBag<object>();
        string? local = WindowsNetworkService.GetLocalIPv4();
        if (local != null)
        {
            string prefix = local[..(local.LastIndexOf('.') + 1)];
            using var gate = new SemaphoreSlim(48);
            var tasks = Enumerable.Range(1, 254).Select(async i =>
            {
                await gate.WaitAsync();
                try
                {
                    string ip = prefix + i;
                    using var ping = new System.Net.NetworkInformation.Ping();
                    var reply = await ping.SendPingAsync(ip, 450);
                    if (reply.Status == System.Net.NetworkInformation.IPStatus.Success)
                        list.Add(new { ip, name = "Device" });
                }
                catch { }
                finally { gate.Release(); }
            });
            await Task.WhenAll(tasks);
        }
        Js($"window.devicesCb({Q(list.OrderBy(x => x.ToString()).ToArray())})");
    });

    public void checkLocationServices() => Js("window.locationServicesCb(true)");
    public void getCurrentDns() => _ = Task.Run(() => Js($"window.currentDnsCb({Q(network.GetCurrentDns())})"));
    public void wifiInfo() => _ = Task.Run(() => Js($"window.wifiCb({Q(network.GetWifiInfo())})"));
    public void scanWifiSpectrum() => _ = Task.Run(() => Js($"window.spectrumCb({Q(network.ScanWifi())})"));

    public void shareText(string text)
    {
        form.RunOnUi(() =>
        {
            try { Clipboard.SetText(text ?? ""); MessageBox.Show(form, "تم نسخ التقرير إلى الحافظة.", "WIFI Analyst", MessageBoxButtons.OK, MessageBoxIcon.Information); }
            catch (Exception ex) { MessageBox.Show(form, ex.Message, "WIFI Analyst", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        });
    }

    public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
}
