namespace Clinic;

public sealed class ReceptionCoordinator : IDisposable
{
    readonly ReceptionDeskStore store;
    readonly IReceptionGateway gateway;
    readonly object sync = new();
    readonly Dictionary<Guid, SemaphoreSlim> attempts = [];
    bool closed;
    public DeskState State { get { lock (sync) return store.State; } }
    public event Action? Changed;
    public event Action<ReceptionOutcome>? Received;

    public ReceptionCoordinator(ReceptionDeskStore store, IReceptionGateway gateway)
    {
        if (store.State.ServerScope != gateway.ServerScope)
            throw new DeskStorageException("Máy chủ không khớp với dữ liệu quầy.");
        this.store = store;
        this.gateway = gateway;
    }

    public static bool Eligible(DateTimeOffset? scheduled, DateTimeOffset now) =>
        scheduled.HasValue && (scheduled.Value - now).Duration() <= TimeSpan.FromMinutes(15);

    static DeskRegistrationEntry Create(string name, string? patient, DateOnly? birth, DateTimeOffset? scheduled)
    {
        var now = DateTimeOffset.UtcNow;
        name = string.Join(" ", name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (name.Length == 0) throw new ArgumentException("Vui lòng nhập họ tên.");
        return new(Guid.NewGuid(), patient is not null ? RegistrationMode.Returning : RegistrationMode.New,
            patient, name, birth, scheduled, Eligible(scheduled, now), RegistrationStatus.Pending,
            null, null, null, 0, now, false);
    }

    public Task SubmitAsync(string name, string? patient = null, DateOnly? birth = null,
        DateTimeOffset? scheduled = null, Guid? correctionOf = null)
    {
        Guid id;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (State.SingleEntry is { Status: RegistrationStatus.Pending } pending) id = pending.RequestId;
            else
            {
                Guid? rejected = State.SingleEntry is { Status: RegistrationStatus.Rejected } old ? old.RequestId : null;
                if (correctionOf != rejected) throw new InvalidOperationException("Chọn Bỏ qua / Sửa mới trước khi gửi.");
                if (gateway.Missing(patient is not null ? RegistrationMode.Returning : RegistrationMode.New, birth) is { } gap)
                {
                    Received?.Invoke(gap);
                    return Task.CompletedTask;
                }
                var entry = Create(name, patient, birth, scheduled);
                store.Save(State with { SingleEntry = entry });
                id = entry.RequestId;
            }
        }
        return RetryAsync(id);
    }

    public Task BatchAsync()
    {
        Guid[] ids;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (State.Batch is null || State.Batch.Entries.All(e => e.Status == RegistrationStatus.Confirmed))
            {
                var tag = Guid.NewGuid();
                var entries = Enumerable.Range(1, 10).Select(i =>
                    Create($"BN Mẫu {State.DeskCode}-{i:00} {tag.ToString("N")[..8]}", null, null, null)).ToArray();
                store.Save(State with { Batch = new(tag, DateTimeOffset.UtcNow, entries) });
            }
            ids = PendingBatch();
        }
        Changed?.Invoke();
        return SendSequence(ids);
    }

    public Task CorrectBatchAsync(Guid rejectedId, string name)
    {
        DeskRegistrationEntry replacement;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var old = State.Batch?.Entries.SingleOrDefault(e => e.RequestId == rejectedId);
            if (old?.Status != RegistrationStatus.Rejected) throw new InvalidOperationException("Chỉ sửa mục bị từ chối.");
            replacement = Create(name, null, old.BirthDate, old.ScheduledAt);
            SaveEntry(rejectedId, replacement);
        }
        return RetryAsync(replacement.RequestId);
    }

    static bool Automatic(DeskRegistrationEntry e) => e.Status == RegistrationStatus.Pending && !e.AwaitingIntegration;
    Guid[] PendingBatch() => State.Batch?.Entries.Where(Automatic).Select(e => e.RequestId).ToArray() ?? [];

    public Task ResumeAsync()
    {
        Guid[] ids;
        lock (sync)
        {
            ids = PendingBatch();
            if (State.SingleEntry is { } one && Automatic(one)) ids = [one.RequestId, .. ids];
        }
        return SendSequence(ids);
    }

    async Task SendSequence(Guid[] ids)
    {
        foreach (var id in ids)
        {
            lock (sync) if (closed) return;
            if (await AttemptAsync(id, true) is TransportUncertain) break;
        }
    }

    void SaveEntry(Guid original, DeskRegistrationEntry entry)
    {
        var next = State;
        bool single = next.SingleEntry?.RequestId == original;
        if (single) next = next with { SingleEntry = entry };
        else
        {
            var batch = next.Batch!;
            next = next with { Batch = batch with
            {
                Entries = batch.Entries.Select(e => e.RequestId == original ? entry : e).ToArray()
            }};
        }
        if (entry.ConfirmedTicket is long n)
        {
            string label = $"Quầy {next.DeskCode} • " + (single ? "Đơn" : $"Lô {next.Batch!.BatchId.ToString("N")[..8]}");
            next = next with { ConfirmedHistory = [.. next.ConfirmedHistory, new(n, entry.FullName, entry.RequestId, label)] };
        }
        store.Save(next);
    }

    public Task<ReceptionOutcome?> RetryAsync(Guid id) => AttemptAsync(id, false);

    async Task<ReceptionOutcome?> AttemptAsync(Guid id, bool automatic)
    {
        SemaphoreSlim gate;
        DeskRegistrationEntry entry;
        lock (sync)
        {
            if (closed) return null;
            var current = State.SingleEntry?.RequestId == id ? State.SingleEntry :
                State.Batch?.Entries.SingleOrDefault(e => e.RequestId == id);
            if (current?.Status != RegistrationStatus.Pending || (automatic && !Automatic(current))) return null;
            if (!attempts.TryGetValue(id, out var existing)) attempts[id] = gate = new(1, 1);
            else gate = existing;
            if (!gate.Wait(0)) return null;
            entry = current with { AttemptCount = current.AttemptCount + 1, UpdatedAtUtc = DateTimeOffset.UtcNow };
        }
        try
        {
            lock (sync)
            {
                if (closed) return null;
                SaveEntry(id, entry);
            }
            Changed?.Invoke();
            var result = await gateway.RegisterAsync(entry);
            lock (sync)
            {
                if (closed) return null;
                var updated = result switch
                {
                    Confirmed ok => entry with { Status = RegistrationStatus.Confirmed, ConfirmedTicket = ok.TicketNumber,
                        AwaitingIntegration = false, LastError = null },
                    DefinitiveRejection no => entry with { Status = RegistrationStatus.Rejected, LastError = no.Reason,
                        AwaitingIntegration = false, ExistingTicket = no.ExistingTicket },
                    PendingIntegration gap => entry with { AwaitingIntegration = true,
                        LastError = "Chờ tích hợp giao thức F1: " + gap.MissingCapability },
                    TransportUncertain lost => entry with { LastError = lost.Detail, AwaitingIntegration = false },
                    _ => throw new InvalidOperationException("Phản hồi đăng ký không hợp lệ.")
                };
                SaveEntry(id, updated with { UpdatedAtUtc = DateTimeOffset.UtcNow });
            }
            Changed?.Invoke();
            Received?.Invoke(result);
            return result;
        }
        finally
        {
            lock (sync)
            {
                gate.Release();
                attempts.Remove(id);
                gate.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            closed = true;
            store.Dispose();
        }
    }
}
