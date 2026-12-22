using System.Net.Sockets;
using System.Text.Json;

namespace Clinic;

public abstract record ReceptionOutcome;
public record Confirmed(long TicketNumber, Ticket[] Queue, string? Message = null) : ReceptionOutcome;
public record DefinitiveRejection(string Reason, long? ExistingTicket, Ticket[] Queue) : ReceptionOutcome;
public record TransportUncertain(string Detail) : ReceptionOutcome;
public record PendingIntegration(string MissingCapability) : ReceptionOutcome;
public record ReceptionSnapshot(Ticket[] Queue, string? NextP1Lane = null) : ReceptionOutcome;
public record ReceptionPatient(string PatientNumber, string FullName, DateOnly? BirthDate,
    long? ActiveTicket, string? PendingOrder);
public record PatientMatches(ReceptionPatient[] Patients) : ReceptionOutcome;

public interface IReceptionGateway
{
    string ServerScope { get; }
    PendingIntegration? Missing(RegistrationMode mode, DateOnly? birthDate) => null;
    Task<ReceptionOutcome> RegisterAsync(DeskRegistrationEntry entry);
    Task<ReceptionOutcome> FetchSnapshotAsync();
    Task<ReceptionOutcome> SearchPatientsAsync(string query);
}

public sealed class StarterTcpReceptionGateway(string host) : IReceptionGateway
{
    public string ServerScope => $"{host}:5050";
    public Task<ReceptionOutcome> SearchPatientsAsync(string query) =>
        Task.FromResult<ReceptionOutcome>(new PendingIntegration("tìm bệnh nhân theo mã hoặc họ tên (SearchPatients)."));

    public Task<ReceptionOutcome> FetchSnapshotAsync() => Exchange(new(Guid.NewGuid(), "Snapshot"));

    public PendingIntegration? Missing(RegistrationMode mode, DateOnly? birthDate) =>
        mode == RegistrationMode.Returning ? new("đăng ký tái khám theo mã bệnh nhân (PatientNumber).")
        : birthDate.HasValue ? new("gửi ngày sinh (BirthDate).") : null;

    public Task<ReceptionOutcome> RegisterAsync(DeskRegistrationEntry entry)
    {
        if (Missing(entry.PatientNumber is not null ? RegistrationMode.Returning : entry.Mode, entry.BirthDate) is { } gap)
            return Task.FromResult<ReceptionOutcome>(gap);
        return Exchange(new(entry.RequestId, "Register", entry.FullName, entry.LegacyAppointmentFlag));
    }

    async Task<ReceptionOutcome> Exchange(Request request)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, 5050).WaitAsync(TimeSpan.FromSeconds(4));
            var stream = client.GetStream();
            await Frame.Write<Request>(stream, request).WaitAsync(TimeSpan.FromSeconds(8));
            var reply = await Frame.Read<Reply>(stream).WaitAsync(TimeSpan.FromSeconds(8));
            if (reply.Error is string error)
                return new DefinitiveRejection(error, reply.Number, reply.Queue ?? []);
            if (request.Action == "Snapshot")
                return reply.Queue is null ? new TransportUncertain("Thiếu danh sách chờ.") : new ReceptionSnapshot(reply.Queue);
            return reply.Number is long n
                ? new Confirmed(n, reply.Queue ?? [])
                : new TransportUncertain("Máy chủ chưa trả số phiếu.");
        }
        catch (Exception e) when (e is SocketException or TimeoutException or IOException or InvalidDataException
            or JsonException or ArgumentException or OperationCanceledException)
        {
            return new TransportUncertain($"Chưa nhận được phản hồi • {e.Message}");
        }
    }
}
