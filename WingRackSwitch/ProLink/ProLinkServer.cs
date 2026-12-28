using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using WingRackSwitch.Osc;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.ProLink;

/// <summary>
/// What SuperRack reports about itself; null until the first answer. <see cref="CurrentSnapshot"/>
/// indexes <see cref="Snapshots"/> (0-based), -1 when none is recalled.
/// </summary>
/// <param name="SnapshotDirty">The current snapshot differs from what was stored in it.</param>
/// <param name="IoBoxOk">Waves I/O health (NotifyIOBoxStatus).</param>
/// <param name="ServerOk">SoundGrid server health (NotifySGSStatus).</param>
/// <param name="SessionDirectory">Where SuperRack keeps sessions saved and loaded by the console (".../Integrated Sessions").</param>
/// <param name="IsLocal">SuperRack connected from this machine, so <paramref name="SessionDirectory"/> can be checked on disk.</param>
public sealed record SuperRackStatus(bool? SessionDirty, IReadOnlyList<SuperRackSnapshot>? Snapshots = null, int? CurrentSnapshot = null,
    bool? SnapshotDirty = null, bool? IoBoxOk = null, bool? ServerOk = null, string? SessionDirectory = null, bool IsLocal = false)
{
    public static readonly SuperRackStatus Unknown = new(SessionDirty: null);
}

public sealed record SuperRackSnapshot(int Index, string Name);

/// <summary>A command SuperRack refused: its name (null when the reply does not say), the error code and the text to show.</summary>
public sealed record CommandFailure(string? Command, int Code, string Message);

/// <summary>
/// A rack as SuperRack reports it. Channels are 0-based; -1 means none is assigned. Inputs: 1 mono, 2 stereo.
/// The defaults read racks saved before 2026-11-19 (they had a wrong LastInput instead).
/// </summary>
public sealed record RackInfo(int Index, string Name, int FirstInput, int Inputs = 1, int Outputs = 1, int FirstOutput = -1)
{
    /// <summary>The last input channel (0-based); equals FirstInput for a mono rack.</summary>
    [JsonIgnore]
    public int LastInput => FirstInput < 0 ? FirstInput : FirstInput + Math.Max(Inputs, 1) - 1;

    /// <summary>ShowRack addresses racks by their first input, so a rack without one cannot be opened.</summary>
    [JsonIgnore]
    public bool HasInput => FirstInput >= 0;
}

/// <summary>
/// Plays the "console" side of Waves ProLink: answers SuperRack discovery, accepts its TCP
/// connection and sends remote commands.
/// </summary>
public sealed class ProLinkServer : IDisposable
{
    public const int DiscoveryPort = 40123;
    const string Prefix = "/waves.com/remote/";
    const int MaxFrameLength = 1 << 20;
    const uint HelloParam = 500;
    const int SilenceTimeoutMs = 5000;
    /// <summary>
    /// SuperRack answers RecallSnapshot before it has switched, and GetCurrentSnapshotNumber keeps
    /// giving the old number for a while: seen live, a quick second "next" was counted from the old
    /// snapshot and skipped one. For this long after a recall only the recalled number is taken.
    /// </summary>
    internal const long RecallSettleMs = 1500;
    const int ReplyTimeoutMs = 500;
    // Loading or saving a session takes SuperRack over a second (1.4 s seen); the next command
    // must not go out before the session has changed.
    static readonly HashSet<string> SlowCommands = new(StringComparer.Ordinal) { "LoadSession", "SaveSession" };
    const int SlowReplyTimeoutMs = 10_000;
    const string TouchAndTurn = "ChangeControllerValue";

    /// <summary>
    /// Vendor id in the discovery reply (0 WAVES, 1 DiGiCo, 2 Lawo, 3 Kramer). SuperRack remembers it
    /// with the Assign; as DiGiCo it hands sessions and snapshots to the console and blocks saving them
    /// in its own window until it is restarted, so we are WAVES unless that lock is wanted.
    /// </summary>
    public const int WavesVendor = 0;
    public const int DigicoVendor = 1;
    // System status is polled this often (in 500 ms keep-alive ticks).
    const int StatusPollTicks = 4;
    // The snapshot list changes rarely: it is re-read every this many status polls.
    const int SnapshotListPolls = 5;
    // Windows reports ICMP "port unreachable" as WSAECONNRESET on the next receive; turn that off.
    const int SioUdpConnReset = unchecked((int)0x9800000C);
    // Interfaces come and go (Wi-Fi, adapters); the discovery group is joined on new ones this often.
    const int RejoinMs = 5000;
    // A SuperRack that stops reading must not block the keep-alive and command loops for long.
    const int SendTimeoutMs = 1000;

    static readonly IPAddress Group = IPAddress.Parse("ff12::7776");
    static readonly byte[] Magic = { 0, 0, 0, 1, (byte)'W', (byte)'a', (byte)'v', (byte)'e' };
    static readonly byte[] HelloHeader = { 0, 0, 0, 0, 0, 1, 0, 0 };

    internal enum FrameType : uint
    {
        Hello = 1,
        Ack = 2,
        Bye = 3,
        KeepAlive = 4,
        Osc = 5,
    }

