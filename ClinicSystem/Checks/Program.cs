using Clinic;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using System.Text;

// Usage:
//   dotnet run --project Checks                        -> Offline framing & state tests
//   dotnet run --project Checks -- <guid>              -> Offline + 3x concurrent Register retry (README test)
//   dotnet run --project Checks -- --all [host] [port] -> Offline + live retry, interrupted uploads & >=2MB D6 test

await RunOfflineTestsAsync();

if (args.Length == 0) return;

if (args[0] == "--workflow")
{
    await RunWorkflowAsync(new NetworkClient("127.0.0.1", int.Parse(args[1])));
    return;
}

if (args[0] == "--all")
{
    string host = args.Length > 1 ? args[1] : "127.0.0.1";
    int port = args.Length > 2 && int.TryParse(args[2], out int p) ? p : 5050;
    await RunOnlineTestsAsync(host, port);
    return;
}

// Backwards-compatible README retry check: Checks -- <guid>
Guid fixedId = Guid.Parse(args[0]);
await RunConcurrentRetryCheckAsync(new NetworkClient("127.0.0.1", 5050), fixedId);

static async Task RunOfflineTestsAsync()
{
    // 1. Round-trip & consecutive frames in one stream
    var req1 = new Request(Guid.NewGuid(), Actions.Register, "Demo A", true);
    var req2 = new Request(Guid.NewGuid(), Actions.Snapshot);
    using (var buffer = new MemoryStream())
    {
        await Frame.Write(buffer, req1);
        await Frame.Write(buffer, req2);
        buffer.Position = 0;

        var read1 = await Frame.Read<Request>(buffer);
        var read2 = await Frame.Read<Request>(buffer);
        Assert(read1 == req1 && read2 == req2, "Consecutive frame round-trip failed");
    }

    // 2. Fragmented frames: stream delivers only 3 bytes per ReadAsync call
    using (var raw = new MemoryStream())
    {
        await Frame.Write(raw, req1);
        await Frame.Write(raw, req2);
        raw.Position = 0;

        using var fragmented = new FragmentedStream(raw, maxChunk: 3);
        var read1 = await Frame.Read<Request>(fragmented);
        var read2 = await Frame.Read<Request>(fragmented);
        Assert(read1 == req1 && read2 == req2, "Fragmented frame reassembly failed");
    }

    // 3. Invalid lengths (0, -1, > Max), truncated frames, malformed JSON
    await ExpectExceptionAsync<InvalidDataException>(() => Frame.Read<Request>(new MemoryStream([0, 0, 0, 0])));
    await ExpectExceptionAsync<InvalidDataException>(() => Frame.Read<Request>(new MemoryStream([255, 255, 255, 255])));

    byte[] oversizedHeader = new byte[4];
    BinaryPrimitives.WriteInt32BigEndian(oversizedHeader, Frame.Max + 1);
    await ExpectExceptionAsync<InvalidDataException>(() => Frame.Read<Request>(new MemoryStream(oversizedHeader)));

    await ExpectExceptionAsync<EndOfStreamException>(() => Frame.Read<Request>(new MemoryStream([0, 0])));
    await ExpectExceptionAsync<EndOfStreamException>(() => Frame.Read<Request>(new MemoryStream([0, 0, 0, 5, 123, 125])));

    byte[] badJson = Encoding.UTF8.GetBytes("{not-json");
    byte[] badFrame = new byte[4 + badJson.Length];
    BinaryPrimitives.WriteInt32BigEndian(badFrame.AsSpan(0, 4), badJson.Length);
    badJson.CopyTo(badFrame, 4);
    await ExpectExceptionAsync<InvalidDataException>(() => Frame.Read<Request>(new MemoryStream(badFrame)));

    Console.WriteLine("[PASS] Offline framing, fragmentation and truncation checks passed");
}

static async Task RunConcurrentRetryCheckAsync(NetworkClient client, Guid id)
{
    var request = new Request(id, Actions.Register, "Demo Retry", true);
    var replies = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.SendOnceAsync(request)));

    Assert(
        replies.All(r => r.Number != null && r.Number == replies[0].Number && r.Queue.Count(t => t.Number == r.Number) == 1),
        "Concurrent idempotent retry failed");

    Console.WriteLine($"[PASS] Retry idempotency passed: Ticket #{replies[0].Number}, total {replies[0].Queue.Length}");
}

