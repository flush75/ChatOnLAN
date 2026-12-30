using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ChatOnLAN;

public record Hello(int Version, Guid Id, string Nickname, int Port, int VoicePort = 0, Guid VoiceSession = default, int EventPort = 0, long Sequence = 0, long Started = 0, bool Leaving = false, int FileVersion = 0);
public record Peer(Guid Id, string Nickname, IPAddress Address, int Port, DateTimeOffset Seen, int VoicePort = 0, Guid VoiceSession = default, int EventPort = 0, int FileVersion = 0);

public sealed partial class LanEngine : IAsyncDisposable
{
    private readonly Settings settings;
    private readonly MessageStore store;
    private readonly int discoveryPort;
    private readonly CancellationTokenSource stop = new();
    private readonly CancellationToken stopping;
    private readonly SemaphoreSlim announceSignal = new(0, 1);
    private sealed record VoicePresence(int Port, Guid Session);
    private VoicePresence voicePresence = new(0, Guid.Empty);
    private long sequence;
    private readonly SemaphoreSlim sendingHello = new(1);
    private readonly long started = DateTime.UtcNow.Ticks;
    private readonly Dictionary<Guid, Hello> latest = new();
    private volatile bool leaving;
    private readonly ConcurrentDictionary<(Guid Id, IPAddress Address), DateTimeOffset> routes = new();
    private readonly ConcurrentDictionary<Guid, Peer> peers = new();
    private readonly ConcurrentDictionary<Task, byte> activities = new();

    // A send during an inventory exchange must request another exchange.
    // Discovery refreshes alone do not queue redundant work.
    private sealed class SyncState(Peer peer)
    {
        public Peer Peer = peer;
        public bool Pending;
    }
    private readonly object syncGate = new();
    private readonly Dictionary<Guid, SyncState> syncing = new();
    private readonly ConcurrentDictionary<Guid, byte> retrySync = new();
    private readonly CueCooldown sentCue;
    private readonly CueCooldown receivedCue;
    private TcpListener? listener;
    private TcpListener? eventListener;
    private UdpClient? udp;
    private Task[] loops = [];
    public event Action<Message>? Received;
    public event Action? PeersChanged;
    public event Action? RemoteCueRequested;
    public IReadOnlyCollection<Peer> Peers => peers.Values.ToArray();

    public LanEngine(Settings settings, MessageStore store, int discoveryPort = 45731, TimeProvider? clock = null)
    {
        this.settings = settings;
        this.store = store;
        this.discoveryPort = discoveryPort;
        stopping = stop.Token;
        sentCue = new CueCooldown(clock ?? TimeProvider.System);
        receivedCue = new CueCooldown(clock ?? TimeProvider.System);
    }

