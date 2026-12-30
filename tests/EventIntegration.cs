using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using ChatOnLAN;
using NAudio.Wave;

internal static class EventIntegration
{
    internal static async Task Run()
    {
        CheckAssets();
        await WindowsEvents(false);
        await WindowsEvents(true);
        await LegacyProtocol();
        await RetryOnDiscovery();
    }

    private static void CheckAssets()
    {
        var expected = Directory.GetFiles("assets", "*.mp3", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath("assets", path).Replace('\\', '/')).Order().ToArray();
        Check(expected.SequenceEqual(AppAssets.AudioFiles.Order()), "tous les MP3 du dossier assets sont embarques");
        foreach (var name in expected)
        {
            using var embedded = AppAssets.OpenAudio(name);
            using var local = File.OpenRead(Path.Combine("assets", name));
            Check(SHA256.HashData(embedded).SequenceEqual(SHA256.HashData(local)), "MP3 integre intact : " + name);
        }
        using (var source = AppAssets.OpenAudio("cri.mp3"))
        using (var reader = new Mp3FileReader(source))
        {
            var samples = new byte[4096];
            long decoded = 0;
            bool nonSilent = false;
            int count;
            while ((count = reader.Read(samples, 0, samples.Length)) > 0)
            {
                decoded += count;
                nonSilent |= samples.AsSpan(0, count).ContainsAnyExcept((byte)0);
            }
            Check(decoded > 0 && nonSilent, "cri.mp3 decode en PCM sans lecture sonore");
        }
        using var png = AppAssets.OpenIconPng();
        using var original = File.OpenRead(Path.Combine("assets", "icone.png"));
        Check(SHA256.HashData(png).SequenceEqual(SHA256.HashData(original)), "PNG fourni integre intact");
        using var ico = new BinaryReader(AppAssets.OpenIcon());
        Check(ico.ReadUInt16() == 0 && ico.ReadUInt16() == 1 && ico.ReadUInt16() == 7, "ICO multi-resolution");
    }

