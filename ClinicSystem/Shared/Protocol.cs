using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Clinic;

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
