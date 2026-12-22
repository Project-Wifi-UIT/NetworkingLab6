using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Clinic;

/// <summary>
/// Action names shared across F1 (network), F2 (queue/P1), F3 (SQLite/reception), and F4 (rooms 2-4).
/// </summary>
public static class Actions
{
    // Core & Reception (F1 / F3)
    public const string Snapshot = "Snapshot";
    public const string Register = "Register";
    public const string RegisterBatch = "RegisterBatch";
    public const string LookupPatient = "LookupPatient";

    // Room 1 & Scheduling (F2)
    public const string CallRoom1 = "CallRoom1";
    public const string SaveExam = "SaveExam";
    public const string ReferTest = "ReferTest";
    public const string SavePrescription = "SavePrescription";

    // Rooms 2-4 & History (F4)
    public const string CallRoom = "CallRoom";
    public const string CompleteHearing = "CompleteHearing";
    public const string CompleteEndoscopy = "CompleteEndoscopy";
    public const string MarkPharmacyReady = "MarkPharmacyReady";
    public const string Dispense = "Dispense";
    public const string GetHistory = "GetHistory";

    // Chunked File Transfer on separate TCP connections (F1)
    public const string UploadStart = "UploadStart";
    public const string UploadChunk = "UploadChunk";
    public const string UploadFinish = "UploadFinish";
    public const string DownloadStart = "DownloadStart";
    public const string DownloadChunk = "DownloadChunk";
}

/// <summary>
/// Metadata of a verified file stored on the server. Passed to F4 after upload completes.
/// </summary>
public record FileRef(string FileId, string FileName, long Size, string Sha256);

/// <summary>
/// Client-to-server request. The first 4 parameters stay backwards-compatible with starter code.
/// </summary>
public record Request(
    Guid Id,
    string Action,
    string Name = "",
    bool Appointment = false,
    // Optional clinical / queue / reception fields for F2-F4
    string? PatientId = null,
    long? VisitNumber = null,
    string? Room = null,
    string? Notes = null,
    string? AppointmentTime = null,
    // Optional chunked file transfer & attachment fields for F1/F4
    string? FileId = null,
    string? FileName = null,
    long? TotalBytes = null,
    int? Seq = null,
    byte[]? ChunkData = null,
    string? Sha256 = null,
    // Optional JSON extension for structured F2-F4 payloads (batch, prescription, etc.)
    string? PayloadJson = null
);

/// <summary>
/// Queue entry returned in snapshots. First 4 parameters stay backwards-compatible with starter code.
/// </summary>
public record Ticket(
    long Number,
    string Name,
    bool Appointment,
    string State,
    string? PatientId = null,
    int? ProjectedPosition = null,
    string? Lane = null
);

/// <summary>
/// Server-to-client reply. First 3 parameters stay backwards-compatible with starter code.
/// </summary>
public record Reply(
    Ticket[] Queue,
    long? Number = null,
    string? Error = null,
    // Optional file transfer fields for F1/F4
    FileRef? File = null,
    int? Seq = null,
    byte[]? ChunkData = null,
    bool IsLast = false,
    // Optional JSON extension for F2-F4 (dated history, patient lookup, batch results)
    string? PayloadJson = null
);

/// <summary>
/// Length-prefixed TCP framing: [4-byte big-endian length][UTF-8 JSON payload].
/// </summary>
public static class Frame
{
    public const int Max = 16 * 1024 * 1024;           // 16 MiB max frame size
    public const int ChunkSize = 64 * 1024;            // 64 KiB raw data per file chunk
    public const int MaxChunkSize = 256 * 1024;        // 256 KiB hard upper bound per chunk
    public const long MaxFileSize = 32L * 1024 * 1024; // 32 MiB max upload size

    static void Validate(int size)
    {
        if (size is < 1 or > Max)
            throw new InvalidDataException($"Invalid frame size: {size}");
    }

    public static async Task Write<T>(Stream stream, T message, CancellationToken ct = default)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(message);
        Validate(data.Length);

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);

        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(data, ct);
        await stream.FlushAsync(ct);
    }

    public static async Task<T> Read<T>(Stream stream, CancellationToken ct = default)
    {
        // ReadExactlyAsync loops until all bytes arrive, handling TCP fragmentation cleanly.
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);

        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        Validate(length);

        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data, ct);

        try
        {
            return JsonSerializer.Deserialize<T>(data)
                ?? throw new InvalidDataException("Empty message");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed JSON frame", ex);
        }
    }
}

/// <summary>
/// Small SHA-256 helper shared by client and server to verify end-to-end file integrity.
/// </summary>
public static class HashHelper
{
    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexStringLower(hash);
    }

    public static bool IsValidSha256(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64) return false;
        foreach (char c in value)
        {
            bool isHex = c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
            if (!isHex) return false;
        }
        return true;
    }
}