    private static async Task WindowsEvents(bool reverse)
    {
        string directory = NewDirectory();
        int port = FreeUdpPort();
        var clock = new TestClock();
        var sa = new Settings();
        var sb = new Settings();
        var sc = new Settings();
        var a = new MessageStore(Path.Combine(directory, "a.db"));
        var b = new MessageStore(Path.Combine(directory, "b.db"));
        var c = new MessageStore(Path.Combine(directory, "c.db"));
        await using var first = new LanEngine(sa, a, port, clock);
        await using var second = new LanEngine(sb, b, port, clock);
        await using var third = new LanEngine(sc, c, port, clock);
        var order = reverse ? new[] { third, second, first } : new[] { first, second, third };
        order[0].Start();
        order[1].Start();
        await Wait(() => order[0].Peers.Count == 1 && order[1].Peers.Count == 1, "premiers pairs connectes");
        order[2].Start();
        await Wait(() => new[] { first, second, third }.All(e => e.Peers.Count == 2 && e.Peers.All(p => p.EventPort > 0)),
            "decouverte du canal evenementiel Windows");

        // Receiver B has never sent a message. The event, not a read/poll by B, completes the task.
        var arrival = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        var counts = new ConcurrentDictionary<Guid, int>();
        second.Received += m => { counts.AddOrUpdate(m.Id, 1, (_, n) => n + 1); arrival.TrySetResult(m); };
        const string body = "  texte immediat\n\tIndentation et Unicode é";
        var sent = first.Send(body);
        var received = await arrival.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(received.Id == sent.Id && received.Body == body, "reception evenementielle en moins de deux secondes sans envoi du destinataire");
        Check(b.Read().Any(m => m.Id == sent.Id), "persistance avant notification de reception");

        // Multiple rapid writes can race the initial or fallback inventory exchange.
        var burst = Enumerable.Range(0, 20).Select(i => first.Send($"message {i}")).ToArray();
        await Wait(() => burst.All(m => counts.ContainsKey(m.Id)) && c.Read().Count == 21,
            "rafale recue par deux destinataires");
        await Task.Delay(350);
        Check(burst.All(m => counts[m.Id] == 1) && counts[sent.Id] == 1 && b.Read().Count == 21,
            "identifiants et notifications sans doublons");

        var replyArrival = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Received += m => replyArrival.TrySetResult(m);
        var reply = second.Send("retour direct");
        Check((await replyArrival.Task.WaitAsync(TimeSpan.FromSeconds(2))).Id == reply.Id, "reception evenementielle en sens inverse");

        int aCues = 0, bCues = 0, cCues = 0;
        first.RemoteCueRequested += () => Interlocked.Increment(ref aCues);
        second.RemoteCueRequested += () => Interlocked.Increment(ref bCues);
        third.RemoteCueRequested += () => Interlocked.Increment(ref cCues);
        sb.Sound = false;
        Check(!await first.SendCueAsync(sb.Id) && bCues == 0, "mode silencieux refuse le declenchement");
        clock.Advance(TimeSpan.FromSeconds(15));
        sb.Sound = true;
        Check(await first.SendCueAsync(sb.Id), "declenchement autorise vers Windows compatible");
        Check(bCues == 1 && aCues == 0 && cCues == 0, "lecture ciblee uniquement");
        Check(!await first.SendCueAsync(sb.Id), "limite de repetition a l'emission");
        Check(!await third.SendCueAsync(sb.Id) && bCues == 1, "limite globale de repetition a la reception");
        clock.Advance(TimeSpan.FromSeconds(15));
        Check(await third.SendCueAsync(sb.Id) && bCues == 2, "nouveau declenchement apres quinze secondes");
        var target = first.Peers.Single(p => p.Id == sb.Id);
        Check(!await SendUnknownCue(target.Address, target.EventPort, sb.Id),
            "commande distante d'un identifiant non decouvert refusee");
        Check(b.Read().Count == 22, "commandes cachees absentes de SQLite");
    }

