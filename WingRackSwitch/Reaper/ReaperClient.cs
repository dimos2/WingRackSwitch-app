using System.Net;
using System.Net.Sockets;
using WingRackSwitch.Osc;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Reaper;

/// <summary>
/// REAPER's OSC control surface (Preferences → Control/OSC/web → OSC, pattern "Default"): commands
/// go to REAPER's listen port, its feedback comes back to ours. Events fire on the network thread.
/// </summary>
public sealed class ReaperClient : IDisposable
{
    // Windows reports ICMP "port unreachable" as WSAECONNRESET on the next receive; turn that off.
    const int SioUdpConnReset = unchecked((int)0x9800000C);

    readonly object _lock = new();
    UdpClient? _udp;
    IPEndPoint? _target;
    CancellationTokenSource? _cts;
    bool _heard;

    public event Action<OscMessage>? MessageReceived;
    public event Action<string, LinkState>? StatusChanged;

    public bool IsRunning
    {
        get
        {
            lock (_lock) return _udp != null;
        }
    }

    /// <summary>Sends to <paramref name="ip"/>:<paramref name="sendPort"/>, listens on <paramref name="listenPort"/> (REAPER's "device port" setting).</summary>
    public void Start(string ip, int sendPort, int listenPort)
    {
        Stop();
        if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
        {
            StatusChanged?.Invoke(L("неверный IP-адрес", "invalid IP address"), LinkState.Error);
            return;
        }
        UdpClient udp;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, listenPort));
            if (OperatingSystem.IsWindows())
                udp.Client.IOControl(SioUdpConnReset, new byte[4], null);
        }
        catch (SocketException ex)
        {
            StatusChanged?.Invoke(L($"порт {listenPort} занят: {ex.Message}", $"port {listenPort} is busy: {ex.Message}"), LinkState.Error);
            return;
        }
        var cts = new CancellationTokenSource();
        lock (_lock)
        {
            _udp = udp;
            _target = new IPEndPoint(address, sendPort);
            _cts = cts;
            _heard = false;
        }
        _ = ReceiveLoopAsync(udp, cts.Token);
        StatusChanged?.Invoke(L("ожидание REAPER…", "waiting for REAPER…"), LinkState.Waiting);
    }

    public void Stop()
    {
        bool was;
        lock (_lock)
        {
            was = _udp != null;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _udp?.Dispose();
            _udp = null;
            _target = null;
        }
        if (was) StatusChanged?.Invoke(L("отключено", "disconnected"), LinkState.Off);
    }

    public void Send(byte[] packet)
    {
        UdpClient? udp;
        IPEndPoint? target;
        lock (_lock)
        {
            udp = _udp;
            target = _target;
        }
        if (udp == null || target == null) return;
        try
        {
            udp.Send(packet, packet.Length, target);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException ex)
        {
            StatusChanged?.Invoke(L("ошибка отправки: ", "send error: ") + ex.Message, LinkState.Error);
        }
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
            // REAPER packs its feedback into bundles.
            foreach (var msg in OscMessage.DecodePacket(r.Buffer))
            {
                if (!_heard)
                {
                    _heard = true;
                    StatusChanged?.Invoke(L("на связи", "connected"), LinkState.Online);
                }
                MessageReceived?.Invoke(msg);
            }
        }
    }

    public void Dispose() => Stop();
}

/// <summary>What the WING buttons ask of REAPER.</summary>
public enum ReaperCommand
{
    Play,
    Stop,
    Record,
    Marker,
    PrevMarker,
    NextMarker,
}

public static class ReaperCommands
{
    /// <summary>REAPER actions (Action List IDs) for the marker commands and "unarm all".</summary>
    public const int InsertMarker = 40157;
    public const int PreviousMarker = 40172;
    public const int NextMarker = 40173;
    public const int UnarmAll = 40491;

    /// <summary>Transport takes a float 1, an action its id as an int: the arms are typed apart so the id stays an int.</summary>
    public static (string Address, object Arg) Message(ReaperCommand c) => c switch
    {
        ReaperCommand.Play => ("/play", (object)1f),
        ReaperCommand.Stop => ("/stop", (object)1f),
        ReaperCommand.Record => ("/record", (object)1f),
        ReaperCommand.Marker => ("/action", (object)InsertMarker),
        ReaperCommand.PrevMarker => ("/action", (object)PreviousMarker),
        _ => ("/action", (object)NextMarker),
    };

    /// <summary>The label on the WING button.</summary>
    public static string ButtonLabel(ReaperCommand c) => c switch
    {
        ReaperCommand.Play => "PLAY",
        ReaperCommand.Stop => "STOP",
        ReaperCommand.Record => "REC",
        ReaperCommand.Marker => "+",
        ReaperCommand.PrevMarker => "<",
        _ => ">",
    };

    public static string Title(ReaperCommand c) => c switch
    {
        ReaperCommand.Play => "Play",
        ReaperCommand.Stop => "Stop",
        ReaperCommand.Record => "Record",
        ReaperCommand.Marker => L("Маркер", "Marker"),
        ReaperCommand.PrevMarker => L("Предыдущий маркер", "Previous marker"),
        _ => L("Следующий маркер", "Next marker"),
    };
}
