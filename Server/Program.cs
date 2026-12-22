using Clinic;
using System.Net;
using System.Net.Sockets;

var store = new Store();
var listener = new TcpListener(IPAddress.Parse(args.FirstOrDefault() ?? "127.0.0.1"), 5050);
listener.Start();
Console.WriteLine($"Clinic listening on {listener.LocalEndpoint}");
while (true)
{
    var peer = await listener.AcceptTcpClientAsync();
    _ = Task.Run(() => Serve(peer));
}

async Task Serve(TcpClient peer)
{
    using (peer)
    try
    {
        var stream = peer.GetStream();
        var request = await Frame.Read<Request>(stream).WaitAsync(TimeSpan.FromSeconds(30));
        await Frame.Write(stream, store.Handle(request));
    }
    catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
}