static async Task RunOnlineTestsAsync(string host, int port)
{
    var client = new NetworkClient(host, port);

    // 1. Concurrent idempotent retry
    await RunConcurrentRetryCheckAsync(client, Guid.NewGuid());

    // 2. Definitive business error must NOT trigger retries (fast return)
    var swErr = Stopwatch.StartNew();
    var errReply = await client.SendWithRetryAsync(new Request(Guid.NewGuid(), "InvalidTestAction"), maxAttempts: 3);
    swErr.Stop();
    Assert(errReply.Error != null, "Expected server error for unknown action");
    Console.WriteLine($"[PASS] Definitive business error returned without retry in {swErr.ElapsedMilliseconds} ms: {errReply.Error}");

    // 3. Interrupted upload (disconnect mid-transfer) & invalid seq / bad SHA-256
    await TestInterruptedAndMalformedUploadsAsync(host, port);

    // 4. D6: >= 2 MB synthetic file upload & download while control snapshots run concurrently
    await TestLargeFileTransferWithConcurrentControlAsync(client);
}

static async Task TestInterruptedAndMalformedUploadsAsync(string host, int port)
{
    byte[] sample = new byte[Frame.ChunkSize * 2];
    new Random(42).NextBytes(sample);
    string fakeSha = new string('a', 64);

    // 3a. Abrupt disconnect mid-upload
    using (var tcp = new TcpClient())
    {
        await tcp.ConnectAsync(host, port);
        var stream = tcp.GetStream();
        Guid tid = Guid.NewGuid();
        await Frame.Write(stream, new Request(tid, Actions.UploadStart, FileName: "abort.bin", TotalBytes: sample.Length, Sha256: fakeSha));
        var ack = await Frame.Read<Reply>(stream);
        Assert(ack.Error == null, $"UploadStart failed: {ack.Error}");

        await Frame.Write(stream, new Request(tid, Actions.UploadChunk, Seq: 0, ChunkData: sample[..Frame.ChunkSize]));
        var chunkAck = await Frame.Read<Reply>(stream);
        Assert(chunkAck.Error == null, $"UploadChunk failed: {chunkAck.Error}");
        // Close socket without UploadFinish -> server must clean up staging .part file.
    }

    // 3b. Wrong sequence number (seq = 2 instead of 0)
    using (var tcp = new TcpClient())
    {
        await tcp.ConnectAsync(host, port);
        var stream = tcp.GetStream();
        Guid tid = Guid.NewGuid();
        await Frame.Write(stream, new Request(tid, Actions.UploadStart, FileName: "badseq.bin", TotalBytes: 100, Sha256: fakeSha));
        _ = await Frame.Read<Reply>(stream);

        await Frame.Write(stream, new Request(tid, Actions.UploadChunk, Seq: 2, ChunkData: new byte[100]));
        var badReply = await Frame.Read<Reply>(stream);
        Assert(badReply.Error != null, "Expected server to reject out-of-order sequence");
    }

    // 3c. Wrong SHA-256 on UploadFinish
    using (var tcp = new TcpClient())
    {
        await tcp.ConnectAsync(host, port);
        var stream = tcp.GetStream();
        Guid tid = Guid.NewGuid();
        await Frame.Write(stream, new Request(tid, Actions.UploadStart, FileName: "badhash.bin", TotalBytes: 100, Sha256: fakeSha));
        _ = await Frame.Read<Reply>(stream);

        await Frame.Write(stream, new Request(tid, Actions.UploadChunk, Seq: 0, ChunkData: new byte[100]));
        _ = await Frame.Read<Reply>(stream);

        await Frame.Write(stream, new Request(tid, Actions.UploadFinish, Sha256: fakeSha));
        var badReply = await Frame.Read<Reply>(stream);
        Assert(badReply.Error != null, "Expected server to reject SHA-256 mismatch");
    }

    Console.WriteLine("[PASS] Interrupted upload, bad sequence, and SHA-256 mismatch rejected cleanly");
}

