namespace Clinic;

/// <summary>
/// Metadata of a verified file stored on the server. Passed to F4 after upload completes.
/// </summary>
public record FileRef(string FileId, string FileName, long Size, string Sha256);

/// <summary>
/// Queue entry returned in snapshots. First 4 parameters stay backwards-compatible with starter code.
/// </summary>
public record Ticket(
    long Number,
    string Name,
    bool Appointment,
    string State,
    string? PatientId = null,
    int? ProjectedPosition = null,
    string? Lane = null,
    long VisitId = 0, string? Prescription = null, string? FollowUp = null, string? Referral = null
);

public sealed record ConsultationPatient(long VisitId, long TicketNumber, string Name,
    string Lane, int? Position, string ExamNotes, bool HearingCompleted, bool EndoscopyCompleted);

public sealed record ConsultationHistory(DateTime Date, string Kind, string Description, string? ImageReference);
public sealed record ConsultationSnapshot(ConsultationPatient[] Waiting, ConsultationPatient? Current,
    ConsultationHistory[] History);
public sealed record ConsultationPrescription(string Medication, string Instructions, DateOnly? FollowUpDate,
    int? NextVisitReferral);
public record PatientMatch(string PatientNumber, string FullName, DateOnly? BirthDate,
    long? ActiveTicket, string? PendingOrder);
