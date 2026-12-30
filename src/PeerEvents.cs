using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ChatOnLAN;

// The separate event endpoint is advertised only by compatible clients.
// The original inventory exchange on Peer.Port remains unchanged.
internal record PeerEvent(int Version, Guid SenderId, Guid TargetId, string Kind, Message? Message = null, string? Name = null, long Length = 0, Guid FileId = default);

internal static class PeerEventProtocol
{
    internal const string MessageKind = "message";
    internal const string CueKind = "cue";
    private const int MaxPayload = 16 * 1024 * 1024;

    internal static async Task<bool> SendAsync(Peer peer, PeerEvent request, CancellationToken cancellationToken)
    {
        if (peer.EventPort == 0) return false;
        try
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(request);
            if (payload.Length > MaxPayload) return false;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(peer.Address, peer.EventPort, timeout.Token);
            using var stream = client.GetStream();
            byte[] frame = new byte[sizeof(int) + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
            payload.CopyTo(frame, sizeof(int));
            await stream.WriteAsync(frame, timeout.Token);
            byte[] ack = new byte[1];
            await stream.ReadExactlyAsync(ack, timeout.Token);
            return ack[0] == 1;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    internal static async Task HandleAsync(TcpClient client, Func<PeerEvent, IPAddress, bool> receive, CancellationToken cancellationToken,
        Func<PeerEvent, IPAddress, NetworkStream, CancellationToken, Task>? receiveFile = null)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                client.NoDelay = true;
                var source = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                using var stream = client.GetStream();
                byte[] length = new byte[sizeof(int)];
                await stream.ReadExactlyAsync(length, timeout.Token);
                int size = BinaryPrimitives.ReadInt32LittleEndian(length);
                if (size is <= 0 or > MaxPayload) return;
                byte[] payload = new byte[size];
                await stream.ReadExactlyAsync(payload, timeout.Token);
                var request = JsonSerializer.Deserialize<PeerEvent>(payload);
                if ((request?.Kind is "file" or "download-v1") && receiveFile != null)
                {
                    await receiveFile(request, source, stream, cancellationToken);
                    return;
                }
                bool accepted = request is not null && receive(request, source);
                await stream.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or JsonException or OperationCanceledException or ObjectDisposedException) { }
        }
    }
}

internal sealed class CueCooldown(TimeProvider clock)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private readonly object gate = new();
    private long? last;

    internal bool TryAcquire()
    {
        lock (gate)
        {
            long now = clock.GetTimestamp();
            if (last is long previous && clock.GetElapsedTime(previous, now) < Interval) return false;
            last = now;
            return true;
        }
    }
}
