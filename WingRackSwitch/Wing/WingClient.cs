using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using WingRackSwitch.Osc;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Wing;

public sealed record WingInfo(string Ip, string Name, string Model, string Serial, string Firmware)
{
    public override string ToString() => $"{Ip} — {Name} ({Model}, FW {Firmware})";

    /// <summary>Parses "WING,ip,name,model,serial,firmware" (discovery reply and "/?" reply).</summary>
    public static WingInfo? Parse(string s)
    {
        var p = s.TrimEnd('\0').Split(',');
        if (p.Length < 6 || p[0] != "WING") return null;
        return new WingInfo(p[1], p[2], p[3], p[4], string.Join(",", p.Skip(5)));
    }
}

/// <summary>
/// OSC client for Behringer WING (UDP 2223). Keeps an OSC subscription ("/*s") alive so that
/// every parameter change on the console is pushed to us.
/// </summary>
public sealed class WingClient : IDisposable
{
    public const int DiscoveryPort = 2222;
    public const int OscPort = 2223;

    // Windows reports ICMP "port unreachable" as WSAECONNRESET on the next receive; turn that off.
    const int SioUdpConnReset = unchecked((int)0x9800000C);

    /// <summary>A "/?" answered later than this is written to the log: on a LAN it takes a few ms.</summary>
    const long SlowProbeMs = 250;

    UdpClient? _udp;
    IPEndPoint? _wing;
    CancellationTokenSource? _cts;
    System.Threading.Timer? _renew;
    System.Threading.Timer? _check;
    int _renewMs;
    /// <summary>When the oldest "/?" still unanswered was sent (<see cref="Environment.TickCount64"/>); 0 when none is.</summary>
    long _probeSentMs;
    volatile bool _alive;
    string _status = "";
    BurstMeter _bursts = new();

    public event Action<OscMessage>? MessageReceived;
    public event Action<string>? StatusChanged;

    /// <summary>Link quality notes for the log (in Russian, as the rest of it): slow "/?" answers and messages arriving in bursts.</summary>
    public event Action<string>? Diagnostic;

    /// <summary>The console answered (first time, or again after it went silent).</summary>
    public event Action<WingInfo?>? Connected;

    public bool IsRunning => _udp != null;
    public string Status => _status;
    public LinkState State { get; private set; }

    public void Start(IPAddress ip, int port, int renewMs)
    {
        Stop();
        _wing = new IPEndPoint(ip, port);
        _renewMs = renewMs;
        _probeSentMs = 0;
        _alive = false;
        _bursts = new BurstMeter();
        // Ephemeral local port: WING answers and pushes subscription data to the sender port.
        _udp = new UdpClient(0);
        if (OperatingSystem.IsWindows())
            _udp.Client.IOControl(SioUdpConnReset, new byte[4], null);
        _cts = new CancellationTokenSource();
        _ = ReceiveLoopAsync(_udp, _cts.Token);
        SetStatus(L("ожидание ответа…", "waiting for a reply…"), LinkState.Waiting);
        // A subscription dies after 10 s, so renew a bit earlier.
        _renew = new System.Threading.Timer(_ => Renew(), null, 0, renewMs);
        _check = new System.Threading.Timer(_ => CheckProbe(), null, 1000, 1000);
    }

    public void Stop()
    {
        _renew?.Dispose();
        _renew = null;
        _check?.Dispose();
        _check = null;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _udp?.Dispose();
        _udp = null;
        if (_wing != null) SetStatus(L("отключено", "disconnected"), LinkState.Off);
        _wing = null;
    }

    public void Send(byte[] packet)
    {
        var udp = _udp;
        var wing = _wing;
        if (udp == null || wing == null) return;
        try
        {
            udp.Send(packet, packet.Length, wing);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException ex)
        {
            SetStatus(L("ошибка отправки: ", "send error: ") + ex.Message, LinkState.Error);
        }
    }

    void Renew()
    {
        // "/?" doubles as a liveness probe: WING always answers it.
        Interlocked.CompareExchange(ref _probeSentMs, Environment.TickCount64, 0);
        Send(OscMessage.EncodeBare("/?"));
        Send(OscMessage.EncodeBare("/*s"));
    }

    /// <summary>A "/?" left unanswered until the next one is due (plus a second) means the console is gone.</summary>
    void CheckProbe()
    {
        long sent = Volatile.Read(ref _probeSentMs);
        if (!_alive || sent == 0 || Environment.TickCount64 - sent <= _renewMs + 1000) return;
        _alive = false;
        SetStatus(L("нет ответа", "no reply"), LinkState.Waiting);
    }

