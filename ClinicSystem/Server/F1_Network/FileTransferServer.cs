using System.Text.Json;
using Clinic;

/// <summary>
/// Manages chunked file uploads and downloads on dedicated TCP connections.
/// Incomplete uploads stay in .staging/ and are only moved into files/ after size and SHA-256 verification.
/// </summary>
sealed class FileTransferServer
{
    readonly string stagingDir;
    readonly string filesDir;
    readonly TimeSpan chunkTimeout = TimeSpan.FromSeconds(15);

    public FileTransferServer(string? rootDir = null)
    {
        string root = rootDir ?? Path.Combine(AppContext.BaseDirectory, "uploads");
        stagingDir = Path.Combine(root, ".staging");
        filesDir = Path.Combine(root, "files");
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(filesDir);
    }

    /// <summary>
    /// Helper for F4 (ClinicalService): checks whether a completed, verified file exists.
    /// </summary>
    public bool Exists(string? fileId) =>
        IsValidFileId(fileId) && File.Exists(BinPath(fileId!)) && File.Exists(MetaPath(fileId!));

    /// <summary>
    /// Helper for F4: returns verified metadata (FileId, FileName, Size, Sha256) for a stored file.
    /// </summary>
    public FileRef? GetMeta(string? fileId)
    {
        if (!Exists(fileId)) return null;
        string json = File.ReadAllText(MetaPath(fileId!));
        return JsonSerializer.Deserialize<FileRef>(json);
    }

    /// <summary>
    /// Helper for F4 & verification: returns the on-disk path of a completed stored file.
    /// </summary>
    public string? GetStoredPath(string? fileId) => Exists(fileId) ? BinPath(fileId!) : null;

