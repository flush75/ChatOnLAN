using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ChatOnLAN;

public record Hello(int Version, Guid Id, string Nickname, int Port);
public record Peer(Guid Id, string Nickname, IPAddress Address, int Port, DateTimeOffset Seen);
public sealed class LanEngine : IAsyncDisposable
{
    private readonly Settings settings;
    private readonly MessageStore store;
    private readonly int discoveryPort;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentDictionary<Guid, Peer> peers = new();
    private readonly ConcurrentDictionary<Guid, byte> syncing = new();
    private TcpListener? listener;
    private UdpClient? udp;
    private Task[] loops = [];
    public event Action<Message>? Received;
    public event Action? PeersChanged;
    public IReadOnlyCollection<Peer> Peers => peers.Values.ToArray();
    public LanEngine(Settings settings, MessageStore store, int discoveryPort = 45731)
    {
        this.settings = settings;
        this.store = store;
        this.discoveryPort = discoveryPort;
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
                yield return (info.Address, new IPAddress(address.Select((b,i) => (byte)(b | ~mask[i])).ToArray()));
            }
        }
    }
    public void Start()
    {
        listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
        loops = [Announce(), Discover(), Accept()];
    }
    private async Task Announce()
    {
        using var sender = new UdpClient { EnableBroadcast = true };
        while (!stop.IsCancellationRequested)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Hello(1, settings.Id, settings.Nickname, ((IPEndPoint)listener!.LocalEndpoint).Port));
            foreach (var target in Interfaces().Select(x => x.Broadcast).Append(IPAddress.Broadcast).Distinct())
            {
                try { await sender.SendAsync(bytes, new IPEndPoint(target, discoveryPort), stop.Token); }
                catch (SocketException) { }
            }
            foreach (var peer in peers.Values)
                if (DateTimeOffset.UtcNow - peer.Seen > TimeSpan.FromSeconds(12) && peers.TryRemove(peer.Id, out _)) PeersChanged?.Invoke();
            await Task.Delay(3000, stop.Token);
        }
    }
    private async Task Discover()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var packet = await udp!.ReceiveAsync(stop.Token);
                var hello = JsonSerializer.Deserialize<Hello>(packet.Buffer);
                if (hello is null || hello.Version != 1 || hello.Id == settings.Id || hello.Port is <= 0 or > 65535) continue;
                var peer = new Peer(hello.Id, hello.Nickname, packet.RemoteEndPoint.Address, hello.Port, DateTimeOffset.UtcNow);
                bool changed = !peers.TryGetValue(peer.Id, out var old) || old.Nickname != peer.Nickname || !old.Address.Equals(peer.Address);
                peers[peer.Id] = peer;
                if (changed) PeersChanged?.Invoke();
                if (settings.Id.CompareTo(peer.Id) < 0) _ = Sync(peer);
            }
            catch (JsonException) { }
            catch (SocketException) { }
        }
    }
    private async Task Accept()
    {
        while (!stop.IsCancellationRequested)
        {
            var client = await listener!.AcceptTcpClientAsync(stop.Token);
            _ = Handle(client, false);
        }
    }
    private async Task Sync(Peer peer)
    {
        if (!syncing.TryAdd(peer.Id, 0)) return;
        try
        {
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(peer.Address, peer.Port, timeout.Token);
            await Handle(client, true);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) { }
        finally { syncing.TryRemove(peer.Id, out _); }
    }
    private async Task Handle(TcpClient client, bool initiator)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                using var writer = new StreamWriter(stream) { AutoFlush = true };
                // Exchange inventories and send only unknown messages in both directions.
                var local = store.Read();
                async Task Send()
                {
                    var remote = JsonSerializer.Deserialize<HashSet<Guid>>((await reader.ReadLineAsync(timeout.Token)) ?? "[]") ?? [];
                    foreach (var message in local.Where(m => !remote.Contains(m.Id)))
                        await writer.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), timeout.Token);
                    await writer.WriteLineAsync("END".AsMemory(), timeout.Token);
                }
                async Task Receive()
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(local.Select(m => m.Id)).AsMemory(), timeout.Token);
                    while (await reader.ReadLineAsync(timeout.Token) is { } line && line != "END")
                    {
                        var message = JsonSerializer.Deserialize<Message>(line);
                        if (message is not null && message.Id != Guid.Empty && message.Body is not null && message.Nickname is not null && message.Ip is not null && store.Add(message)) Received?.Invoke(message);
                    }
                }
                if (initiator) { await Send(); await Receive(); }
                else { await Receive(); await Send(); }
            }
            catch (Exception ex) when (ex is IOException or SocketException or JsonException or OperationCanceledException) { }
        }
    }
    public Message Send(string body)
    {
        var message = new Message(Guid.NewGuid(), settings.Id, settings.Nickname, Interfaces().FirstOrDefault().Address?.ToString() ?? "127.0.0.1", DateTimeOffset.UtcNow, body);
        store.Add(message);
        foreach (var peer in peers.Values) _ = Sync(peer);
        return message;
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        listener?.Stop();
        udp?.Dispose();
        try { await Task.WhenAll(loops); }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        stop.Dispose();
    }
}