    public static IEnumerable<(IPAddress Address, IPAddress Broadcast)> Interfaces()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var info in nic.GetIPProperties().UnicastAddresses)
            {
                if (info.Address.AddressFamily != AddressFamily.InterNetwork || info.IPv4Mask is null) continue;
                var address = info.Address.GetAddressBytes();
                var mask = info.IPv4Mask.GetAddressBytes();
                yield return (info.Address, new IPAddress(address.Select((b, i) => (byte)(b | ~mask[i])).ToArray()));
            }
        }
    }

    public void Start()
    {
        if (listener is not null) return;
        try
        {
            listener = new TcpListener(IPAddress.Any, 0);
            listener.Start();
            eventListener = new TcpListener(IPAddress.Any, 0);
            eventListener.Start();
            udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
            loops = [Task.Run(Announce), Task.Run(CheckPresence), Task.Run(Discover), Task.Run(Accept), Task.Run(AcceptEvents)];
        }
        catch
        {
            listener?.Stop();
            eventListener?.Stop();
            udp?.Dispose();
            listener = null;
            eventListener = null;
            udp = null;
            throw;
        }
    }

    public void SetVoicePresence(int port, Guid session)
    {
        if (stopping.IsCancellationRequested) return;
        Volatile.Write(ref voicePresence, new VoicePresence(port, session));
        try { announceSignal.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task Announce()
    {
        while (!stopping.IsCancellationRequested)
        {
            await SendHello();
            await announceSignal.WaitAsync(TimeSpan.FromSeconds(3), stopping);
        }
    }

    private async Task SendHello()
    {
        await sendingHello.WaitAsync(stopping);
        try
        {
            using var sender = new UdpClient { EnableBroadcast = true };
            var voice = Volatile.Read(ref voicePresence);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Hello(1, settings.Id, settings.Nickname,
                ((IPEndPoint)listener!.LocalEndpoint).Port, voice.Port, voice.Session,
                ((IPEndPoint)eventListener!.LocalEndpoint).Port, ++sequence, started, leaving, 1));
            foreach (var target in Interfaces().Select(x => x.Broadcast).Append(IPAddress.Broadcast).Distinct())
            {
                try { await sender.SendAsync(bytes, new IPEndPoint(target, discoveryPort), stopping); }
                catch (SocketException) { }
            }
        }
        finally { sendingHello.Release(); }
    }

    // Android v0.2 and Windows both emit a v1 Hello every three seconds.
    private async Task CheckPresence()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stopping))
        {
            foreach (var peer in peers.Values)
                if (DateTimeOffset.UtcNow - peer.Seen >= TimeSpan.FromSeconds(10) &&
                    peers.TryRemove(KeyValuePair.Create(peer.Id, peer)))
                {
                    retrySync.TryRemove(peer.Id, out _);
                    PeersChanged?.Invoke();
                }
            foreach (var route in routes)
                if (DateTimeOffset.UtcNow - route.Value > TimeSpan.FromSeconds(12)) routes.TryRemove(route);
        }
    }

    // Retain the last generation across expiry and graceful shutdown. A delayed
    // broadcast from a previous process must never restore its voice session.
    internal static bool IsStale(Hello incoming, Hello last)
    {
        if (incoming.Started > 0 && last.Started > 0)
        {
            if (incoming.Started != last.Started) return incoming.Started < last.Started;
            return last.Leaving || incoming.Sequence <= last.Sequence;
        }
        return incoming.Started == last.Started && incoming.Port == last.Port &&
            incoming.Sequence > 0 && incoming.Sequence <= last.Sequence;
    }

    private async Task Discover()
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var packet = await udp!.ReceiveAsync(stopping);
                var hello = JsonSerializer.Deserialize<Hello>(packet.Buffer);
                if (hello is null || hello.Version != 1 || hello.Id == Guid.Empty || hello.Id == settings.Id || hello.Port is <= 0 or > 65535) continue;
                var now = DateTimeOffset.UtcNow;
                var source = packet.RemoteEndPoint.Address;
                routes[(hello.Id, source)] = now;
                bool known = peers.TryGetValue(hello.Id, out var previous);
                if (latest.TryGetValue(hello.Id, out var last) && IsStale(hello, last)) continue;
                latest[hello.Id] = hello;
                if (hello.Leaving)
                {
                    if (peers.TryRemove(hello.Id, out _)) PeersChanged?.Invoke();
                    retrySync.TryRemove(hello.Id, out _);
                    continue;
                }
                var address = known && previous!.Port == hello.Port &&
                    routes.TryGetValue((hello.Id, previous.Address), out var seen) && now - seen < TimeSpan.FromSeconds(6)
                    ? previous.Address : source;
                bool inVoice = hello.VoicePort is > 0 and <= 65535 && hello.VoiceSession != Guid.Empty;
                int eventPort = hello.EventPort is > 0 and <= 65535 ? hello.EventPort : 0;
                var peer = new Peer(hello.Id, hello.Nickname, address, hello.Port, DateTimeOffset.UtcNow,
                    inVoice ? hello.VoicePort : 0, inVoice ? hello.VoiceSession : Guid.Empty, eventPort, hello.FileVersion);
                bool endpointChanged = !peers.TryGetValue(peer.Id, out var old) || !old.Address.Equals(peer.Address) ||
                    old.Port != peer.Port || old.EventPort != peer.EventPort;
                bool changed = endpointChanged || old!.FileVersion != peer.FileVersion || old.Nickname != peer.Nickname ||
                    old.VoicePort != peer.VoicePort || old.VoiceSession != peer.VoiceSession;
                peers[peer.Id] = peer;
                if (!known)
                    try { announceSignal.Release(); } catch (SemaphoreFullException) { }
                if (changed) PeersChanged?.Invoke();

                // Existing periodic reconciliation is retained for legacy clients.
                // Event-capable clients reconcile at discovery/reconnection and when data changes.
                if (retrySync.ContainsKey(peer.Id) || (settings.Id.CompareTo(peer.Id) < 0 && (endpointChanged || peer.EventPort == 0)))
                    RequestSync(peer, repeatIfBusy: endpointChanged);
            }
            catch (JsonException) { }
            catch (SocketException) { }
        }
    }

    private async Task Accept()
    {
        while (!stopping.IsCancellationRequested)
        {
            var client = await listener!.AcceptTcpClientAsync(stopping);
            Track(Handle(client, false));
        }
    }

    private async Task AcceptEvents()
    {
        while (!stopping.IsCancellationRequested)
        {
            var client = await eventListener!.AcceptTcpClientAsync(stopping);
            Track(PeerEventProtocol.HandleAsync(client, ReceiveEvent, stopping, ReceiveFileAsync));
        }
    }

    private void Track(Task task)
    {
        activities.TryAdd(task, 0);
        _ = task.ContinueWith(completed =>
        {
            activities.TryRemove(completed, out _);
            if (completed.IsFaulted) System.Diagnostics.Debug.WriteLine(completed.Exception);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void RequestSync(Peer peer, bool repeatIfBusy = true)
    {
        lock (syncGate)
        {
            if (stopping.IsCancellationRequested) return;
            if (syncing.TryGetValue(peer.Id, out var current))
            {
                current.Peer = peer;
                current.Pending |= repeatIfBusy;
                return;
            }
            var state = new SyncState(peer);
            syncing.Add(peer.Id, state);
            Track(Task.Run(() => RunSync(state)));
        }
    }

    private async Task RunSync(SyncState state)
    {
        Guid id = state.Peer.Id;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                Peer peer;
                lock (syncGate)
                {
                    peer = state.Peer;
                    state.Pending = false;
                }

                bool success = await SyncOnce(peer);
                if (success) retrySync.TryRemove(peer.Id, out _);
                else if (!stopping.IsCancellationRequested) retrySync[peer.Id] = 0;

                lock (syncGate)
                {
                    if (state.Pending && !stopping.IsCancellationRequested) continue;
                    syncing.Remove(id);
                    return;
                }
            }
        }
        finally
        {
            lock (syncGate)
                if (syncing.TryGetValue(id, out var current) && ReferenceEquals(current, state))
                    syncing.Remove(id);
        }
    }

    private async Task<bool> SyncOnce(Peer peer)
    {
        try
        {
            using var client = new TcpClient { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(peer.Address, peer.Port, timeout.Token);
            return await Handle(client, true, peer.Id);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or ObjectDisposedException or SqliteException) { return false; }
    }

    private async Task<bool> Handle(TcpClient client, bool initiator, Guid? peerId = null)
    {
        bool imported = false;
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                using var writer = new StreamWriter(stream) { AutoFlush = true };

                async Task Send()
                {
                    var inventory = await reader.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
                    var remote = JsonSerializer.Deserialize<HashSet<Guid>>(inventory) ?? [];
                    // Read at the point of sending, after the peer's inventory arrives.
                    foreach (var message in store.Read().Where(m => !remote.Contains(m.Id)))
                        await writer.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), timeout.Token);
                    await writer.WriteLineAsync("END".AsMemory(), timeout.Token);
                }

                async Task Receive()
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(store.Read().Select(m => m.Id)).AsMemory(), timeout.Token);
                    while (true)
                    {
                        var line = await reader.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
                        if (line == "END") break;
                        var message = JsonSerializer.Deserialize<Message>(line);
                        if (ValidMessage(message) && store.Add(message!))
                        {
                            imported = true;
                            Received?.Invoke(message!);
                        }
                    }
                }

                if (initiator) { await Send(); await Receive(); }
                else { await Receive(); await Send(); }
                return true;
            }
            catch (Exception ex) when (ex is IOException or SocketException or JsonException or OperationCanceledException or ObjectDisposedException or SqliteException) { return false; }
            finally
            {
                // A history import can introduce messages that other connected peers do not have.
                if (imported && !stopping.IsCancellationRequested)
                    foreach (var peer in peers.Values.Where(p => p.Id != peerId))
                        RequestSync(peer);
            }
        }
    }

    private static bool ValidMessage(Message? message) => message is not null && message.Id != Guid.Empty &&
        (message.File == null || message.File.Valid) && message.Body is not null && message.Nickname is not null && message.Ip is not null;

    private bool KnownSender(PeerEvent request, IPAddress source, out Peer peer)
    {
        peer = null!;
        if (stopping.IsCancellationRequested || request.Version != 1 || request.TargetId != settings.Id ||
            !peers.TryGetValue(request.SenderId, out peer!) || peer.EventPort == 0 ||
            !routes.TryGetValue((peer.Id, source), out var seen) || DateTimeOffset.UtcNow - seen > TimeSpan.FromSeconds(12)) return false;

        return true;
    }

    private bool ReceiveEvent(PeerEvent request, IPAddress source)
    {
        if (!KnownSender(request, source, out var peer)) return false;
        switch (request.Kind)
        {
            case PeerEventProtocol.MessageKind when ValidMessage(request.Message):
                if (store.Add(request.Message!))
                {
                    Received?.Invoke(request.Message!);
                    BroadcastMessage(request.Message!, peer.Id);
                }
                // A duplicate is already persisted, so it is acknowledged.
                return true;
            case PeerEventProtocol.CueKind when request.Message is null:
                if (!settings.Sound || !receivedCue.TryAcquire()) return false;
                RemoteCueRequested?.Invoke();
                return true;
            default:
                return false;
        }
    }

    private void BroadcastMessage(Message message, Guid? sourceId = null)
    {
        if (stopping.IsCancellationRequested) return;
        foreach (var peer in peers.Values.Where(p => p.Id != sourceId && p.Id != message.AuthorId))
        {
            if (peer.EventPort > 0) Track(Task.Run(() => DeliverMessageAsync(peer, message)));
            else RequestSync(peer);
        }
    }

    private async Task DeliverMessageAsync(Peer peer, Message message)
    {
        var request = new PeerEvent(1, settings.Id, peer.Id, PeerEventProtocol.MessageKind, message);
        if (!await PeerEventProtocol.SendAsync(peer, request, stopping) && !stopping.IsCancellationRequested)
        {
            // The durable SQLite copy remains the source of truth if fast delivery fails.
            RequestSync(peers.TryGetValue(peer.Id, out var current) ? current : peer);
        }
    }

    public Task<bool> SendCueAsync(Guid targetId)
    {
        if (stopping.IsCancellationRequested || targetId == settings.Id ||
            !peers.TryGetValue(targetId, out var peer) || peer.EventPort == 0 || !sentCue.TryAcquire())
            return Task.FromResult(false);
        var task = Task.Run(() => PeerEventProtocol.SendAsync(peer,
            new PeerEvent(1, settings.Id, peer.Id, PeerEventProtocol.CueKind), stopping));
        Track(task);
        return task;
    }

    public Message Send(string body) => Publish(Guid.NewGuid(), body, null);

    private Message Publish(Guid id, string body, Attachment? file)
    {
        var message = new Message(id, settings.Id, settings.Nickname,
            Interfaces().FirstOrDefault().Address?.ToString() ?? "127.0.0.1", DateTimeOffset.UtcNow, body, file);
        if (!store.Add(message)) throw new IOException();
        BroadcastMessage(message);
        return message;
    }

    public async ValueTask DisposeAsync()
    {
        if (udp is not null)
        {
            leaving = true;
            Volatile.Write(ref voicePresence, new VoicePresence(0, Guid.Empty));
            await SendHello().ConfigureAwait(false);
        }
        stop.Cancel();
        listener?.Stop();
        eventListener?.Stop();
        udp?.Dispose();
        try { await Task.WhenAll(loops); }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        try { await Task.WhenAll(activities.Keys.ToArray()); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        announceSignal.Dispose();
        stop.Dispose();
    }
}