    /// <summary>
    /// Deletes abandoned .part staging files older than maxAge (e.g., left behind after a power loss).
    /// </summary>
    public int CleanupAbandoned(TimeSpan maxAge)
    {
        int removed = 0;
        DateTime cutoff = DateTime.UtcNow - maxAge;
        foreach (string path in Directory.EnumerateFiles(stagingDir))
        {
            if (!path.EndsWith(".part", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                if (File.GetLastWriteTimeUtc(path) < cutoff)
                {
                    File.Delete(path);
                    removed++;
                }
            }
            catch { }
        }
        return removed;
    }

    /// <summary>
    /// Handles a full chunked upload session on its own TCP connection:
    /// UploadStart -> N x UploadChunk -> UploadFinish.
    /// </summary>
    public async Task HandleUploadAsync(Stream stream, Request startReq, CancellationToken ct)
    {
        if (startReq.Id == Guid.Empty)
        {
            await SendErrorAsync(stream, "Thiếu TransferId", ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(startReq.FileName))
        {
            await SendErrorAsync(stream, "Thiếu tên tệp", ct);
            return;
        }
        if (startReq.TotalBytes is not (> 0 and <= Frame.MaxFileSize))
        {
            await SendErrorAsync(stream, $"Kích thước tệp vượt giới hạn ({Frame.MaxFileSize} bytes)", ct);
            return;
        }
        if (!HashHelper.IsValidSha256(startReq.Sha256))
        {
            await SendErrorAsync(stream, "Mã SHA-256 không hợp lệ", ct);
            return;
        }

        Guid transferId = startReq.Id;
        long expectedSize = startReq.TotalBytes.Value;
        string expectedSha256 = startReq.Sha256!.ToLowerInvariant();
        string safeFileName = Path.GetFileName(startReq.FileName.Trim());
        string stagingPath = Path.Combine(stagingDir, $"{transferId:N}.part");
        bool committed = false;

        try
        {
            // Acknowledge UploadStart so the client can begin streaming chunks.
            await WriteWithTimeoutAsync(stream, new Reply([]), ct);

            long bytesWritten = 0;
            int expectedSeq = 0;
            Request? finishReq = null;

            await using (var fs = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                while (true)
                {
                    var req = await ReadWithTimeoutAsync(stream, ct);

                    if (req.Id != transferId)
                    {
                        await SendErrorAsync(stream, "Sai TransferId trong phiên tải lên", ct);
                        return;
                    }

                    if (req.Action == Actions.UploadChunk)
                    {
                        if (req.Seq != expectedSeq)
                        {
                            await SendErrorAsync(stream, $"Sai thứ tự chunk: mong đợi {expectedSeq}, nhận {req.Seq}", ct);
                            return;
                        }
                        if (req.ChunkData is not { Length: > 0 and <= Frame.MaxChunkSize })
                        {
                            await SendErrorAsync(stream, "Kích thước chunk không hợp lệ", ct);
                            return;
                        }
                        if (bytesWritten + req.ChunkData.Length > expectedSize)
                        {
                            await SendErrorAsync(stream, "Dữ liệu vượt quá TotalBytes đã khai báo", ct);
                            return;
                        }

                        await fs.WriteAsync(req.ChunkData, ct);
                        bytesWritten += req.ChunkData.Length;
                        expectedSeq++;

                        await WriteWithTimeoutAsync(stream, new Reply([], Seq: req.Seq), ct);
                    }
                    else if (req.Action == Actions.UploadFinish)
                    {
                        finishReq = req;
                        break;
                    }
                    else
                    {
                        await SendErrorAsync(stream, $"Hành động không hợp lệ khi đang tải lên: {req.Action}", ct);
                        return;
                    }
                }
            }

            // Validate complete byte count and SHA-256 before moving file out of staging.
            if (bytesWritten != expectedSize)
            {
                await SendErrorAsync(stream, $"Thiếu dữ liệu: nhận {bytesWritten}/{expectedSize} bytes", ct);
                return;
            }

            if (finishReq?.Sha256 != null &&
                !string.Equals(finishReq.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                await SendErrorAsync(stream, "SHA-256 ở UploadFinish không khớp UploadStart", ct);
                return;
            }

            string actualSha256 = await HashHelper.ComputeSha256Async(stagingPath, ct);
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                await SendErrorAsync(stream, "SHA-256 tệp không khớp (dữ liệu bị hỏng)", ct);
                return;
            }

            // Atomically promote verified file from .staging/ into files/.
            string fileId = Guid.NewGuid().ToString("N");
            var meta = new FileRef(fileId, safeFileName, expectedSize, actualSha256);

            string tempMetaPath = Path.Combine(stagingDir, $"{fileId}.meta.tmp");
            await File.WriteAllTextAsync(tempMetaPath, JsonSerializer.Serialize(meta), ct);

            File.Move(stagingPath, BinPath(fileId), overwrite: true);
            File.Move(tempMetaPath, MetaPath(fileId), overwrite: true);
            committed = true;

            await WriteWithTimeoutAsync(stream, new Reply([], File: meta), ct);
        }
        finally
        {
            if (!committed) TryDelete(stagingPath);
        }
    }

    /// <summary>
    /// Handles a full chunked download session on its own TCP connection:
    /// DownloadStart -> N x DownloadChunk.
    /// </summary>
    public async Task HandleDownloadAsync(Stream stream, Request startReq, CancellationToken ct)
    {
        var meta = GetMeta(startReq.FileId);
        if (meta is null)
        {
            await SendErrorAsync(stream, "Không tìm thấy tệp trên máy chủ", ct);
            return;
        }

        string fileId = meta.FileId;
        await WriteWithTimeoutAsync(stream, new Reply([], File: meta), ct);

        await using var fs = new FileStream(BinPath(fileId), FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] buffer = new byte[Frame.ChunkSize];

        while (true)
        {
            var req = await ReadWithTimeoutAsync(stream, ct);
            if (req.Action != Actions.DownloadChunk || req.FileId != fileId || req.Seq is not >= 0)
            {
                await SendErrorAsync(stream, "Yêu cầu DownloadChunk không hợp lệ", ct);
                return;
            }

            long offset = (long)req.Seq.Value * Frame.ChunkSize;
            if (offset >= meta.Size)
            {
                await SendErrorAsync(stream, $"Chunk {req.Seq} vượt quá kích thước tệp", ct);
                return;
            }

            fs.Position = offset;
            int read = await fs.ReadAsync(buffer, ct);
            byte[] chunk = read == buffer.Length ? (byte[])buffer.Clone() : buffer[..read];
            bool isLast = offset + read >= meta.Size;

            await WriteWithTimeoutAsync(stream, new Reply([], Seq: req.Seq, ChunkData: chunk, IsLast: isLast), ct);
            if (isLast) break;
        }
    }

    string BinPath(string fileId) => Path.Combine(filesDir, $"{fileId}.bin");
    string MetaPath(string fileId) => Path.Combine(filesDir, $"{fileId}.meta.json");

    static bool IsValidFileId(string? fileId) =>
        !string.IsNullOrEmpty(fileId) && fileId.Length == 32 && Guid.TryParseExact(fileId, "N", out _);

    async Task<Request> ReadWithTimeoutAsync(Stream stream, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(chunkTimeout);
        return await Frame.Read<Request>(stream, linked.Token);
    }

    async Task WriteWithTimeoutAsync(Stream stream, Reply reply, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(chunkTimeout);
        await Frame.Write(stream, reply, linked.Token);
    }

    Task SendErrorAsync(Stream stream, string message, CancellationToken ct) =>
        WriteWithTimeoutAsync(stream, new Reply([], Error: message), ct);

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
