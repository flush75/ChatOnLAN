using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ChatOnLAN;

public sealed partial class LanEngine
{
    internal Func<Peer, string, long, CancellationToken, Task<string?>>? ChooseDestination;
    internal event Action<bool>? FileReceived;
    private readonly SemaphoreSlim transfer = new(1, 1);

    internal async Task<bool> SendFileAsync(Guid id, string path)
    {
        if (!peers.TryGetValue(id, out var peer) || peer.FileVersion != 1 || peer.EventPort == 0 ||
            !transfer.Wait(0)) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var input = File.OpenRead(path);
            using var client = new TcpClient();
            await client.ConnectAsync(peer.Address, peer.EventPort, timeout.Token);
            using var stream = client.GetStream();
            var offer = new PeerEvent(1, settings.Id, id, "file", Name: Path.GetFileName(path), Length: input.Length);
            var payload = JsonSerializer.SerializeToUtf8Bytes(offer);
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            await stream.WriteAsync(header, timeout.Token);
            await stream.WriteAsync(payload, timeout.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(125));
            byte[] reply = new byte[1];
            await stream.ReadExactlyAsync(reply, timeout.Token);
            if (reply[0] != 1) return false;
            await CopyExactly(input, stream, offer.Length, timeout);
            await stream.ReadExactlyAsync(reply, timeout.Token);
            return reply[0] == 1;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or UnauthorizedAccessException)
        { return false; }
        finally { transfer.Release(); }
    }

    private async Task ReceiveFileAsync(PeerEvent offer, IPAddress source, NetworkStream stream, CancellationToken token)
    {
        if (offer.Kind == "download-v1")
        {
            await ServeAsync(offer, source, stream, token);
            return;
        }
        var choose = ChooseDestination;
        if (!KnownSender(offer, source, out var peer) || peer.FileVersion != 1 || choose == null ||
            offer.Name is not { Length: > 0 and <= 255 } name || offer.Length < 0 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or ".." ||
            name.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
            !transfer.Wait(0))
        {
            await stream.WriteAsync(new byte[] { 0 }, token);
            return;
        }
        string? temp = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            string? path = await choose(peer, name, offer.Length, timeout.Token).WaitAsync(timeout.Token);
            if (path == null || File.Exists(path))
            {
                await stream.WriteAsync(new byte[] { 0 }, token);
                if (path != null) FileReceived?.Invoke(false);
                return;
            }
            var candidate = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid() + ".part");
            using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temp = candidate;
                await stream.WriteAsync(new byte[] { 1 }, timeout.Token);
                await CopyExactly(stream, output, offer.Length, timeout);
            }
            File.Move(temp, path);
            temp = null;
            FileReceived?.Invoke(true);
            await stream.WriteAsync(new byte[] { 1 }, timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ArgumentException)
        {
            if (!token.IsCancellationRequested) FileReceived?.Invoke(false);
        }
        finally
        {
            transfer.Release();
            if (temp != null)
                try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task CopyExactly(Stream input, Stream output, long remaining, CancellationTokenSource timeout,
        Action<int>? progress = null, System.Security.Cryptography.IncrementalHash? hash = null)
    {
        byte[] buffer = new byte[65536];
        long total = remaining;
        int previous = -1;
        while (remaining > 0)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            int n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), timeout.Token);
            if (n == 0) throw new EndOfStreamException();
            await output.WriteAsync(buffer.AsMemory(0, n), timeout.Token);
            hash?.AppendData(buffer, 0, n);
            remaining -= n;
            int percent = (int)(100d * (total - remaining) / total);
            if (percent != previous) progress?.Invoke(percent);
            previous = percent;
        }
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
    }
}