    /// <summary>A whole frame from the TCP stream. The body of HELLO is SuperRack's name.</summary>
    internal sealed record ProLinkFrame(FrameType Type, byte[] Body);

    /// <summary>
    /// A queued command. Rack openings and plugin steps carry the rack generation they were queued
    /// under and are dropped once a newer rack opening is queued. <paramref name="SettleMs"/> is a
    /// pause after the answer before the next command goes out. <paramref name="Done"/> learns the
    /// outcome: true or false from ResultCommand, null when it was never sent or not answered.
    /// <paramref name="Then"/> gets the same outcome and returns the commands to send before any
    /// that are already waiting.
    /// </summary>
    internal sealed record Command(string Name, object[] Args, bool Quiet = false, int? RackGeneration = null, int SettleMs = 0, Action<bool?>? Done = null,
        Func<bool?, IEnumerable<Command>>? Then = null);

    // SuperRack answers NavigatePlugin before it has moved to the next slot; a step sent right
    // after the answer is counted from the old slot and lost (plugin 3 ended on 2, 28.10.2026).
    internal const int NavigateSettleMs = 60;

    // Polled requests and their answers; kept out of the monitor so it is not flooded. CPU usage is
    // no longer asked for, but a stray answer stays quiet too.
    static readonly HashSet<string> QuietNames = new(StringComparer.Ordinal)
    {
        "GetCPUUsage", "GiveCPUUsage", "GetSessionDirtyState", "GiveSessionDirtyState",
        "GetCurrentSnapshotNumber", "GiveCurrentSnapshotNumber", "GetListOfSnapshots", "GiveListOfSnapshot",
        "GetSessionDirectoryPath", "GiveSessionDirectoryPath", "GetRacksInfo", "GiveRackInfo",
    };

    readonly string _name;
    readonly byte[] _deviceId;
    readonly ConcurrentDictionary<int, TaskCompletionSource<bool>> _awaitingReply = new();
    readonly object _systemLock = new();
    Channel<Command>? _queue;
    /// <summary>The snapshot recalled last and when (see <see cref="RecallSettleMs"/>).</summary>
    sealed record RecallMark(int Index, long AtMs);
    RecallMark? _recalling;
    Socket? _udp;
    readonly object _joinLock = new();
    readonly HashSet<int> _joined = new();
    // While SuperRack is connected the group stays joined only on its interface; null = all interfaces.
    int? _pinned;
    // Interface the last discovery request came in on.
    long _lastDiscoveryScope;
    Timer? _rejoin;
    TcpListener? _tcp;
    CancellationTokenSource? _cts;
    Peer? _peer;
    int _tcpPort;
    int _nextId;
    int _rackGeneration;
    string _status = "";

    public ProLinkServer(string name, Guid deviceId)
    {
        _name = name;
        _deviceId = deviceId.ToByteArray();
    }

    public event Action<string>? StatusChanged;
    public event Action<IReadOnlyList<RackInfo>>? RacksChanged;

    /// <summary>Every OSC message in either direction (true = sent by us), for the monitor.</summary>
    public event Action<OscMessage, bool>? Traffic;

    public event Action<CommandFailure>? CommandFailed;
    public event Action<SuperRackStatus>? SystemStatusChanged;

    public IReadOnlyList<RackInfo> Racks { get; private set; } = Array.Empty<RackInfo>();
    public SuperRackStatus SystemStatus { get; private set; } = SuperRackStatus.Unknown;
    public bool IsConnected => _peer is { Ready: true };

    /// <summary>Vendor for discovery replies from now on; SuperRack applies it at the next Assign.</summary>
    public int VendorId { get; set; } = WavesVendor;
    public string Status => _status;
    public LinkState State { get; private set; }

