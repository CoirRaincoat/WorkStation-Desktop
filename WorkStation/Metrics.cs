using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WorkStation;

// One instance on the UI thread. Watch receives the union of all visible cards.
internal sealed class Metrics : IDisposable
{
    private const string Missing = "—";
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _local = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _quota = new();
    private bool _memory, _network, _magpie, _cpu, _disposed, _sampling;
    private (ulong Idle, ulong Kernel, ulong User, DateTime Stamp)? _cpuBase;
    private string _adapterId = "";
    private Dictionary<string, Speed> _speeds = new(StringComparer.OrdinalIgnoreCase);
    private HttpClient? _http;
    private CancellationTokenSource? _request;
    private DateTimeOffset _nextQuota;
    private DateTimeOffset? _lastRead;
    private long _lastQuotaStart;
    private int _magpiePort = 3425, _failures;
    private QuotaReadings _quotas = new();

    internal event Action? Changed;
    internal ClashParty Proxy { get; } = new();
    internal double CpuPercent { get; private set; } = double.NaN;
    internal double RamUsedGiB { get; private set; } = double.NaN;
    internal double RamTotalGiB { get; private set; } = double.NaN;
    internal double RamPercent { get; private set; } = double.NaN;
    internal double DownMBs => SpeedFor(_adapterId).Down;
    internal double UpMBs => SpeedFor(_adapterId).Up;
    internal (double Down, double Up) SpeedFor(string adapterId) =>
        _speeds.TryGetValue(adapterId ?? "", out var speed) ? (speed.Down, speed.Up) : (double.NaN, double.NaN);
    internal string Balance => BalanceFor("");
    internal string Codex => QuotaFor("");
    internal string[] BalanceSources => _quotas.BalanceSources;
    internal string[] WindowNames => _quotas.WindowNames;
    internal string BalanceFor(string source) => _quotas.Balances.GetValueOrDefault(source ?? "").Value ?? Missing;
    internal string QuotaFor(string window) => _quotas.Windows.GetValueOrDefault(window ?? "").Value ?? Missing;
    internal string BalanceDetail(string source) => Detail(_quotas.Balances.GetValueOrDefault(source ?? "").Info);
    internal string QuotaDetail(string window) => Detail(_quotas.Windows.GetValueOrDefault(window ?? "").Info);
    internal string MagpieStatus { get; private set; } = "未读取";

    private string Detail(string? info) => (info ?? "暂无对应读数") + "\nMagpie · " + MagpieStatus;

    internal Metrics()
    {
        Proxy.Changed += () => Changed?.Invoke();
        _local.Tick += (_, _) => Sample(_memory, _network, _cpu);
        _quota.Tick += (_, _) => ScheduleQuota();
        SystemEvents.PowerModeChanged += PowerChanged;
    }

