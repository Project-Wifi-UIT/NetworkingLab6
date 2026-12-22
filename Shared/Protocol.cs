using System.Buffers.Binary;
using System.Text.Json;

namespace Clinic;

public record Request(Guid Id, string Action, string Name = "", bool Appointment = false);
public record Ticket(long Number, string Name, bool Appointment, string State);
public record Reply(Ticket[] Queue, long? Number = null, string? Error = null);

public static class Frame
{
    const int Max = 16 * 1024 * 1024;
    static void Validate(int size)
    {
        if (size is < 1 or > Max) throw new InvalidDataException("Invalid frame size");
    }

    public static async Task Write<T>(Stream stream, T message)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(message);
        Validate(data.Length);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        await stream.WriteAsync(header);
        await stream.WriteAsync(data);
    }

    public static async Task<T> Read<T>(Stream stream)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        Validate(length);
        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data);
        return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException("Empty message");
    }
}
