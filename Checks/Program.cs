using Clinic;
using System.Net.Sockets;

var request = new Request(Guid.NewGuid(), "Register", "Demo A", true);
using var buffer = new MemoryStream();
await Frame.Write(buffer, request);
await Frame.Write(buffer, request);
buffer.Position = 0;
if (await Frame.Read<Request>(buffer) != request || await Frame.Read<Request>(buffer) != request)
    throw new Exception("Round trip failed");
try { await Frame.Read<Request>(new MemoryStream([255,255,255,255])); throw new Exception("Invalid size accepted"); }
catch (InvalidDataException) { }
try { await Frame.Read<Request>(new MemoryStream([0,0,0,2,123])); throw new Exception("Truncation missed"); }
catch (EndOfStreamException) { }
Console.WriteLine("Framing passed");
if (args.Length == 0) return;
request = request with { Id = Guid.Parse(args[0]) };
var replies = await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ =>
{
    using var client = new TcpClient();
    await client.ConnectAsync("127.0.0.1", 5050);
    await Frame.Write(client.GetStream(), request);
    return await Frame.Read<Reply>(client.GetStream());
}));
if (replies.Any(r => r.Number == null || r.Number != replies[0].Number || r.Queue.Count(t => t.Number == r.Number) != 1))
    throw new Exception("Retry failed");
Console.WriteLine($"Ticket {replies[0].Number}, total {replies[0].Queue.Length}");
