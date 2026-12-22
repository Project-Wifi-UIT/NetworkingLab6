using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clinic;

public enum RegistrationMode { New, Returning }
public enum RegistrationStatus { Pending, Confirmed, Rejected }

public record DeskRegistrationEntry(Guid RequestId, RegistrationMode Mode, string? PatientNumber,
    string FullName, DateOnly? BirthDate, DateTimeOffset? ScheduledAt, bool LegacyAppointmentFlag,
    RegistrationStatus Status, long? ConfirmedTicket, string? LastError, long? ExistingTicket,
    int AttemptCount, DateTimeOffset UpdatedAtUtc, bool AwaitingIntegration);

public record DeskBatch(Guid BatchId, DateTimeOffset CreatedAtUtc, DeskRegistrationEntry[] Entries);
public record DeskConfirmation(long Ticket, string FullName, Guid RequestId, string Label);
public record DeskState(string ServerScope, string DeskCode, DeskRegistrationEntry? SingleEntry,
    DeskBatch? Batch, DeskConfirmation[] ConfirmedHistory);

public sealed class DeskStorageException(string message, Exception? cause = null) : IOException(message, cause);

public sealed class ReceptionDeskStore : IDisposable
{
    static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(null, false) }
    };

    readonly FileStream writer;
    readonly string path;
    public DeskState State { get; private set; }

    static string DirectoryFor(string host, string? root) => Path.Combine(root ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NetworkingLab6", "Reception"), Uri.EscapeDataString($"{host}:5050"));

    static DeskStorageException Failure(Exception e) =>
        new($"Không thể đọc hoặc lưu dữ liệu quầy. Đã chặn gửi. {e.Message}", e);

    public static string LastDesk(string host, string? root = null)
    {
        try { return File.ReadAllText(Path.Combine(DirectoryFor(host, root), "last.txt")) == "B" ? "B" : "A"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "A"; }
    }

    public ReceptionDeskStore(string host, string code, string? root = null)
    {
        if (code is not ("A" or "B")) throw new ArgumentException(nameof(code));
        string folder = DirectoryFor(host, root);
        path = Path.Combine(folder, $"desk-{code}.json");
        try
        {
            Directory.CreateDirectory(folder);
            writer = new(Path.ChangeExtension(path, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        }
        catch (IOException e) when ((e.HResult & 65535) is 32 or 33)
        {
            throw new DeskStorageException($"Quầy {code} đang mở ở cửa sổ khác. Hãy đóng cửa sổ đó hoặc đổi quầy.", e);
        }
        catch (Exception e) { throw Failure(e); }

        try
        {
            var scope = $"{host}:5050";
            try
            {
                using var input = File.OpenRead(path);
                State = JsonSerializer.Deserialize<DeskState>(input, Json) ?? throw new InvalidDataException();
                if (State.ServerScope != scope || State.DeskCode != code)
                    throw new InvalidDataException("Sai máy chủ hoặc mã quầy.");
                Validate(State);
            }
            catch (FileNotFoundException) { State = new(scope, code, null, null, []); }
            try { File.WriteAllText(Path.Combine(folder, "last.txt"), code); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Preference only. */ }
        }
        catch (Exception e)
        {
            writer.Dispose();
            throw Failure(e);
        }
    }

    static void Validate(DeskState state)
    {
        if (state.Batch is { } batch && (batch.BatchId == Guid.Empty || batch.Entries.Length != 10))
            throw new InvalidDataException("Lô đăng ký không hợp lệ.");
        var receipts = state.ConfirmedHistory.ToDictionary(x => x.RequestId);
        if (receipts.Values.Any(x => x.RequestId == Guid.Empty || x.Ticket <= 0 || string.IsNullOrWhiteSpace(x.FullName)))
            throw new InvalidDataException("Lịch sử không hợp lệ.");
        HashSet<Guid> ids = [];
        if (state.Batch?.Entries.Any(e => e is null) == true) throw new InvalidDataException("Thiếu bản ghi.");
        foreach (var e in (state.Batch?.Entries ?? []).Cast<DeskRegistrationEntry?>().Append(state.SingleEntry))
        {
            if (e is null) continue;
            bool confirmed = e.Status == RegistrationStatus.Confirmed;
            if (!Enum.IsDefined(e.Status) || !Enum.IsDefined(e.Mode)
                || e.RequestId == Guid.Empty || !ids.Add(e.RequestId) || string.IsNullOrWhiteSpace(e.FullName)
                || e.AttemptCount < 0 || (e.Mode == RegistrationMode.Returning
                    ? string.IsNullOrWhiteSpace(e.PatientNumber) : e.PatientNumber is not null)
                || e.BirthDate is { } birth && (birth.Year < 1753 || birth > DateOnly.FromDateTime(DateTime.Today))
                || e.ScheduledAt is { } time && time.LocalDateTime.Year is < 1753 or > 9998
                || (e.ScheduledAt is null && e.LegacyAppointmentFlag)
                || confirmed != e.ConfirmedTicket.HasValue || confirmed != receipts.ContainsKey(e.RequestId)
                || confirmed && receipts[e.RequestId].Ticket != e.ConfirmedTicket
                || e.AwaitingIntegration && e.Status != RegistrationStatus.Pending)
                throw new InvalidDataException("Bản ghi đăng ký không hợp lệ.");
        }
    }

    internal void Save(DeskState next)
    {
        string temp = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            if (!writer.CanWrite || next.ServerScope != State.ServerScope || next.DeskCode != State.DeskCode)
                throw new InvalidOperationException("Quầy đã đóng hoặc không khớp.");
            Validate(next);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, next, Json);
                output.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            State = next;
        }
        catch (Exception e)
        {
            try { File.Delete(temp); } catch (Exception) { /* Keep the original storage error. */ }
            throw Failure(e);
        }
    }

    public void Dispose() => writer.Dispose();
}