    private static async Task<bool> SendUnknownCue(IPAddress address, int port, Guid target)
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await client.ConnectAsync(address, port, timeout.Token);
        using var stream = client.GetStream();
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, SenderId = Guid.NewGuid(), TargetId = target, Kind = "cue" });
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, timeout.Token);
        await stream.WriteAsync(payload, timeout.Token);
        var ack = new byte[1];
        await stream.ReadExactlyAsync(ack, timeout.Token);
        return ack[0] == 1;
    }

    private static async Task LegacyProtocol()
    {
        string directory = NewDirectory();
        int port = FreeUdpPort();
        var windowsSettings = new Settings { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), Nickname = "Windows" };
        var oldId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var windowsStore = new MessageStore(Path.Combine(directory, "windows.db"));
        var legacyStore = new MessageStore(Path.Combine(directory, "legacy.db"));
        await using var windows = new LanEngine(windowsSettings, windowsStore, port);
        await using var legacy = new LegacyWirePeer(oldId, windowsSettings.Id, legacyStore, port);
        legacy.Start();
        windows.Start();
        await legacy.AnnounceOnce();
        await legacy.FirstExchange.WaitAsync(TimeSpan.FromSeconds(5));
        Check(windows.Peers.Single().EventPort == 0, "annonce historique sans port evenementiel compatible");

        // The v1 peer deliberately holds the reverse leg of the first sync.
        // A message sent now is absent from the first outgoing snapshot.
        var sent = windows.Send("message pendant une synchronisation occupee");
        legacy.ReleaseFirstExchange();
        await legacy.Arrival(sent.Id).WaitAsync(TimeSpan.FromSeconds(2));
        Check(legacyStore.Read().Single().Body == sent.Body, "nouvel envoi mis en file pendant sync v1, sans annonce supplementaire");
        Check(!await windows.SendCueAsync(oldId), "aucune commande sonore envoyee a un client Android historique");

        // Send from a wire-compatible v1 initiator exactly as the older Android client does.
        var oldMessage = new Message(Guid.NewGuid(), oldId, "Android v1", "127.0.0.1", DateTimeOffset.UtcNow, "Android vers Windows\n\tcontenu");
        legacyStore.Add(oldMessage);
        var arrived = new TaskCompletionSource<Message>(TaskCreationOptions.RunContinuationsAsynchronously);
        int notifications = 0;
        windows.Received += m =>
        {
            if (m.Id != oldMessage.Id) return;
            Interlocked.Increment(ref notifications);
            arrived.TrySetResult(m);
        };
        await legacy.SendToWindows();
        Check((await arrived.Task.WaitAsync(TimeSpan.FromSeconds(2))).Body == oldMessage.Body,
            "reception immediate d'un initiateur compatible Android v1");
        await legacy.SendToWindows();
        Check(notifications == 1 && windowsStore.Read().Count == 2, "deduplication et historique v1 preserves");
    }

    private static async Task RetryOnDiscovery()
    {
        string directory = NewDirectory();
        int port = FreeUdpPort();
        var windowsSettings = new Settings { Id = Guid.Parse("00000000-0000-0000-0000-000000000002"), Nickname = "Windows retry" };
        var peerId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var windowsStore = new MessageStore(Path.Combine(directory, "windows.db"));
        var peerStore = new MessageStore(Path.Combine(directory, "peer.db"));
        int unusedEventPort;
        var unused = new TcpListener(IPAddress.Any, 0);
        unused.Start();
        unusedEventPort = ((IPEndPoint)unused.LocalEndpoint).Port;
        unused.Stop();
        await using var windows = new LanEngine(windowsSettings, windowsStore, port);
        await using var peer = new LegacyWirePeer(peerId, windowsSettings.Id, peerStore, port, unusedEventPort, failFirst: true);
        peer.Start();
        windows.Start();
        await peer.AnnounceOnce();
        await Wait(() => windows.Peers.Count == 1, "decouverte du pair avec endpoint evenementiel indisponible");
        var message = windows.Send("message durable apres echec de deux transports");
        await peer.FailedExchange.WaitAsync(TimeSpan.FromSeconds(5));
        // Let the closed connection reach the sender, then simulate the next ordinary hello.
        await Task.Delay(150);
        await peer.AnnounceOnce();
        await peer.Arrival(message.Id).WaitAsync(TimeSpan.FromSeconds(2));
        Check(peerStore.Read().Single().Id == message.Id, "reprise apres echec TCP via annonce existante, sans polling additionnel");
    }

    private static int FreeUdpPort()
    {
        using var socket = new UdpClient(0);
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    private static string NewDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ChatOnLAN-events-" + Guid.NewGuid());
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task Wait(Func<bool> condition, string label)
    {
        for (int i = 0; i < 150 && !condition(); i++) await Task.Delay(100);
        Check(condition(), label);
    }

    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException(label);
        Console.WriteLine("OK " + label);
    }

    private sealed class TestClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref ticks);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref ticks, duration.Ticks);
    }

    // Independent wire fixture for the original Android/Windows v1 protocol.
    // It uses an old announcement and the same inventory/JSON-lines/END exchange.
    private sealed class LegacyWirePeer : IAsyncDisposable
    {
        private record OldHello(int Version, Guid Id, string Nickname, int Port);
        private readonly Guid id;
        private readonly Guid windowsId;
        private readonly MessageStore store;
        private readonly int port;
        private readonly int eventPort;
        private readonly bool failFirst;
        private readonly TcpListener listener = new(IPAddress.Any, 0);
        private readonly UdpClient udp = new(AddressFamily.InterNetwork);
        private readonly CancellationTokenSource stop = new();
        private readonly TaskCompletionSource firstExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource failedExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<IPEndPoint> windowsEndpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> arrivals = new();
        private Task[] loops = [];
        private int exchanges;
        public Task FirstExchange => firstExchange.Task;
        public Task FailedExchange => failedExchange.Task;

        public LegacyWirePeer(Guid id, Guid windowsId, MessageStore store, int port, int eventPort = 0, bool failFirst = false)
        {
            this.id = id; this.windowsId = windowsId; this.store = store; this.port = port;
            this.eventPort = eventPort; this.failFirst = failFirst;
        }

        public void Start()
        {
            listener.Start();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            loops = [Accept(), Discover()];
        }

        public async Task AnnounceOnce()
        {
            int tcpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            byte[] payload = eventPort == 0
                ? JsonSerializer.SerializeToUtf8Bytes(new OldHello(1, id, "Android v1", tcpPort))
                : JsonSerializer.SerializeToUtf8Bytes(new Hello(1, id, "Test retry", tcpPort, EventPort: eventPort));
            using var sender = new UdpClient { EnableBroadcast = true };
            foreach (var address in LanEngine.Interfaces().Select(x => x.Broadcast).Append(IPAddress.Broadcast).Distinct())
            {
                try { await sender.SendAsync(payload, new IPEndPoint(address, port), stop.Token); }
                catch (SocketException) { }
            }
        }

        public void ReleaseFirstExchange() => release.TrySetResult();

        public Task Arrival(Guid messageId)
        {
            var signal = arrivals.GetOrAdd(messageId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (store.Read().Any(m => m.Id == messageId)) signal.TrySetResult();
            return signal.Task;
        }

        private async Task Discover()
        {
            while (!stop.IsCancellationRequested)
            {
                var packet = await udp.ReceiveAsync(stop.Token);
                var hello = JsonSerializer.Deserialize<OldHello>(packet.Buffer);
                if (hello?.Id == windowsId)
                    windowsEndpoint.TrySetResult(new IPEndPoint(packet.RemoteEndPoint.Address, hello.Port));
            }
        }

        private async Task Accept()
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                bool first = Interlocked.Increment(ref exchanges) == 1;
                if (first && failFirst)
                {
                    client.Dispose();
                    failedExchange.TrySetResult();
                    continue;
                }
                await Exchange(client, false, first && eventPort == 0);
            }
        }

        public async Task SendToWindows()
        {
            using var client = new TcpClient();
            await client.ConnectAsync(await windowsEndpoint.Task.WaitAsync(TimeSpan.FromSeconds(5)), stop.Token);
            await Exchange(client, true, false);
        }

        private async Task Exchange(TcpClient client, bool initiator, bool hold)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream);
            using var writer = new StreamWriter(stream) { AutoFlush = true };
            var local = store.Read();
            async Task Send()
            {
                var ids = JsonSerializer.Deserialize<HashSet<Guid>>((await reader.ReadLineAsync(timeout.Token)) ?? "[]") ?? [];
                foreach (var message in local.Where(m => !ids.Contains(m.Id)))
                    await writer.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), timeout.Token);
                await writer.WriteLineAsync("END".AsMemory(), timeout.Token);
            }
            async Task Receive()
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(local.Select(m => m.Id)).AsMemory(), timeout.Token);
                while (await reader.ReadLineAsync(timeout.Token) is { } line && line != "END")
                {
                    var message = JsonSerializer.Deserialize<Message>(line)!;
                    if (store.Add(message))
                        arrivals.GetOrAdd(message.Id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                }
            }
            if (initiator) { await Send(); await Receive(); }
            else
            {
                await Receive();
                if (hold)
                {
                    firstExchange.TrySetResult();
                    await release.Task.WaitAsync(timeout.Token);
                }
                await Send();
            }
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            listener.Stop();
            udp.Dispose();
            try { await Task.WhenAll(loops); }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or ObjectDisposedException) { }
            stop.Dispose();
        }
    }
}
