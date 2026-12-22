using System.Net.Sockets;

namespace Clinic;

public sealed partial class NetworkClient
{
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

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