    public void Start()
    {
        Stop();
        try
        {
            _cts = new CancellationTokenSource();
            _queue = Channel.CreateUnbounded<Command>(new UnboundedChannelOptions { SingleReader = true });
            _ = SendLoopAsync(_queue.Reader, _cts.Token);
            _tcp = new TcpListener(IPAddress.IPv6Any, 0);
            _tcp.Start();
            _tcpPort = ((IPEndPoint)_tcp.LocalEndpoint).Port;
            _udp = OpenDiscoverySocket();
            int joined = JoinGroup(_udp);
            _ = DiscoveryLoopAsync(_udp, _cts.Token);
            _ = AcceptLoopAsync(_tcp, _cts.Token);
            _rejoin = new Timer(_ => Rejoin(), null, RejoinMs, RejoinMs);
            if (joined > 0)
                SetStatus(L("ожидание SuperRack…", "waiting for SuperRack…"), LinkState.Waiting);
            else
                SetStatus(L("нет сетевых интерфейсов с IPv6", "no network interfaces with IPv6"), LinkState.Error);
        }
        catch (SocketException ex)
        {
            Stop();
            SetStatus(L($"не удалось открыть порт {DiscoveryPort}: {ex.Message}", $"could not open port {DiscoveryPort}: {ex.Message}"), LinkState.Error);
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _queue?.Writer.TryComplete();
        _queue = null;
        _rejoin?.Dispose();
        _rejoin = null;
        _udp?.Dispose();
        _udp = null;
        lock (_joinLock)
        {
            _joined.Clear();
            _pinned = null;
        }
        Interlocked.Exchange(ref _lastDiscoveryScope, 0);
        _tcp?.Stop();
        _tcp = null;
        Interlocked.Exchange(ref _peer, null)?.Dispose();
        if (Racks.Count > 0)
        {
            Racks = Array.Empty<RackInfo>();
            RacksChanged?.Invoke(Racks);
        }
        SetStatus(L("остановлен", "stopped"), LinkState.Off);
    }

    // ---------------------------------------------------------------- commands

    /// <summary>
    /// Opens the rack whose first input is <paramref name="firstInput"/>; SuperRack shows the plugin
    /// last selected in it.
    /// </summary>
    /// <remarks>
    /// Channels flicked through faster than SuperRack answers would each open a rack; only the newest
    /// selection matters, so rack openings still waiting are dropped, and so are plugin steps, which
    /// would land in the new rack.
    /// </remarks>
    public bool OpenRack(int firstInput)
    {
        var queue = _queue;
        if (!IsConnected || queue == null) return false;
        int generation = Interlocked.Increment(ref _rackGeneration);
        return queue.Writer.TryWrite(new Command("ShowRack", new object[] { firstInput }, RackGeneration: generation));
    }

    // Direction values verified against SuperRack 15.12: 0 = next slot, 1 = previous slot.
    public bool NavigatePlugin(bool next) =>
        IsConnected && _queue != null
        && _queue.Writer.TryWrite(new Command("NavigatePlugin", new object[] { next ? 0 : 1 },
            RackGeneration: Volatile.Read(ref _rackGeneration), SettleMs: NavigateSettleMs));

    internal static bool IsStale(Command command, int rackGeneration) =>
        command.RackGeneration is int g && g != rackGeneration;

    /// <summary>Touch &amp; Turn: turns the plugin control currently focused in SuperRack.</summary>
    public bool ChangeControllerValue(int delta) => SendCommand(TouchAndTurn, delta);

    /// <summary>Recalls snapshot <paramref name="index"/> (0-based, as in GetListOfSnapshots) and re-reads the current one.</summary>
    public bool RecallSnapshot(int index)
    {
        if (!SendCommand("RecallSnapshot", index)) return false;
        Volatile.Write(ref _recalling, new RecallMark(index, Environment.TickCount64));
        // Assume it worked, so a quick second press steps on from here; the re-read corrects it.
        UpdateSystemStatus(s => s with { CurrentSnapshot = index });
        _queue?.Writer.TryWrite(new Command("GetCurrentSnapshotNumber", Array.Empty<object>(), Quiet: true));
        RefreshRacks();
        return true;
    }

    /// <summary>
    /// Whether a reported current snapshot <paramref name="n"/> is taken: right after a recall
    /// SuperRack still reports the snapshot it is leaving.
    /// </summary>
    internal static bool TakeCurrentSnapshot(int n, int? recalling, long sinceRecallMs) =>
        recalling is not int target || n == target || sinceRecallMs >= RecallSettleMs;

    /// <summary>
    /// Re-reads all racks: a snapshot recall brings back the rack names stored in the snapshot,
    /// and SuperRack does not send NotifyRacksConfigChanged for it.
    /// </summary>
    void RefreshRacks() => _queue?.Writer.TryWrite(new Command("GetRacksInfo", new object[] { -1 }, Quiet: true));

    /// <summary>
    /// Creates snapshot <paramref name="name"/> at position <paramref name="index"/> (the snapshot
    /// count appends) from SuperRack's current state, then re-reads the list.
    /// </summary>
    public bool InsertSnapshot(string name, int index)
    {
        if (!SendCommand("InsertSnapshot", index, name)) return false;
        // Add it now, so the same scene arriving again before the re-read does not create a second one.
        UpdateSystemStatus(s => s.Snapshots is not { } list ? s : s with { Snapshots = WithInserted(list, name, index) });
        _queue?.Writer.TryWrite(new Command("GetListOfSnapshots", Array.Empty<object>(), Quiet: true));
        return true;
    }

    internal static List<SuperRackSnapshot> WithInserted(IReadOnlyList<SuperRackSnapshot> list, string name, int index) => list
        .Select(s => s.Index >= index ? s with { Index = s.Index + 1 } : s)
        .Append(new SuperRackSnapshot(index, name))
        .OrderBy(s => s.Index)
        .ToList();

    /// <summary>
    /// Stores SuperRack's current state into the current snapshot. SuperRack 15.12 ignores the
    /// index argument and always stores into the current snapshot.
    /// </summary>
    public bool StoreSnapshot() => SendCommand("StoreSnapshot", Math.Max(SystemStatus.CurrentSnapshot ?? 0, 0));

    /// <summary>
    /// Puts SuperRack's current state into snapshot <paramref name="index"/> (not the current one)
    /// under <paramref name="name"/>, in the same place: StoreSnapshot only writes the current
    /// snapshot, so a new snapshot is inserted in front of the old one, and the old one is deleted
    /// only once the insert succeeded, before any waiting command: those count without the extra one.
    /// </summary>
    public bool ReplaceSnapshot(int index, string name) =>
        IsConnected && _queue is { } queue && queue.Writer.TryWrite(ReplaceCommand(index, name));

    internal static Command ReplaceCommand(int index, string name) => new("InsertSnapshot", new object[] { index, name }, Then: ok =>
    {
        var next = new List<Command>();
        if (ok == true) next.Add(new Command("DeleteSnapshot", new object[] { 1, index + 1 }));
        next.Add(new Command("GetListOfSnapshots", Array.Empty<object>(), Quiet: true));
        next.Add(new Command("GetCurrentSnapshotNumber", Array.Empty<object>(), Quiet: true));
        return next;
    });

    /// <summary>
    /// Renames rack <paramref name="index"/> (0-based, not its input). Rack names are part of SuperRack
    /// snapshots. <paramref name="done"/> gets the outcome, on the network thread (see <see cref="Command"/>).
    /// </summary>
    public bool SetRackName(int index, string name, Action<bool?>? done = null) =>
        IsConnected && _queue != null && _queue.Writer.TryWrite(new Command("SetRackName", new object[] { index, name }, Done: done));

    /// <summary>Saves the session as <c>&lt;SessionDirectory&gt;/&lt;name&gt;.sprk</c> and makes it the current one ("Save As").</summary>
    public bool SaveSession(string name) => SendCommand("SaveSession", name, true);

    /// <summary>
    /// Loads <c>&lt;SessionDirectory&gt;/&lt;name&gt;.sprk</c>. Unsaved changes are dropped without asking, and a
    /// missing file loads an empty session (then fails with SessionFileNotFound).
    /// </summary>
    public bool LoadSession(string name)
    {
        if (!SendCommand("LoadSession", name, false)) return false;
        // The snapshots belong to the old session until they are re-read.
        UpdateSystemStatus(s => s with { Snapshots = null, CurrentSnapshot = null });
        _queue?.Writer.TryWrite(new Command("GetListOfSnapshots", Array.Empty<object>(), Quiet: true));
        _queue?.Writer.TryWrite(new Command("GetCurrentSnapshotNumber", Array.Empty<object>(), Quiet: true));
        return true;
    }

    public bool SetTempo(int bpm) => SendCommand("SetTempo", bpm);

    /// <summary>Queues a command; false if SuperRack is not connected.</summary>
    bool SendCommand(string command, params object[] args) =>
        IsConnected && _queue != null && _queue.Writer.TryWrite(new Command(command, args));

    async Task SendLoopAsync(ChannelReader<Command> reader, CancellationToken ct)
    {
        try
        {
            await RunQueueAsync(reader, c => SendAsync(c, ct), c => IsStale(c, Volatile.Read(ref _rackGeneration)), ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Sends queued commands one at a time, each after the previous one was answered: SuperRack
    /// silently drops commands that arrive in a burst (seen with 18 NavigatePlugin in a row).
    /// </summary>
    internal static async Task RunQueueAsync(ChannelReader<Command> reader, Func<Command, Task<bool?>> send, Func<Command, bool> isStale, CancellationToken ct)
    {
        // What a finished command wants sent next, ahead of the queue.
        var first = new Queue<Command>();
        while (await reader.WaitToReadAsync(ct))
        {
            while (first.TryDequeue(out var command) || reader.TryRead(out command))
            {
                if (isStale(command)) continue;

                if (command.Name == TouchAndTurn)
                {
                    // Encoder detents queued behind a slow reply become one larger turn.
                    int delta = (int)command.Args[0];
                    while (reader.TryPeek(out var next) && next.Name == TouchAndTurn && reader.TryRead(out next))
                        delta += (int)next.Args[0];
                    if (delta == 0) continue;
                    command = command with { Args = new object[] { delta } };
                }
                // Tempo steps queued behind a slow reply: only the latest tempo matters.
                while (command.Name == "SetTempo" && reader.TryPeek(out var later) && later.Name == "SetTempo" && reader.TryRead(out later))
                    command = later;

                bool? ok = await send(command);
                command.Done?.Invoke(ok);
                if (command.Then != null)
                    foreach (var next in command.Then(ok)) first.Enqueue(next);
                if (command.SettleMs > 0) await Task.Delay(command.SettleMs, ct);
            }
        }
    }

    /// <summary>Sends a command and waits for its answer; null when it was not sent or not answered in time.</summary>
    async Task<bool?> SendAsync(Command command, CancellationToken ct)
    {
        if (_peer is not { Ready: true } peer) return null;
        int id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _awaitingReply[id] = reply;
        int wait = SlowCommands.Contains(command.Name) ? SlowReplyTimeoutMs : ReplyTimeoutMs;
        if (Transmit(peer, id, command))
            await Task.WhenAny(reply.Task, Task.Delay(wait, ct));
        _awaitingReply.TryRemove(id, out _);
        return reply.Task.IsCompleted ? reply.Task.Result : null;
    }

    bool Transmit(Peer peer, int id, Command command)
    {
        // Every command starts with a request id; SuperRack crashes on a missing or mistyped argument.
        var all = new object[command.Args.Length + 1];
        all[0] = id;
        command.Args.CopyTo(all, 1);
        string address = Prefix + command.Name;
        if (!command.Quiet) Traffic?.Invoke(new OscMessage(address, all), true);
        return peer.Send(Frame(FrameType.Osc, OscMessage.Encode(address, all)));
    }

    // ---------------------------------------------------------------- discovery

    static Socket OpenDiscoverySocket()
    {
        var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        // Another ProLink console on this machine may listen on the same port.
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        s.Bind(new IPEndPoint(IPAddress.IPv6Any, DiscoveryPort));
        if (OperatingSystem.IsWindows())
            s.IOControl(SioUdpConnReset, new byte[4], null);
        return s;
    }

    /// <summary>
    /// Joins the discovery group on every IPv6 interface that is up and not joined yet; returns on how
    /// many it is joined. Does nothing while pinned to SuperRack's interface.
    /// </summary>
    int JoinGroup(Socket udp)
    {
        lock (_joinLock)
        {
            if (_pinned != null) return _joined.Count;
            foreach (int index in Ipv6InterfaceIndexes())
                if (!_joined.Contains(index) && Membership(udp, SocketOptionName.AddMembership, index))
                    _joined.Add(index);
            return _joined.Count;
        }
    }

    /// <summary>An interface joined before refuses a second join, and that counts as joined.</summary>
    static bool Membership(Socket udp, SocketOptionName option, int index)
    {
        try
        {
            udp.SetSocketOption(SocketOptionLevel.IPv6, option, new IPv6MulticastOption(Group, index));
            return true;
        }
        catch (SocketException ex) when (option == SocketOptionName.AddMembership && ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            return true;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// SuperRack found: the group is kept only on the interface it came through, so the other networks
    /// (VPN, Wi-Fi, ...) are left alone. Unknown interface (0): everything stays joined.
    /// </summary>
    void PinGroup(long scope)
    {
        var udp = _udp;
        if (udp == null || scope <= 0 || scope > int.MaxValue) return;
        int index = (int)scope;
        lock (_joinLock)
        {
            if (_pinned == index || !ReferenceEquals(udp, _udp)) return;
            if (!_joined.Contains(index))
            {
                if (!Membership(udp, SocketOptionName.AddMembership, index)) return;
                _joined.Add(index);
            }
            foreach (int other in _joined)
                if (other != index) Membership(udp, SocketOptionName.DropMembership, other);
            _joined.Clear();
            _joined.Add(index);
            _pinned = index;
        }
    }

    /// <summary>SuperRack gone: listen everywhere again to find it wherever it comes back.</summary>
    void UnpinGroup()
    {
        lock (_joinLock)
        {
            if (_pinned == null) return;
            _pinned = null;
        }
        Rejoin();
    }

    /// <summary>An adapter connected after launch (the show network plugged in later) is joined here.</summary>
    void Rejoin()
    {
        var udp = _udp;
        if (udp == null) return;
        try
        {
            if (JoinGroup(udp) > 0 && ReferenceEquals(udp, _udp) && State == LinkState.Error && _peer == null)
                SetStatus(L("ожидание SuperRack…", "waiting for SuperRack…"), LinkState.Waiting);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or NetworkInformationException)
        {
        }
    }

    static IEnumerable<int> Ipv6InterfaceIndexes()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || !ni.Supports(NetworkInterfaceComponent.IPv6))
                continue;
            // SuperRack never comes through a tunnel, and a VPN driver is the last thing to disturb.
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                continue;
            int index;
            try
            {
                index = ni.GetIPProperties().GetIPv6Properties().Index;
            }
            catch (NetworkInformationException)
            {
                continue;
            }
            yield return index;
        }
    }

    async Task DiscoveryLoopAsync(Socket udp, CancellationToken ct)
    {
        var buf = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.IPv6Any, 0);
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try
            {
                r = await udp.ReceiveFromAsync(buf, SocketFlags.None, any, ct);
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

            if (r.ReceivedBytes < 12 || !buf.AsSpan(0, 8).SequenceEqual(Magic)
                || BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(8)) != 1)
                continue;
            if (r.RemoteEndPoint is IPEndPoint from && from.AddressFamily == AddressFamily.InterNetworkV6)
                Interlocked.Exchange(ref _lastDiscoveryScope, from.Address.ScopeId);

            try
            {
                await udp.SendToAsync(DiscoveryReply(), SocketFlags.None, r.RemoteEndPoint, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }
    }

    // ---------------------------------------------------------------- TCP session

    async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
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
            _ = SessionAsync(client, ct);
        }
    }

    async Task SessionAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        var peer = new Peer(client);
        var remote = client.Client.RemoteEndPoint as IPEndPoint;
        bool local = remote != null && IsLocalAddress(remote.Address);
        // SuperRack reconnects after a restart: the newest connection wins.
        Interlocked.Exchange(ref _peer, peer)?.Dispose();
        UpdateSystemStatus(_ => SuperRackStatus.Unknown with { IsLocal = local });
        long scope = remote is { AddressFamily: AddressFamily.InterNetworkV6 } && !remote.Address.IsIPv4MappedToIPv6 ? remote.Address.ScopeId : 0;
        PinGroup(scope != 0 ? scope : Interlocked.Read(ref _lastDiscoveryScope));
        _ = KeepAliveLoopAsync(peer, ct);

        var buf = new byte[64 * 1024];
        int len = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (len == buf.Length) Array.Resize(ref buf, buf.Length * 2);
                int n = await peer.Stream.ReadAsync(buf.AsMemory(len), ct);
                if (n == 0) break;
                len += n;
                peer.LastReceived = Environment.TickCount64;
                int used = ParseFrames(peer, buf, len);
                Buffer.BlockCopy(buf, used, buf, 0, len - used);
                len -= used;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                       or OperationCanceledException or InvalidDataException)
        {
        }
        finally
        {
            bool wasCurrent = Interlocked.CompareExchange(ref _peer, null, peer) == peer;
            peer.Dispose();
            if (wasCurrent && !ct.IsCancellationRequested)
            {
                Racks = Array.Empty<RackInfo>();
                RacksChanged?.Invoke(Racks);
                UpdateSystemStatus(_ => SuperRackStatus.Unknown);
                UnpinGroup();
                SetStatus(L("SuperRack отключился, ожидание…", "SuperRack disconnected, waiting…"), LinkState.Waiting);
            }
        }
    }

    /// <summary>An address of this machine, so SuperRack runs here and its session folder can be checked.</summary>
    internal static bool IsLocalAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        byte[] bytes = address.GetAddressBytes();
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                .Any(u => u.Address.GetAddressBytes().AsSpan().SequenceEqual(bytes));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }

    async Task KeepAliveLoopAsync(Peer peer, CancellationToken ct)
    {
        try
        {
            for (int tick = 1; !peer.Closed && !ct.IsCancellationRequested; tick++)
            {
                await Task.Delay(500, ct);
                // SuperRack sends keep-alives several times a second; silence means it is gone.
                if (Environment.TickCount64 - peer.LastReceived > SilenceTimeoutMs)
                {
                    peer.Dispose();
                    break;
                }
                peer.Send(Frame(FrameType.KeepAlive));

                // Poll only while idle, so the status never delays a command from the console.
                var queue = _queue;
                if (peer.Ready && tick % StatusPollTicks == 0 && queue != null && (!queue.Reader.CanCount || queue.Reader.Count == 0) && _awaitingReply.IsEmpty)
                {
                    queue.Writer.TryWrite(new Command("GetSessionDirtyState", Array.Empty<object>(), Quiet: true));
                    queue.Writer.TryWrite(new Command("GetCurrentSnapshotNumber", Array.Empty<object>(), Quiet: true));
                    if (tick / StatusPollTicks % SnapshotListPolls == 0 || SystemStatus.Snapshots == null)
                        queue.Writer.TryWrite(new Command("GetListOfSnapshots", Array.Empty<object>(), Quiet: true));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    int ParseFrames(Peer peer, byte[] buf, int len)
    {
        var frames = new List<ProLinkFrame>();
        int used = ReadFrames(buf.AsSpan(0, len), frames);
        foreach (var frame in frames)
        {
            switch (frame.Type)
            {
                case FrameType.Hello:
                    peer.Name = Encoding.UTF8.GetString(frame.Body);
                    peer.Send(Hello());
                    peer.Send(Frame(FrameType.KeepAlive));
                    peer.Ready = true;
                    SetStatus(L("подключён — ", "connected — ") + peer.Name, LinkState.Online);
                    SendCommand("OwnTouchAndTurnControl");
                    _queue?.Writer.TryWrite(new Command("GetSessionDirectoryPath", Array.Empty<object>(), Quiet: true));
                    break;
                case FrameType.Osc when OscMessage.TryDecode(frame.Body) is { } msg:
                    HandleMessage(msg);
                    break;
                // SuperRack is quitting: drop it now rather than after the silence timeout.
                case FrameType.Bye:
                    throw new InvalidDataException("ProLink BYE");
            }
        }
        return used;
    }

    /// <summary>
    /// Takes the whole frames off the start of <paramref name="buf"/> and returns how many bytes they
    /// used; a frame cut short stays for the next read.
    /// </summary>
    internal static int ReadFrames(ReadOnlySpan<byte> buf, List<ProLinkFrame> frames)
    {
        int pos = 0;
        while (buf.Length - pos >= 16)
        {
            var f = buf[pos..];
            if (!f[..8].SequenceEqual(Magic))
                throw new InvalidDataException("ProLink stream out of sync");

            var type = (FrameType)BinaryPrimitives.ReadUInt32BigEndian(f[8..]);
            uint field = BinaryPrimitives.ReadUInt32BigEndian(f[12..]);

            if (type == FrameType.Hello)
            {
                // HELLO carries a fixed parameter (500) where other frames carry their length.
                if (f.Length < 44) break;
                int nameLength = (int)BinaryPrimitives.ReadUInt32BigEndian(f[40..]);
                if (nameLength is < 0 or > 1024)
                    throw new InvalidDataException("ProLink HELLO name too long");
                if (f.Length < 44 + nameLength) break;
                frames.Add(new ProLinkFrame(type, f.Slice(44, nameLength).ToArray()));
                pos += 44 + nameLength;
                continue;
            }

            if (field > MaxFrameLength)
                throw new InvalidDataException("ProLink frame too large");
            if (f.Length < 16 + field) break;
            frames.Add(new ProLinkFrame(type, f.Slice(16, (int)field).ToArray()));
            pos += 16 + (int)field;
        }
        return pos;
    }

    void HandleMessage(OscMessage msg)
    {
        // The prefix may lack its leading slash ("waves.com/remote/GiveOperationMode").
        string name = msg.Address.TrimStart('/');
        if (name.StartsWith(Prefix[1..], StringComparison.Ordinal)) name = name[(Prefix.Length - 1)..];
        if (!QuietNames.Contains(name)) Traffic?.Invoke(msg, false);
        switch (name)
        {
            case "NotifyRacksConfigChanged":
                Racks = ParseRacks(msg.Args);
                RacksChanged?.Invoke(Racks);
                break;

            // id, then the same racks as NotifyRacksConfigChanged (all of them for GetRacksInfo(-1)).
            case "GiveRackInfo" when msg.Args is [int racksId, ..]:
                ReplyArrived(racksId);
                Racks = ParseRacks(msg.Args);
                RacksChanged?.Invoke(Racks);
                break;

            case "ResultCommand":
                if (msg.Args is not [int id, int err, ..]) break;
                ReplyArrived(id, err == 0);
                if (Failure(err, msg.Args.Count > 2 ? msg.Args[2] as string : null) is { } failure)
                    CommandFailed?.Invoke(failure);
                break;

            case "GiveSessionDirtyState" when msg.Args is [int dirtyId, bool dirty, ..]:
                ReplyArrived(dirtyId);
                UpdateSystemStatus(s => s with { SessionDirty = dirty });
                break;

            case "GiveCurrentSnapshotNumber" when msg.Args is [int currentId, int current, ..]:
                ReplyArrived(currentId);
                var recalling = Volatile.Read(ref _recalling);
                long since = recalling is null ? long.MaxValue : Environment.TickCount64 - recalling.AtMs;
                if (!TakeCurrentSnapshot(current, recalling?.Index, since)) break;
                if (recalling is not null && (recalling.Index == current || since >= RecallSettleMs))
                    Interlocked.CompareExchange(ref _recalling, null, recalling);
                // Recalled from SuperRack's window or another controller.
                if (SystemStatus.CurrentSnapshot is int old && old != current) RefreshRacks();
                UpdateSystemStatus(s => s with { CurrentSnapshot = current });
                break;

            case "GiveSessionDirectoryPath" when msg.Args is [int pathId, string path, ..]:
                ReplyArrived(pathId);
                UpdateSystemStatus(s => s with { SessionDirectory = path });
                break;

            // Pushed by SuperRack without a request: the first argument is the state itself.
            case "NotifySessionDirty" when msg.Args is [bool sessionDirty, ..]:
                UpdateSystemStatus(s => s with { SessionDirty = sessionDirty });
                break;
            case "NotifySnapshotDirty" when msg.Args is [bool snapshotDirty, ..]:
                UpdateSystemStatus(s => s with { SnapshotDirty = snapshotDirty });
                break;
            case "NotifyIOBoxStatus" when msg.Args is [bool ioOk, ..]:
                UpdateSystemStatus(s => s with { IoBoxOk = ioOk });
                break;
            case "NotifySGSStatus" when msg.Args is [bool serverOk, ..]:
                UpdateSystemStatus(s => s with { ServerOk = serverOk });
                break;

            // id, count, then (index, name) per snapshot.
            case "GiveListOfSnapshot" when msg.Args is [int listId, ..]:
                ReplyArrived(listId);
                var list = new List<SuperRackSnapshot>();
                for (int i = 2; i + 1 < msg.Args.Count; i += 2)
                    if (msg.Args[i] is int index && msg.Args[i + 1] is string snapshotName)
                        list.Add(new SuperRackSnapshot(index, snapshotName));
                UpdateSystemStatus(s => s with { Snapshots = list });
                break;

            // Get* requests are answered with Give* carrying the request id first.
            case not null when name.StartsWith("Give", StringComparison.Ordinal) && msg.Args is [int giveId, ..]:
                ReplyArrived(giveId);
                break;
        }
    }

    void ReplyArrived(int id, bool ok = true)
    {
        if (_awaitingReply.TryRemove(id, out var reply)) reply.TrySetResult(ok);
    }

    /// <summary>Read-modify-write of <see cref="SystemStatus"/>: replies and our own commands change it from different threads.</summary>
    void UpdateSystemStatus(Func<SuperRackStatus, SuperRackStatus> change)
    {
        SuperRackStatus s;
        lock (_systemLock)
        {
            s = change(SystemStatus);
            if (s == SystemStatus) return;
            SystemStatus = s;
        }
        SystemStatusChanged?.Invoke(s);
    }

    /// <summary>
    /// What to show for a failed ResultCommand, or null when there is nothing to report. A plugin
    /// step past the first or last slot moves nothing, goes unanswered, and some 10 s later SuperRack
    /// reports its own timeout: "Request /waves.com/remote/NavigatePlugin ID = 99 failed, got timeout."
    /// </summary>
    internal static CommandFailure? Failure(int err, string? text)
    {
        if (err == 0) return null;
        string? command = text?.Split(' ').FirstOrDefault(w => w.Contains(Prefix[1..], StringComparison.Ordinal))?.Split('/')[^1];
        if (err == 1 && command == "NavigatePlugin" && text!.Contains("got timeout", StringComparison.Ordinal)) return null;
        string shown = command ?? L("команда", "command");
        return new CommandFailure(command, err, L($"{shown}: {ErrorText(err)} (код {err})", $"{shown}: {ErrorText(err)} (code {err})"));
    }

    /// <summary>
    /// Meaning of <c>err</c> in ResultCommand: the order of the error names,
    /// confirmed for 2, 5, 8, 9 and 39.
    /// </summary>
    public static string ErrorText(int code) => code switch
    {
        1 => L("общая ошибка", "general error"),
        2 => L("нет Rack с таким входом", "no rack with that input"),
        3 => L("неверный элемент управления", "invalid control"),
        4 => L("не поддерживается", "not supported"),
        5 => L("вне допустимого диапазона", "out of range"),
        6 => L("не реализовано в SuperRack", "not implemented in SuperRack"),
        7 => L("сессия не загрузилась", "the session did not load"),
        8 => L("эта сессия уже загружена", "this session is already loaded"),
        9 => L("неверные данные", "invalid data"),
        >= 10 and <= 30 => L("ошибка зеркалирования", "mirroring error"),
        39 => L("файл сессии не найден", "session file not found"),
        _ => L("неизвестная ошибка", "unknown error"),
    };

    /// <summary>
    /// NotifyRacksConfigChanged / GiveRackInfo (after its id): count, then per rack
    /// [index name inputs outputs inFormat outFormat firstIn firstOut mute in sgGroup].
    /// </summary>
    internal static List<RackInfo> ParseRacks(IReadOnlyList<object> args)
    {
        var racks = new List<RackInfo>();
        List<object>? item = null;
        foreach (var a in args)
        {
            if (a is OscArrayMarker.Open)
            {
                item = new List<object>();
            }
            else if (a is OscArrayMarker.Close)
            {
                if (item is [int index, string name, int inputs, int outputs, _, _, int first, int firstOut, ..])
                    racks.Add(new RackInfo(index, name, first, inputs, outputs, firstOut));
                item = null;
            }
            else
            {
                item?.Add(a);
            }
        }
        return racks;
    }

    // ---------------------------------------------------------------- framing

    internal static byte[] Frame(FrameType type, byte[]? payload = null)
    {
        payload ??= Array.Empty<byte>();
        var b = new byte[16 + payload.Length];
        Magic.CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), (uint)type);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), (uint)payload.Length);
        payload.CopyTo(b, 16);
        return b;
    }

    internal byte[] Hello()
    {
        var name = Encoding.UTF8.GetBytes(_name);
        var b = new byte[44 + name.Length];
        Magic.CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), (uint)FrameType.Hello);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), HelloParam);
        HelloHeader.CopyTo(b, 16);
        _deviceId.CopyTo(b, 24);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(40), (uint)name.Length);
        name.CopyTo(b, 44);
        return b;
    }

    byte[] DiscoveryReply()
    {
        var name = Encoding.UTF8.GetBytes(_name);
        var b = new byte[64 + name.Length];
        Magic.CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), 2);
        HelloHeader.CopyTo(b, 12);
        // Bytes 20..37 stay zero, as in replies observed from other consoles.
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(38), (ushort)_tcpPort);
        // Console vendor as SuperRack lists it: 0 WAVES, 1 DiGiCo, 2 Lawo, 3 Kramer.
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(40), (uint)VendorId);
        _deviceId.CopyTo(b, 44);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(60), (uint)name.Length);
        name.CopyTo(b, 64);
        return b;
    }

    void SetStatus(string s, LinkState state)
    {
        if (s == _status && state == State) return;
        _status = s;
        State = state;
        StatusChanged?.Invoke(s);
    }

    public void Dispose() => Stop();

    sealed class Peer : IDisposable
    {
        readonly TcpClient _client;
        readonly object _lock = new();

        public Peer(TcpClient client)
        {
            _client = client;
            // A send that times out throws, and the peer is closed like any other broken connection.
            client.SendTimeout = SendTimeoutMs;
            Stream = client.GetStream();
            LastReceived = Environment.TickCount64;
        }

        public NetworkStream Stream { get; }
        public string Name { get; set; } = "";
        public volatile bool Ready;
        public long LastReceived;
        public bool Closed { get; private set; }

        public bool Send(byte[] data)
        {
            lock (_lock)
            {
                if (Closed) return false;
                try
                {
                    Stream.Write(data);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
                {
                    CloseLocked();
                    return false;
                }
            }
        }

        public void Dispose()
        {
            lock (_lock) CloseLocked();
        }

        void CloseLocked()
        {
            if (Closed) return;
            Closed = true;
            Ready = false;
            _client.Dispose();
        }
    }
}