    async Task ReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try
            {
                r = await udp.ReceiveAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            var msg = OscMessage.TryDecode(r.Buffer);
            if (msg == null) continue;
            if (_bursts.Add(msg.Address, Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency) is { } burst)
                Diagnostic?.Invoke(burst);

            // FW 3.x answers "/?" under the address "/*", so match the reply by both.
            if (msg.Address is "/?" or "/*")
            {
                long sent = Interlocked.Exchange(ref _probeSentMs, 0);
                long wait = Environment.TickCount64 - sent;
                if (sent != 0 && wait > SlowProbeMs && _alive)
                    Diagnostic?.Invoke($"ответ на /? через {wait} мс");
                var info = msg.PrimaryValue is { } s ? WingInfo.Parse(s) : null;
                SetStatus(info != null ? L($"подключено — {info.Name}, FW {info.Firmware}", $"connected — {info.Name}, FW {info.Firmware}") : L("подключено", "connected"), LinkState.Online);
                if (!_alive)
                {
                    _alive = true;
                    Connected?.Invoke(info);
                }
                continue;
            }
            MessageReceived?.Invoke(msg);
        }
    }

    void SetStatus(string s, LinkState state)
    {
        if (s == _status && state == State) return;
        _status = s;
        State = state;
        StatusChanged?.Invoke(s);
    }

    public static async Task<List<WingInfo>> DiscoverAsync(TimeSpan timeout)
    {
        var found = new Dictionary<string, WingInfo>();
        using var udp = new UdpClient(0) { EnableBroadcast = true };
        if (OperatingSystem.IsWindows())
            udp.Client.IOControl(SioUdpConnReset, new byte[4], null);

        var probe = Encoding.ASCII.GetBytes("WING?");
        foreach (var bcast in BroadcastAddresses().Distinct())
        {
            try
            {
                await udp.SendAsync(probe, probe.Length, new IPEndPoint(bcast, DiscoveryPort));
            }
            catch (SocketException)
            {
            }
        }

        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var r = await udp.ReceiveAsync(cts.Token);
                var info = WingInfo.Parse(Encoding.ASCII.GetString(r.Buffer));
                if (info != null) found[info.Ip] = info;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
            }
        }
        return found.Values.ToList();
    }

    // The limited broadcast only leaves through the default interface on multi-NIC machines,
    // so also probe each interface's directed broadcast address.
    static IEnumerable<IPAddress> BroadcastAddresses()
    {
        yield return IPAddress.Broadcast;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address))
                    continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                var b = new byte[4];
                for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                yield return new IPAddress(b);
            }
        }
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Finds messages arriving in a burst, several values of one address within a millisecond or two,
/// as when Wi-Fi power saving holds packets back and delivers them together.
/// </summary>
public sealed class BurstMeter
{
    /// <summary>Messages this close together belong to one burst.</summary>
    const double GapMs = 2;
    const int MinCount = 10;

    readonly HashSet<string> _addresses = new(StringComparer.Ordinal);
    double _start;
    double _last = double.NegativeInfinity;
    double _quietBefore;
    int _count;
    bool _repeats;

    /// <summary>Counts a message arriving at <paramref name="nowMs"/>; returns a note for the log when it ends a burst.</summary>
    public string? Add(string address, double nowMs)
    {
        double previous = _last;
        _last = nowMs;
        if (nowMs - previous <= GapMs)
        {
            _count++;
            if (!_addresses.Add(address)) _repeats = true;
            return null;
        }
        double length = previous - _start;
        string? note = _count >= MinCount && _repeats
            ? $"пачка: {_count} сообщений за {length:0} мс, адреса повторяются; до неё тишина {_quietBefore:0} мс"
            : null;
        _start = nowMs;
        _quietBefore = double.IsNegativeInfinity(previous) ? 0 : nowMs - previous;
        _count = 1;
        _repeats = false;
        _addresses.Clear();
        _addresses.Add(address);
        return note;
    }
}

/// <summary>
/// WING sometimes sends a message twice in the same millisecond ("selidx", "$active"); the second
/// copy must not open the rack or recall the snapshot again.
/// </summary>
public sealed class RepeatFilter
{
    /// <summary>The same value of the same address this soon after is a copy, not a new press.</summary>
    public const long WindowMs = 20;

    readonly Dictionary<string, (string Value, long At)> _last = new(StringComparer.Ordinal);

    /// <summary>True when this is a copy of the message just before it at the same address.</summary>
    public bool IsRepeat(string address, string value, long nowMs)
    {
        bool repeat = _last.TryGetValue(address, out var last) && last.Value == value && nowMs - last.At <= WindowMs;
        _last[address] = (value, nowMs);
        return repeat;
    }
}
