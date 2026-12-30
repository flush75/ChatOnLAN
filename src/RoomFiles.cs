using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace ChatOnLAN;

public sealed partial class LanEngine
{
    internal event Action<Guid, Peer, int>? UploadProgress;

    private Task<T> RunTransfer<T>(Func<Task<T>> work)
    {
        var task = Task.Run(work, stopping);
        Track(task);
        return task;
    }

    internal Task<Message> ShareAsync(string source, string caption, Action<int>? progress = null) =>
        RunTransfer(() => PrepareAsync(source, caption, progress));

    private async Task<Message> PrepareAsync(string source, string caption, Action<int>? progress)
    {
        Guid id = Guid.NewGuid();
        string path = store.ContentPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            using var input = File.OpenRead(source);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await CopyExactly(input, output, input.Length, timeout, progress, hash);
            var file = new Attachment(Path.GetFileName(source), input.Length, Convert.ToHexString(hash.GetHashAndReset()));
            if (!file.Valid) throw new InvalidDataException();
            timeout.Token.ThrowIfCancellationRequested();
            // The body remains readable on v1 clients that ignore optional metadata.
            string summary = string.Format(Texts.T("fileSummary"), file.Name, file.Size);
            return Publish(id, caption.Length == 0 ? summary : caption + "\n" + summary, file);
        }
        catch
        {
            RemovePartial(path);
            throw;
        }
    }

    private async Task ServeAsync(PeerEvent request, IPAddress source, NetworkStream stream, CancellationToken token)
    {
        if (!KnownSender(request, source, out var peer) || request.FileId == Guid.Empty) return;
        var id = request.FileId;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var message = store.Read(id: id).SingleOrDefault();
            if (message?.AuthorId != settings.Id || message.File is not { } file) return;
            using var input = File.OpenRead(store.ContentPath(id));
            if (input.Length != file.Size) return;
            await stream.WriteAsync(new byte[] { 1 }, timeout.Token);
            UploadProgress?.Invoke(id, peer, 0);
            await CopyExactly(input, stream, file.Size, timeout,
                n => UploadProgress?.Invoke(id, peer, Math.Min(n, 99)));
            byte[] ack = new byte[1];
            await stream.ReadExactlyAsync(ack, timeout.Token);
            UploadProgress?.Invoke(id, peer, ack[0] == 1 ? 100 : -1);
        }
        catch (Exception ex) when (TransferError(ex))
        {
            UploadProgress?.Invoke(id, peer, -1);
        }
    }

    internal Task<bool> DownloadAsync(Message message, string destination, Action<int>? progress = null,
        CancellationToken cancel = default) =>
        RunTransfer(() => FetchAsync(message, destination, progress, cancel));

    private async Task<bool> FetchAsync(Message message, string destination, Action<int>? progress,
        CancellationToken cancel)
    {
        if (message.File is not { Valid: true } file || File.Exists(destination) ||
            !peers.TryGetValue(message.AuthorId, out var peer) || peer.EventPort == 0) return false;
        string? temp = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping, cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var client = new TcpClient();
            await client.ConnectAsync(peer.Address, peer.EventPort, timeout.Token);
            using var stream = client.GetStream();
            var request = new PeerEvent(1, settings.Id, peer.Id, "download-v1", FileId: message.Id);
            var payload = JsonSerializer.SerializeToUtf8Bytes(request);
            var header = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            await stream.WriteAsync(header, timeout.Token);
            await stream.WriteAsync(payload, timeout.Token);
            var ack = new byte[1];
            await stream.ReadExactlyAsync(ack, timeout.Token);
            if (ack[0] != 1) return false;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var candidate = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, Guid.NewGuid() + ".part");
            await using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temp = candidate;
                await CopyExactly(stream, output, file.Size, timeout, progress, hash);
            }
            if (Convert.ToHexString(hash.GetHashAndReset()) != file.Digest) return false;
            timeout.Token.ThrowIfCancellationRequested();
            File.Move(temp, destination);
            temp = null;
            try { await stream.WriteAsync(ack, timeout.Token); }
            catch (Exception ex) when (TransferError(ex)) { } // Already saved locally.
            return true;
        }
        catch (Exception ex) when (TransferError(ex)) { return false; }
        finally { if (temp != null) RemovePartial(temp); }
    }

    private static bool TransferError(Exception ex) => ex is IOException or SocketException or
        OperationCanceledException or UnauthorizedAccessException or ObjectDisposedException or Microsoft.Data.Sqlite.SqliteException;

    private static void RemovePartial(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (TransferError(ex)) { }
    }
}
