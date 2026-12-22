using System.Net;
using System.Net.Sockets;
using Clinic;

internal sealed class TcpServer(Store store, FileTransferServer fileStore)
{
    public async Task RunAsync(string bindAddress, int port)
    {
        // Clean up any leftover staging files from a previous crash, and sweep abandoned uploads periodically.
        fileStore.CleanupAbandoned(TimeSpan.Zero);
        using var serverCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
            while (await timer.WaitForNextTickAsync(serverCts.Token))
                fileStore.CleanupAbandoned(TimeSpan.FromMinutes(5));
        });

        var listener = new TcpListener(IPAddress.Parse(bindAddress), port);
        listener.Start();
        Console.WriteLine($"Clinic listening on {listener.LocalEndpoint}");

        while (true)
        {
            var peer = await listener.AcceptTcpClientAsync();
            _ = Task.Run(() => ServeAsync(peer, serverCts.Token));
        }
    }

    async Task ServeAsync(TcpClient peer, CancellationToken ct)
    {
        using (peer)
        try
        {
            peer.NoDelay = true;
            var stream = peer.GetStream();

            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(15));
            var request = await Frame.Read<Request>(stream, reqCts.Token);

            // Route file transfers to FileTransferServer on their own connection so Store's lock is never blocked.
            if (request.Action == Actions.UploadStart)
            {
                await fileStore.HandleUploadAsync(stream, request, ct);
                return;
            }
            if (request.Action == Actions.DownloadStart)
            {
                await fileStore.HandleDownloadAsync(stream, request, ct);
                return;
            }

            // Regular clinic commands & snapshots are dispatched to F3's Store.
            var reply = store.Handle(request, fileStore);
            await Frame.Write(stream, reply, reqCts.Token);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or SocketException or OperationCanceledException or InvalidDataException)
        {
            Console.Error.WriteLine($"Connection closed: {ex.GetType().Name} - {ex.Message}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Unhandled error: {ex}");
        }
    }
}