    private void PowerChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        _ = _ui.InvokeAsync(() =>
        {
            if (_disposed) return;
            if (_magpie)
            {
                _nextQuota = default;
                ScheduleQuota();
            }
            if (_cpu || _network)
            {
                _cpuBase = null;
                if (_network) SelectAdapters(_speeds.Keys, reset: true);
                CpuPercent = double.NaN;
                Sample(false, _network, _cpu);
                Changed?.Invoke();
            }
        });
    }

    internal void Watch(bool memory, bool network, bool magpie, bool cpu = false, string adapterId = "",
        int magpiePort = 3425, IEnumerable<string>? adapterIds = null)
    {
        _ui.VerifyAccess();
        if (_disposed) return;
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (network)
        {
            if (adapterIds == null) wanted.Add(adapterId ?? "");
            else foreach (string id in adapterIds) wanted.Add(id ?? "");
        }
        network = wanted.Count != 0;
        bool networkChanged = !wanted.SetEquals(_speeds.Keys);
        bool primaryChanged = !string.Equals(adapterId, _adapterId, StringComparison.OrdinalIgnoreCase);
        bool portChanged = magpiePort != _magpiePort;
        if (!portChanged && !networkChanged && !primaryChanged && (memory, magpie, cpu) == (_memory, _magpie, _cpu)) return;
        bool startMemory = memory && !_memory, startCpu = cpu && !_cpu;
        bool quotaChanged = magpie != _magpie || portChanged;
        _adapterId = adapterId ?? "";
        if (networkChanged) SelectAdapters(wanted);
        if (!memory) RamUsedGiB = RamTotalGiB = RamPercent = double.NaN;
        if (!cpu) { _cpuBase = null; CpuPercent = double.NaN; }
        (_memory, _network, _magpie, _cpu) = (memory, network, magpie, cpu);
        _local.IsEnabled = memory || network || cpu;
        if (quotaChanged)
        {
            if (portChanged)
            {
                _magpiePort = magpiePort;
                _quotas = new QuotaReadings();
                _nextQuota = default;
                _lastRead = null;
                _lastQuotaStart = _failures = 0;
                MagpieStatus = magpiePort is < 1 or > 65535 ? "端口无效" : "未读取";
            }
            if (!magpie || portChanged) CancelQuota();
            if (magpie) ScheduleQuota();
        }
        Sample(startMemory, network && networkChanged, startCpu, prime: true);
        if (portChanged || networkChanged || primaryChanged) Changed?.Invoke();
    }

    private void Sample(bool memory, bool network, bool cpu = false, bool prime = false)
    {
        if (network && !_sampling)
        {
            _sampling = true;
            _ = SampleNetworkAsync(_speeds, prime);
        }
        if (!memory && !cpu) return;
        var before = (Math.Round(RamUsedGiB, 2), RamTotalGiB, Math.Round(RamPercent, 1), Math.Round(CpuPercent, 1));
        if (cpu) CpuPercent = ReadCpu();
        if (memory) ReadMemory();
        if (!before.Equals((Math.Round(RamUsedGiB, 2), RamTotalGiB, Math.Round(RamPercent, 1), Math.Round(CpuPercent, 1))))
            Changed?.Invoke();
    }

    private double ReadCpu()
    {
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            _cpuBase = null;
            return double.NaN;
        }
        var previous = _cpuBase;
        var now = DateTime.UtcNow;
        _cpuBase = (idle, kernel, user, now);
        if (previous is not { } p || (now - p.Stamp).TotalSeconds is <= 0 or > 5 ||
            idle < p.Idle || kernel < p.Kernel || user < p.User) return double.NaN;
        // GetSystemTimes includes idle in kernel time.
        double total = (double)(kernel - p.Kernel) + (user - p.User);
        double inactive = idle - p.Idle;
        return total > 0 && inactive <= total ? 100 * (total - inactive) / total : double.NaN;
    }

    private void ReadMemory()
    {
        var state = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref state) && state.Total > 0 && state.Available <= state.Total)
        {
            RamTotalGiB = state.Total / 1073741824d;
            RamUsedGiB = (state.Total - state.Available) / 1073741824d;
            RamPercent = 100 * RamUsedGiB / RamTotalGiB;
        }
        else RamUsedGiB = RamTotalGiB = RamPercent = double.NaN;
    }

    private readonly record struct Counters(uint Index, ulong Luid, ulong Received, ulong Sent, long Stamp, long Selected);
    private readonly record struct Speed(Counters? Sample, double Down, double Up);

    // Published dictionaries are immutable. A new subscription keeps baselines for cards still in use.
    private void SelectAdapters(IEnumerable<string> ids, bool reset = false)
    {
        var next = new Dictionary<string, Speed>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
            next[id] = !reset && _speeds.TryGetValue(id, out var old) ? old : new(null, double.NaN, double.NaN);
        _speeds = next;
    }

    private async Task SampleNetworkAsync(Dictionary<string, Speed> previous, bool prime)
    {
        bool changed = false;
        var next = new Dictionary<string, Speed>(previous.Count, previous.Comparer);
        await Task.Run(() =>
        {
            // Read the automatic route first, so a pinned card for that NIC can reuse its counters.
            Counters? automatic = previous.TryGetValue("", out var route) && (!prime || route.Sample == null)
                ? ReadAutomatic(route.Sample) : null;
            foreach (var (id, old) in previous)
            {
                if (prime && old.Sample != null) { next[id] = old; continue; }
                var current = id.Length == 0 ? automatic : ReadSelected(id, automatic);
                var speed = Calculate(old.Sample, current);
                next[id] = speed;
                changed |= !Math.Round(old.Down, 3).Equals(Math.Round(speed.Down, 3)) ||
                           !Math.Round(old.Up, 3).Equals(Math.Round(speed.Up, 3));
            }
        }).ConfigureAwait(false);
        _ = _ui.InvokeAsync(() =>
        {
            _sampling = false;
            if (_disposed || !_network) return;
            if (_speeds != previous) { Sample(false, true, prime: true); return; }
            _speeds = next;
            if (changed) Changed?.Invoke();
        });
    }

    private static Speed Calculate(Counters? previous, Counters? current)
    {
        if (previous is { } a && current is { } b && a.Luid == b.Luid &&
            b.Received >= a.Received && b.Sent >= a.Sent)
        {
            double seconds = Stopwatch.GetElapsedTime(a.Stamp, b.Stamp).TotalSeconds;
            if (seconds is > 0 and <= 5)
                return new(b, (b.Received - a.Received) / (seconds * 1_000_000), (b.Sent - a.Sent) / (seconds * 1_000_000));
        }
        return new(current, double.NaN, double.NaN);
    }

    internal static (string Id, string Name)[] Adapters()
    {
        NetworkInterface[] adapters;
        try { adapters = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return []; }
        var list = new List<(string, string)>();
        foreach (var nic in adapters)
            if (ResolveAdapter(nic.Id, out var row) && Physical(ref row))
                list.Add((nic.Id, row.Status == 1 ? nic.Name : nic.Name + "（未连接）"));
        return list.ToArray();
    }

    // An interface index can be reassigned. Resolve the selected GUID without enumerating adapters on each tick.
    private static bool ResolveAdapter(string id, out IfRow row)
    {
        row = default;
        return Guid.TryParse(id, out var guid) && ConvertInterfaceGuidToLuid(in guid, out row.Luid) == 0;
    }

    private static bool Physical(ref IfRow row) => GetIfEntry2(ref row) == 0 && (row.Flags & 1) != 0;

    private static Counters? ReadSelected(string id, Counters? automatic)
    {
        if (!ResolveAdapter(id, out var selected)) return null;
        if (selected.Luid == automatic?.Luid) return automatic;
        if (!Physical(ref selected) || selected.Status != 1) return null;
        long stamp = Stopwatch.GetTimestamp();
        return new(selected.Index, selected.Luid, selected.Received, selected.Sent, stamp, stamp);
    }

    private static Counters? ReadAutomatic(Counters? previous)
    {
        static Counters? Read(uint index, long selected)
        {
            var row = new IfRow { Index = index };
            if (index == 0 || !Physical(ref row) || row.Status != 1)
                return null; // IfOperStatusUp and HardwareInterface
            return new(index, row.Luid, row.Received, row.Sent, Stopwatch.GetTimestamp(), selected);
        }

        if (previous is { } last && Stopwatch.GetElapsedTime(last.Selected).TotalSeconds < 15 &&
            Read(last.Index, last.Selected) is { } cached) return cached;

        long now = Stopwatch.GetTimestamp();
        // Local routing-table lookup for TEST-NET-1 (192.0.2.1). Sends no traffic.
        if (GetBestInterface(0x010200C0, out uint best) == 0 && Read(best, now) is { } direct)
            return direct;

        // If a TUN owns the route, pick one hardware adapter with a gateway.
        NetworkInterface[] adapters;
        try { adapters = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return null; }
        foreach (var nic in adapters)
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            try
            {
                var ip = nic.GetIPProperties();
                if (ip.GatewayAddresses.Count == 0) continue;
                int index = nic.Supports(NetworkInterfaceComponent.IPv4)
                    ? ip.GetIPv4Properties()?.Index ?? 0 : ip.GetIPv6Properties()?.Index ?? 0;
                if (Read((uint)index, now) is { } physical) return physical;
            }
            catch (NetworkInformationException) { continue; } // Adapter disappeared during enumeration.
        }
        return null;
    }

    internal void RefreshQuota()
    {
        _ui.VerifyAccess();
        if (_disposed || !_magpie || _request != null || _magpiePort is < 1 or > 65535 ||
            _lastQuotaStart != 0 && Stopwatch.GetElapsedTime(_lastQuotaStart).TotalSeconds < 5) return;
        _nextQuota = default;
        MagpieStatus = "正在刷新…";
        ScheduleQuota();
        Changed?.Invoke();
    }

    private void CancelQuota()
    {
        _quota.Stop();
        var old = _request;
        _request = null;
        old?.Cancel();
        old?.Dispose();
    }

    private void ScheduleQuota()
    {
        _quota.Stop();
        if (!_magpie || _disposed || _magpiePort is < 1 or > 65535 || _request != null) return;
        var now = DateTimeOffset.UtcNow;
        // Expiry or a window reset can change the label without a new HTTP request.
        if (_quotas.NextChange <= now)
        {
            _quotas.Format(now);
            Changed?.Invoke();
        }
        if (_nextQuota > now)
        {
            var next = _nextQuota < _quotas.NextChange ? _nextQuota : _quotas.NextChange;
            _quota.Interval = next - now;
            _quota.Start();
            return;
        }
        _http ??= new HttpClient(new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false
        }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        _lastQuotaStart = Stopwatch.GetTimestamp();
        _request = new CancellationTokenSource();
        _ = FetchQuotaAsync(_http, _magpiePort, _request);
    }

    private async Task FetchQuotaAsync(HttpClient client, int port, CancellationTokenSource request)
    {
        QuotaReadings? reading = null;
        string failure = "数据格式异常";
        try
        {
            var bytes = await client.GetByteArrayAsync($"http://127.0.0.1:{port}/v1/magpie/quotas", request.Token)
                .ConfigureAwait(false);
            using var json = JsonDocument.Parse(bytes);
            reading = QuotaReadings.Parse(json.RootElement);
        }
        catch (OperationCanceledException) { failure = "读取超时"; }
        catch (HttpRequestException) { failure = "未连接"; }
        catch (JsonException) { }
        catch (InvalidOperationException) { } // Invalid UTF-8 in a JSON string.

        _ = _ui.InvokeAsync(() =>
        {
            // A port switch or a hidden card can retire this request while it is parsing.
            if (_request != request) return;
            _request = null;
            request.Dispose();
            var now = DateTimeOffset.UtcNow;
            if (reading != null)
            {
                _quotas = reading;
                _lastRead = now;
                _failures = 0;
                MagpieStatus = reading.Status;
                _nextQuota = now.AddMinutes(2);
            }
            else
            {
                _quotas.Format(now, failed: true);
                MagpieStatus = _lastRead is { } t ? $"{failure} · 上次读取 {t.ToLocalTime():MM/dd HH:mm}" : failure;
                _failures = Math.Min(_failures + 1, 5);
                _nextQuota = now.AddSeconds(Math.Min(300, 30 << (_failures - 1)));
            }
            ScheduleQuota();
            Changed?.Invoke();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        SystemEvents.PowerModeChanged -= PowerChanged;
        Proxy.Dispose();
        _local.Stop();
        CancelQuota();
        _http?.Dispose();
        Changed = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Total, Available, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, Extended;
    }

    // MIB_IF_ROW2, Windows SDK netioapi.h. Reserve the full native buffer, omit names and other counters.
    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    private struct IfRow
    {
        [FieldOffset(0)] public ulong Luid;
        [FieldOffset(8)] public uint Index;
        [FieldOffset(1152)] public byte Flags;
        [FieldOffset(1156)] public uint Status;
        [FieldOffset(1208)] public ulong Received;
        [FieldOffset(1280)] public ulong Sent;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("iphlpapi.dll")]
    private static extern uint ConvertInterfaceGuidToLuid(in Guid guid, out ulong luid);
    [DllImport("iphlpapi.dll")]
    private static extern uint GetIfEntry2(ref IfRow row);
    [DllImport("iphlpapi.dll")]
    private static extern uint GetBestInterface(uint destination, out uint index);
}
