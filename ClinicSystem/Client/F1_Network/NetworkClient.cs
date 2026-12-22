using System.Net.Sockets;

namespace Clinic;

/// <summary>
/// Reusable async TCP client for control commands (with retry) and chunked file transfers (on separate connections).
/// </summary>
public sealed partial class NetworkClient
{
    readonly string host;
    readonly int port;
    readonly TimeSpan connectTimeout;
    readonly TimeSpan ioTimeout;

    public NetworkClient(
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
}
