using System.Net.Sockets;

namespace Clinic;

/// <summary>
/// Reusable async TCP client for control commands (with retry) and chunked file transfers (on separate connections).
/// </summary>
public sealed class ClinicClient
{
    readonly string host;
    readonly int port;
    readonly TimeSpan connectTimeout;
    readonly TimeSpan ioTimeout;

    public ClinicClient(
        string host,
        int port = 5050,
        TimeSpan? connectTimeout = null,
        TimeSpan? ioTimeout = null)
    {
        this.host = host;
        this.port = port;
        this.connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(3);
        this.ioTimeout = ioTimeout ?? TimeSpan.FromSeconds(8);
    }

    /// <summary>
    /// Opens a TCP connection, sends one Request frame, and reads one Reply frame.
    /// </summary>
    public async Task<Reply> SendOnceAsync(Request request, CancellationToken ct = default)
    {
        using var tcp = await ConnectAsync(ct);
        var stream = tcp.GetStream();

        await WithTimeoutAsync(t => Frame.Write(stream, request, t), ioTimeout, ct);
        return await WithTimeoutAsync(t => Frame.Read<Reply>(stream, t), ioTimeout, ct);
    }

    /// <summary>
    /// Sends a command with automatic retry on transient network failures while preserving the original Request.Id.
    /// Definitive business errors from the server (reply.Error != null) are returned immediately without retrying.
    /// </summary>
    public async Task<Reply> SendWithRetryAsync(Request request, int maxAttempts = 3, CancellationToken ct = default)
    {
        if (maxAttempts < 1) maxAttempts = 1;

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync(request, ct);
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < maxAttempts)
            {
                // Back off slightly before reconnecting and resending the exact same Request.Id and payload.
                await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), ct);
            }
        }
    }

    /// <summary>
    /// Uploads a file in bounded chunks over a dedicated TCP connection so normal commands never block.
    /// </summary>
    public async Task<FileRef> UploadFileAsync(
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists) throw new FileNotFoundException("Không tìm thấy tệp để tải lên", filePath);
        if (info.Length <= 0 || info.Length > Frame.MaxFileSize)
            throw new InvalidOperationException($"Kích thước tệp không hợp lệ ({info.Length} bytes)");

        string sha256 = await HashHelper.ComputeSha256Async(filePath, ct);
        Guid transferId = Guid.NewGuid();

        using var tcp = await ConnectAsync(ct);
        var stream = tcp.GetStream();

        // 1. Start transfer session on server (creates staged .part file).
        var startReq = new Request(
            Id: transferId,
            Action: Actions.UploadStart,
            FileName: info.Name,
            TotalBytes: info.Length,
            Sha256: sha256);

        var startReply = await ExchangeAsync(stream, startReq, ct);
        EnsureNoError(startReply);

        // 2. Stream bounded 64 KiB chunks in strict sequence order.
        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            byte[] buffer = new byte[Frame.ChunkSize];
            int seq = 0;
            long sentBytes = 0;

            while (true)
            {
                int read = await fs.ReadAsync(buffer, ct);
                if (read == 0) break;

                byte[] chunk = read == buffer.Length ? (byte[])buffer.Clone() : buffer[..read];
                var chunkReq = new Request(
                    Id: transferId,
                    Action: Actions.UploadChunk,
                    Seq: seq,
                    ChunkData: chunk);

                var chunkReply = await ExchangeAsync(stream, chunkReq, ct);
                EnsureNoError(chunkReply);

                sentBytes += read;
                seq++;
                progress?.Report((double)sentBytes / info.Length);
            }
        }

        // 3. Commit transfer: server verifies total size + SHA-256 and promotes file out of staging.
        var finishReq = new Request(Id: transferId, Action: Actions.UploadFinish, Sha256: sha256);
        var finishReply = await ExchangeAsync(stream, finishReq, ct);
        EnsureNoError(finishReply);

        return finishReply.File ?? throw new InvalidDataException("Server did not return FileRef");
    }

    /// <summary>
    /// Downloads a file in bounded chunks over a dedicated TCP connection, verifying SHA-256 before moving into place.
    /// </summary>
    public async Task<FileRef> DownloadFileAsync(
        string fileId,
        string destinationPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        Guid transferId = Guid.NewGuid();
        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);

        string tempPath = $"{destinationPath}.{transferId:N}.part";

        try
        {
            using var tcp = await ConnectAsync(ct);
            var stream = tcp.GetStream();

            // 1. Request file metadata (size + expected SHA-256).
            var startReq = new Request(Id: transferId, Action: Actions.DownloadStart, FileId: fileId);
            var startReply = await ExchangeAsync(stream, startReq, ct);
            EnsureNoError(startReply);

            var meta = startReply.File ?? throw new InvalidDataException("Missing file metadata");
            if (meta.Size <= 0 || !HashHelper.IsValidSha256(meta.Sha256))
                throw new InvalidDataException("Invalid file metadata from server");

            // 2. Fetch chunks sequentially into a temporary .part file.
            long receivedBytes = 0;
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                int seq = 0;
                while (true)
                {
                    var chunkReq = new Request(Id: transferId, Action: Actions.DownloadChunk, FileId: fileId, Seq: seq);
                    var chunkReply = await ExchangeAsync(stream, chunkReq, ct);
                    EnsureNoError(chunkReply);

                    if (chunkReply.Seq != seq || chunkReply.ChunkData is null || chunkReply.ChunkData.Length == 0)
                        throw new InvalidDataException($"Invalid chunk at sequence {seq}");

                    await fs.WriteAsync(chunkReply.ChunkData, ct);
                    receivedBytes += chunkReply.ChunkData.Length;
                    seq++;
                    progress?.Report((double)receivedBytes / meta.Size);

                    if (chunkReply.IsLast || receivedBytes >= meta.Size)
                        break;
                }
            }

            // 3. Verify exact byte count and SHA-256 before promoting to destinationPath.
            if (receivedBytes != meta.Size)
                throw new InvalidDataException($"Incomplete download: expected {meta.Size}, got {receivedBytes}");

            string actualSha256 = await HashHelper.ComputeSha256Async(tempPath, ct);
            if (!string.Equals(actualSha256, meta.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 mismatch on downloaded file");

            File.Move(tempPath, destinationPath, overwrite: true);
            return meta;
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Network/timeout errors that are safe to retry with the same Request.Id.
    /// </summary>
    public static bool IsTransient(Exception ex) =>
        ex is SocketException or IOException or TimeoutException;

    async Task<TcpClient> ConnectAsync(CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await WithTimeoutAsync(t => tcp.ConnectAsync(host, port, t).AsTask(), connectTimeout, ct);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    async Task<Reply> ExchangeAsync(NetworkStream stream, Request request, CancellationToken ct)
    {
        await WithTimeoutAsync(t => Frame.Write(stream, request, t), ioTimeout, ct);
        return await WithTimeoutAsync(t => Frame.Read<Reply>(stream, t), ioTimeout, ct);
    }

    static void EnsureNoError(Reply reply)
    {
        if (reply.Error != null)
            throw new InvalidOperationException(reply.Error);
    }

    static async Task WithTimeoutAsync(Func<CancellationToken, Task> action, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            await action(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Quá thời gian chờ ({timeout.TotalSeconds:0.#}s)");
        }
    }

    static async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> action, TimeSpan timeout, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        try
        {
            return await action(linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Quá thời gian chờ ({timeout.TotalSeconds:0.#}s)");
        }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