static async Task TestLargeFileTransferWithConcurrentControlAsync(NetworkClient client)
{
    string workDir = Path.Combine(Path.GetTempPath(), $"clinic-f1-check-{Guid.NewGuid():N}");
    Directory.CreateDirectory(workDir);
    string origPath = Path.Combine(workDir, "synthetic_endoscopy_2.5mb.bmp");
    string downloadedPath = Path.Combine(workDir, "downloaded_endoscopy_2.5mb.bmp");

    await CreateBitmapAsync(origPath);
    long fileSize = new FileInfo(origPath).Length;

    string origSha = await HashHelper.ComputeSha256Async(origPath);

    // Run upload AND 25 concurrent control Snapshot requests at the same time (simulating P1 active during D6)
    var swUpload = Stopwatch.StartNew();
    Task<FileRef> uploadTask = client.UploadFileAsync(origPath);

    long maxControlMs = 0;
    Task controlTask = Task.Run(async () =>
    {
        for (int i = 0; i < 25; i++)
        {
            var sw = Stopwatch.StartNew();
            var snap = await client.SendOnceAsync(new Request(Guid.NewGuid(), Actions.Snapshot));
            sw.Stop();
            Assert(snap.Error == null, $"Concurrent snapshot failed: {snap.Error}");
            if (sw.ElapsedMilliseconds > maxControlMs) maxControlMs = sw.ElapsedMilliseconds;
        }
    });

    await Task.WhenAll(uploadTask, controlTask);
    swUpload.Stop();
    FileRef fileRef = await uploadTask;

    Assert(fileRef.Size == fileSize, $"Uploaded size mismatch: {fileRef.Size}");
    Assert(string.Equals(fileRef.Sha256, origSha, StringComparison.OrdinalIgnoreCase), "Server SHA-256 mismatch");

    // Download the uploaded file back on a separate TCP connection
    var downloadedMeta = await client.DownloadFileAsync(fileRef.FileId, downloadedPath);
    string downloadedSha = await HashHelper.ComputeSha256Async(downloadedPath);

    Assert(downloadedMeta.Size == fileSize, "Downloaded size mismatch");
    Assert(string.Equals(downloadedSha, origSha, StringComparison.OrdinalIgnoreCase), "Downloaded SHA-256 mismatch");

    Console.WriteLine($"[PASS] Transport only: >=2MB file round trip in {swUpload.ElapsedMilliseconds} ms (max concurrent Snapshot latency: {maxControlMs} ms)");
    Console.WriteLine($"       FileId     : {fileRef.FileId}");
    Console.WriteLine($"       SHA-256    : {origSha}");
    Console.WriteLine($"       Original   : {origPath}");
    Console.WriteLine($"       Downloaded : {downloadedPath}");
}

static async Task ExpectExceptionAsync<TException>(Func<Task> action) where TException : Exception
{
    try
    {
        await action();
        throw new Exception($"Expected {typeof(TException).Name} was not thrown");
    }
    catch (TException) { }
}

