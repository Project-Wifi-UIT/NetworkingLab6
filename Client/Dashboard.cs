using System.Net.Sockets;

namespace Clinic;

partial class Dashboard : Form
{
    readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        AllowUserToAddRows = false
    };
    readonly Label status = new() { Dock = DockStyle.Bottom, Height = 34 };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };

    // Reusable TCP client + cancellation source for clean shutdown.
    readonly ClinicClient client;
    readonly CancellationTokenSource formCts = new();

    // Serializes control commands and periodic snapshots so they never race.
    readonly SemaphoreSlim gate = new(1, 1);

    // Monotonic version counters: ensures a late Snapshot can never overwrite newer command state.
    long requestVersion;
    long appliedVersion;

    // Pending commands that failed due to disconnect; resent automatically on reconnect with original Request.Id.
    readonly List<Request> outstanding = [];

    /// <summary>
    /// Raised when an outstanding command succeeds after auto-reconnect.
    /// </summary>
    public event Action<Request, Reply>? CommandCompleted;

    /// <summary>
    /// Raised whenever a newer queue snapshot is applied, so room tabs (F2-F4) can stay in sync.
    /// </summary>
    public event Action<Ticket[]>? QueueUpdated;

    public Dashboard(string host)
    {
        client = new ClinicClient(host);
        Text = $"Phòng khám TMH • {host}";
        Size = new(910, 560);

        var tabs = new TabControl { Dock = DockStyle.Top, Height = 130 };
        tabs.TabPages.AddRange([Reception(), Consultation(), Hearing(), Endoscopy(), Pharmacy()]);
        Controls.AddRange([grid, tabs, status]);

        timer.Tick += async (_, _) => await RefreshQueue();
        Shown += async (_, _) => { timer.Start(); await RefreshQueue(); };
        FormClosed += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            formCts.Cancel();
        };
    }

    /// <summary>
    /// Periodic queue refresh (every 2s). Skips immediately if another control request is already in flight.
    /// Also flushes any outstanding commands with their original IDs as soon as the server comes back.
    /// </summary>
    async Task RefreshQueue()
    {
        if (IsDisposed || formCts.IsCancellationRequested) return;
        if (!await gate.WaitAsync(0)) return;

        try
        {
            if (!await FlushOutstandingLockedAsync()) return;

            long version = Interlocked.Increment(ref requestVersion);
            var reply = await client.SendOnceAsync(new Request(Guid.NewGuid(), Actions.Snapshot), formCts.Token);
            ApplyReply(reply, version, isSnapshot: true);
        }
        catch (OperationCanceledException) when (formCts.IsCancellationRequested || IsDisposed)
        {
            // Form is closing.
        }
        catch (Exception ex)
        {
            string pendingNote = outstanding.Count > 0 ? $" ({outstanding.Count} lệnh chờ)" : "";
            SetStatus($"Mất kết nối • Đang tự nối lại{pendingNote} • {ex.Message}");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Sends a user command (Register, CallRoom1, etc.) serialized against Snapshot refreshes.
    /// Transient transport failures keep the original Request.Id in the reconnect queue;
    /// definitive server business errors (reply.Error != null) are never retried.
    /// </summary>
    async Task<Reply?> Send(Request request)
    {
        if (IsDisposed || formCts.IsCancellationRequested) return null;

        try
        {
            await gate.WaitAsync(formCts.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        try
        {
            long version = Interlocked.Increment(ref requestVersion);
            var reply = await client.SendWithRetryAsync(request, maxAttempts: 2, formCts.Token);

            // Server responded (either success or definitive business error) -> remove from retry queue.
            RemoveOutstanding(request.Id);
            ApplyReply(reply, version, isSnapshot: false);

            return reply.Error == null ? reply : null;
        }
        catch (OperationCanceledException) when (formCts.IsCancellationRequested || IsDisposed)
        {
            return null;
        }
        catch (Exception ex) when (ClinicClient.IsTransient(ex))
        {
            // Keep the exact original Request (same Id & payload) so reconnect resends it idempotently.
            EnqueueOutstanding(request);
            SetStatus($"Mất kết nối • Đang chờ nối lại ({outstanding.Count} lệnh chờ) • {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi giao thức • {ex.Message}");
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Helper for F4 (P2/P3): uploads an image/file in chunks on a separate TCP connection without blocking P1.
    /// Returns the verified FileRef (with FileId and SHA-256) to attach to a clinical record.
    /// </summary>
    protected async Task<FileRef?> UploadFileAsync(
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(formCts.Token, ct);
        try
        {
            SetStatus($"Đang tải tệp lên: {Path.GetFileName(filePath)}...");
            var fileRef = await client.UploadFileAsync(filePath, progress, linked.Token);
            SetStatus($"Đã tải lên • {fileRef.FileName} ({fileRef.Size / 1024} KB)");
            return fileRef;
        }
        catch (OperationCanceledException)
        {
            SetStatus("Đã hủy tải tệp lên");
            return null;
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi tải tệp lên • {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Helper for F2/F4 (P1/P2/P3): downloads a stored file on a separate TCP connection and verifies its SHA-256.
    /// </summary>
    protected async Task<FileRef?> DownloadFileAsync(
        string fileId,
        string destinationPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(formCts.Token, ct);
        try
        {
            SetStatus("Đang tải ảnh từ máy chủ...");
            var fileRef = await client.DownloadFileAsync(fileId, destinationPath, progress, linked.Token);
            SetStatus($"Đã tải về • {fileRef.FileName} (SHA-256 hợp lệ)");
            return fileRef;
        }
        catch (OperationCanceledException)
        {
            SetStatus("Đã hủy tải tệp về");
            return null;
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi tải tệp về • {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Resends all pending commands in order using their original Request.Id before refreshing the snapshot.
    /// Must be called while holding gate.
    /// </summary>
    async Task<bool> FlushOutstandingLockedAsync()
    {
        while (outstanding.Count > 0)
        {
            Request pending = outstanding[0];
            try
            {
                long version = Interlocked.Increment(ref requestVersion);
                var reply = await client.SendOnceAsync(pending, formCts.Token);

                outstanding.RemoveAt(0);
                ApplyReply(reply, version, isSnapshot: false);
                CommandCompleted?.Invoke(pending, reply);
            }
            catch (Exception ex) when (ClinicClient.IsTransient(ex))
            {
                // Still offline; keep pending command at the front and retry on the next tick.
                SetStatus($"Mất kết nối • Đang tự nối lại ({outstanding.Count} lệnh chờ) • {ex.Message}");
                return false;
            }
        }
        return true;
    }

    void ApplyReply(Reply reply, long version, bool isSnapshot)
    {
        if (IsDisposed) return;

        // Guard: ignore any snapshot that started before a newer already-applied state.
        if (isSnapshot && version < appliedVersion) return;

        if (reply.Error != null)
        {
            SetStatus($"Từ chối • {reply.Error}");
            return;
        }

        if (version >= appliedVersion)
        {
            appliedVersion = version;
            grid.DataSource = reply.Queue;
            QueueUpdated?.Invoke(reply.Queue);
        }

        string pendingNote = outstanding.Count > 0 ? $" • Còn {outstanding.Count} lệnh chờ" : "";
        SetStatus($"Đã kết nối • {reply.Queue.Length} lượt{pendingNote}");
    }

    void EnqueueOutstanding(Request request)
    {
        if (request.Action == Actions.Snapshot) return;
        if (outstanding.Any(r => r.Id == request.Id)) return;
        outstanding.Add(request);
    }

    void RemoveOutstanding(Guid id) => outstanding.RemoveAll(r => r.Id == id);

    void SetStatus(string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(() => { if (!IsDisposed) status.Text = text; });
        else status.Text = text;
    }
}
