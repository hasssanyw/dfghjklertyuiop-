using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WIFIAnalyst.Windows;

public sealed class WindowsNetworkService
{
    private sealed record DnsBackup(string InterfaceName, string[] Servers, string SelectedDns);
    public sealed record DnsState(bool Active, string? Dns);
    private static string StateDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WIFI Analyst");
    private static string BackupPath => Path.Combine(StateDirectory, "dns-backup.json");

    public static long TestDns(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork) return -1;
        byte[] q = BuildDnsQuery(); byte[] buffer = new byte[1500];
        try
        {
            using var socket = new UdpClient(AddressFamily.InterNetwork); socket.Client.ReceiveTimeout = 2500;
            var sw = Stopwatch.StartNew(); socket.Send(q, q.Length, new IPEndPoint(address, 53));
            var remote = new IPEndPoint(IPAddress.Any, 0); var response = socket.Receive(ref remote);
            if (response.Length < 12 || response[0] != q[0] || response[1] != q[1] || (response[2] & 0x80) == 0 || (response[3] & 0x0f) != 0) return -1;
            return sw.ElapsedMilliseconds;
        }
        catch { return -1; }
    }

    private static byte[] BuildDnsQuery()
    {
        var q = new List<byte> { 0x4a, 0x21, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 };
        foreach (var label in "example.com".Split('.')) { var bytes = System.Text.Encoding.ASCII.GetBytes(label); q.Add((byte)bytes.Length); q.AddRange(bytes); }
        q.AddRange(new byte[] { 0, 0, 1, 0, 1 }); return q.ToArray();
    }

    public static long Ping(string host, int payload, bool dontFragment)
    {
        try
        {
            var args = $"-n 1 -w 2200 -l {Math.Clamp(payload, 0, 65000)} {(dontFragment ? "-f " : "")}{Quote(host)}";
            var output = Run("ping.exe", args, 5000);
            if (output.ExitCode != 0) return -1;
            var match = Regex.Match(output.Text, @"time\s*[=<]\s*([0-9.]+)\s*ms", RegexOptions.IgnoreCase);
            if (match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var ms)) return Math.Max(1, (long)Math.Round(ms));
            return output.Text.Contains("TTL=", StringComparison.OrdinalIgnoreCase) ? 1 : -1;
        }
        catch { return -1; }
    }

    public string GetCurrentDns()
    {
        var adapter = GetActiveAdapter();
        return adapter?.GetIPProperties().DnsAddresses.FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork)?.ToString() ?? "";
    }

    public DnsState GetDnsState()
    {
        try
        {
            if (!File.Exists(BackupPath)) return new(false, "");
            var backup = JsonSerializer.Deserialize<DnsBackup>(File.ReadAllText(BackupPath));
            if (backup == null) return new(false, "");
            var current = GetCurrentDns();
            return new(current == backup.SelectedDns, current);
        }
        catch { return new(false, ""); }
    }

    public void SetDns(string ip)
    {
        if (!IPAddress.TryParse(ip, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("عنوان DNS غير صالح.");
        var adapter = GetActiveAdapter() ?? throw new InvalidOperationException("لم يتم العثور على محول شبكة نشط متصل بالإنترنت.");
        string alias = adapter.Name;
        string[] old = adapter.GetIPProperties().DnsAddresses.Where(x => x.AddressFamily == AddressFamily.InterNetwork).Select(x => x.ToString()).ToArray();
        Directory.CreateDirectory(StateDirectory);
        if (!File.Exists(BackupPath))
            File.WriteAllText(BackupPath, JsonSerializer.Serialize(new DnsBackup(alias, old, ip)));
        else
        {
            var original = JsonSerializer.Deserialize<DnsBackup>(File.ReadAllText(BackupPath));
            File.WriteAllText(BackupPath, JsonSerializer.Serialize(new DnsBackup(original?.InterfaceName ?? alias, original?.Servers ?? old, ip)));
        }
        var result = Run("netsh.exe", $"interface ipv4 set dnsservers name={Quote(alias)} static {ip} primary validate=no", 15000);
        if (result.ExitCode != 0)
        {
            TryDeleteBackup();
            throw new InvalidOperationException("تعذر تغيير DNS. تحقق من صلاحيات المسؤول واسم محول الشبكة.\n" + result.Text);
        }
        FlushDns();
    }

    public void RestoreDns()
    {
        if (!File.Exists(BackupPath)) return;
        var backup = JsonSerializer.Deserialize<DnsBackup>(File.ReadAllText(BackupPath));
        if (backup == null) { TryDeleteBackup(); return; }
        if (backup.Servers.Length == 0)
        {
            var result = Run("netsh.exe", $"interface ipv4 set dnsservers name={Quote(backup.InterfaceName)} source=dhcp", 15000);
            if (result.ExitCode != 0) throw new InvalidOperationException("تعذرت إعادة إعداد DNS تلقائياً.\n" + result.Text);
        }
        else
        {
            var first = Run("netsh.exe", $"interface ipv4 set dnsservers name={Quote(backup.InterfaceName)} static {backup.Servers[0]} primary validate=no", 15000);
            if (first.ExitCode != 0) throw new InvalidOperationException("تعذرت استعادة خادم DNS السابق.\n" + first.Text);
            for (int i = 1; i < backup.Servers.Length; i++)
                Run("netsh.exe", $"interface ipv4 add dnsservers name={Quote(backup.InterfaceName)} {backup.Servers[i]} index={i + 1} validate=no", 10000);
        }
        TryDeleteBackup(); FlushDns();
    }

    public object GetWifiInfo()
    {
        var text = Run("netsh.exe", "wlan show interfaces", 8000).Text;
        string Get(string pattern, string fallback = "Unavailable") => Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value.Trim() : fallback;
        string ssid = Get(@"^\s*SSID\s*:\s*(.+)$");
        string bssid = Get(@"^\s*BSSID\s*:\s*(.+)$");
        string signal = Get(@"^\s*Signal\s*:\s*(\d+)%", "0");
        string channelText = Get(@"^\s*Channel\s*:\s*(\d+)", "0");
        string rx = Get(@"^\s*Receive rate \(Mbps\)\s*:\s*([\d.]+)", "0");
        int.TryParse(channelText, out int channel); double.TryParse(signal, out double pct); double.TryParse(rx, out double link);
        int freq = ChannelFrequency(channel);
        int rssi = pct > 0 ? (int)Math.Round(-100 + pct * 0.6) : -100;
        return new { ssid, bssid, rssi, frequency = freq, linkSpeed = (int)Math.Round(link) };
    }

    public object ScanWifi()
    {
        var current = GetWifiInfo();
        var output = Run("netsh.exe", "wlan show networks mode=bssid", 15000);
        var networks = new List<object>();
        string? ssid = null, bssid = "", auth = "", enc = ""; int signal = -100, channel = 0;
        void Add()
        {
            if (!string.IsNullOrWhiteSpace(ssid) && channel > 0)
                networks.Add(new { ssid, bssid, frequency = ChannelFrequency(channel), level = signal, channelWidth = 0, capabilities = auth + " " + enc, timestamp = 0, ageMs = 0 });
        }
        foreach (var line in output.Text.Split('\n'))
        {
            var s = line.Trim();
            var mSsid = Regex.Match(s, @"^SSID\s+\d+\s*:\s*(.*)$", RegexOptions.IgnoreCase);
            if (mSsid.Success) { Add(); ssid = mSsid.Groups[1].Value.Trim(); bssid = ""; signal = -100; channel = 0; auth = ""; enc = ""; continue; }
            var mBssid = Regex.Match(s, @"^BSSID\s+\d+\s*:\s*(.*)$", RegexOptions.IgnoreCase);
            if (mBssid.Success) { Add(); bssid = mBssid.Groups[1].Value.Trim(); signal = -100; channel = 0; continue; }
            var mSignal = Regex.Match(s, @"^Signal\s*:\s*(\d+)%", RegexOptions.IgnoreCase); if (mSignal.Success) { signal = (int)Math.Round(-100 + int.Parse(mSignal.Groups[1].Value) * .6); continue; }
            var mChannel = Regex.Match(s, @"^Channel\s*:\s*(\d+)", RegexOptions.IgnoreCase); if (mChannel.Success) { channel = int.Parse(mChannel.Groups[1].Value); continue; }
            var mAuth = Regex.Match(s, @"^Authentication\s*:\s*(.+)$", RegexOptions.IgnoreCase); if (mAuth.Success) auth = mAuth.Groups[1].Value.Trim();
            var mEnc = Regex.Match(s, @"^Encryption\s*:\s*(.+)$", RegexOptions.IgnoreCase); if (mEnc.Success) enc = mEnc.Groups[1].Value.Trim();
        }
        Add();
        return new { scanStatus = "scan_not_updated", scanMessage = networks.Count > 0 ? "Windows returned the currently available WLAN list; a fresh scan is not guaranteed by this command" : "Windows returned no readable Wi-Fi scan results", current, networks, scanCount = networks.Count, freshResults = false };
    }

    public static string? GetLocalIPv4()
    {
        var a = GetActiveAdapter();
        return a?.GetIPProperties().UnicastAddresses.FirstOrDefault(x => x.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString();
    }

    private static NetworkInterface? GetActiveAdapter() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .Where(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
        .OrderByDescending(n => n.Speed).FirstOrDefault();

    private static int ChannelFrequency(int channel)
    {
        if (channel == 14) return 2484;
        if (channel >= 1 && channel <= 13) return 2407 + channel * 5;
        if (channel >= 32 && channel <= 177) return 5000 + channel * 5;
        if (channel >= 1 && channel <= 233) return 5950 + channel * 5;
        return 0;
    }

    private static void FlushDns() { _ = Run("ipconfig.exe", "/flushdns", 10000); }
    private static void TryDeleteBackup() { try { File.Delete(BackupPath); } catch { } }
    private static string Quote(string value) => "\"" + value.Replace("\"", "") + "\"";

    private static (int ExitCode, string Text) Run(string file, string args, int timeoutMs)
    {
        using var p = new Process { StartInfo = new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        p.Start(); string stdout = p.StandardOutput.ReadToEnd(); string stderr = p.StandardError.ReadToEnd();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } throw new TimeoutException(file + " timed out"); }
        return (p.ExitCode, stdout + Environment.NewLine + stderr);
    }
}