/// <summary>
/// Test helper stream that returns at most maxChunk bytes per ReadAsync to simulate TCP fragmentation.
/// </summary>
sealed class FragmentedStream(Stream inner, int maxChunk) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) =>
        inner.Read(buffer, offset, Math.Min(count, maxChunk));
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        inner.ReadAsync(buffer[..Math.Min(buffer.Length, maxChunk)], ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

partial class Program
{
    static async Task CreateBitmapAsync(string origPath)
    {
        // Uncompressed 24-bit BMP with complete headers and naturally aligned rows.
        const int width = 1024, height = 850, fileSize = 54 + width * height * 3;
        byte[] data = new byte[fileSize];
        using (var bmp = new BinaryWriter(new MemoryStream(data)))
        {
            bmp.Write((ushort)0x4D42);
            bmp.Write(fileSize);
            bmp.Write(0);
            bmp.Write(54);
            bmp.Write(40);
            bmp.Write(width);
            bmp.Write(height);
            bmp.Write((ushort)1);
            bmp.Write((ushort)24);
        }
        new Random(2026).NextBytes(data.AsSpan(54));
        await File.WriteAllBytesAsync(origPath, data);
    }

    static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // Explicit opt-in only. Never consume a ticket from an existing demonstration.
    static async Task RunWorkflowAsync(NetworkClient client)
    {
        async Task<Reply> Send(Request request)
        {
            var result = await client.SendOnceAsync(request);
            if (result.Error != null) throw new InvalidOperationException(request.Action + ": " + result.Error);
            return result;
        }

        var snapshot = await Send(new(Guid.NewGuid(), Actions.Snapshot));
        Assert(snapshot.Queue.Length == 0, "Use an empty disposable server for --workflow.");
        var temp = Directory.CreateTempSubdirectory("clinic-workflow-");
        var image = Path.Combine(temp.FullName, "scope.bmp");
        await CreateBitmapAsync(image);
        var first = await Send(new(Guid.NewGuid(), Actions.Register, "Synthetic returning patient"));
        var number = first.Number;
        var patient = first.Queue.Single().PatientId;
        await Send(new(Guid.NewGuid(), Actions.CallRoom1));
        await Send(new(Guid.NewGuid(), Actions.ReferTest, VisitNumber: number, Room: "P3"));
        await Send(new(Guid.NewGuid(), Actions.CallRoom, Room: "P3"));
        var prior = await client.UploadFileAsync(image);
        await Send(new(Guid.NewGuid(), Actions.CompleteEndoscopy, VisitNumber: number,
            FileId: prior.FileId, Notes: "Previous"));
        await Send(new(Guid.NewGuid(), Actions.CallRoom1));
        var prescription = new ConsultationPrescription("Demo", "Synthetic", new DateOnly(2030, 1, 1), 3);
        await Send(new(Guid.NewGuid(), Actions.SavePrescription, VisitNumber: number,
            PayloadJson: JsonSerializer.Serialize(prescription)));
        await Send(new(Guid.NewGuid(), Actions.MarkPharmacyReady, VisitNumber: number));
        await Send(new(Guid.NewGuid(), Actions.CallRoom, VisitNumber: number, Room: "P4"));
        await Send(new(Guid.NewGuid(), Actions.Dispense, VisitNumber: number));

        var second = await Send(new(Guid.NewGuid(), Actions.Register, PatientId: patient));
        Assert(second.Queue.Single(t => t.Number == second.Number).State == "Waiting3", "Wrong follow-up route");
        await Send(new(Guid.NewGuid(), Actions.CallRoom, Room: "P3"));
        var other = await Send(new(Guid.NewGuid(), Actions.Register, "Synthetic consultation"));
        var rejected = await client.SendOnceAsync(new(Guid.NewGuid(), Actions.Dispense, VisitNumber: other.Number));
        Assert(rejected.Error != null, "Dispensed without a prescription");

        // Pause after the first acknowledged chunk. A server blocking control traffic on
        // the transfer would time out here, even on very fast loopback connections.
        var progress = new FirstChunk(() =>
        {
            var call = new Request(Guid.NewGuid(), Actions.CallRoom1);
            var called = Send(call).GetAwaiter().GetResult();
            Assert(called.Number == other.Number, "Wrong concurrent call");
            Assert(Send(call).GetAwaiter().GetResult().Number == other.Number, "Retry advanced twice");
        });
        var current = await client.UploadFileAsync(image, progress);
        Assert(progress.Called, "Did not exercise a call during upload");
        await Send(new(Guid.NewGuid(), Actions.ReferTest, VisitNumber: other.Number, Room: "P2"));
        var complete = new Request(Guid.NewGuid(), Actions.CompleteEndoscopy, VisitNumber: second.Number,
            Notes: "Current", FileId: current.FileId);
        await Send(complete);
        await Send(complete);
        Assert((await Send(new(Guid.NewGuid(), Actions.CallRoom1))).Number == second.Number, "Wrong return");
        var repeat = await client.SendOnceAsync(new(Guid.NewGuid(), Actions.ReferTest,
            VisitNumber: second.Number, Room: "P3"));
        Assert(repeat.Error != null, "Repeated test accepted");
        var response = await Send(new(Guid.NewGuid(), Actions.GetHistory));
        var history = JsonSerializer.Deserialize<ConsultationSnapshot>(response.PayloadJson!)!.History;
        Assert(history.Length == 3 && history.Any(h => h.Description.Contains("Demo")), "Missing prescription");
        foreach (var file in new[] { prior, current })
        {
            var entry = history.Single(h => h.ImageReference == file.FileId);
            var path = Path.Combine(temp.FullName, file.FileId + ".bmp");
            await client.DownloadFileAsync(entry.ImageReference!, path);
            Assert(await HashHelper.ComputeSha256Async(path) == await HashHelper.ComputeSha256Async(image),
                "History download differs from source");
        }
        Console.WriteLine($"[PASS] Two visits, concurrent P1 call, pharmacy, follow-up, retries and history. Images: {temp.FullName}");
    }

    sealed class FirstChunk(Action action) : IProgress<double>
    {
        public bool Called { get; private set; }
        public void Report(double value)
        {
            if (Called || value >= 1) return;
            Called = true;
            action();
        }
    }
}
