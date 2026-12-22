namespace Clinic;

/// <summary>
/// Action names shared across F1 (network), F2 (queue/P1), F3 (SQLite/reception), and F4 (rooms 2-4).
/// </summary>
public static class Actions
{
    // Core & Reception (F1 / F3)
    public const string Snapshot = "Snapshot";
    public const string Register = "Register";
    public const string StartSession = "StartSession";
    public const string LookupPatient = "LookupPatient";

    // Room 1 & Scheduling (F2)
    public const string CallRoom1 = "CallRoom1";
    public const string SaveExam = "SaveExam";
    public const string ReferTest = "ReferTest";
    public const string SavePrescription = "SavePrescription";

    // Rooms 2-4 & History (F4)
    public const string CallRoom = "CallRoom";
    public const string CompleteHearing = "CompleteHearing";
    public const string CompleteEndoscopy = "CompleteEndoscopy";
    public const string MarkPharmacyReady = "MarkPharmacyReady";
    public const string Dispense = "Dispense";
    public const string GetHistory = "GetHistory";

    // Chunked File Transfer on separate TCP connections (F1)
    public const string UploadStart = "UploadStart";
    public const string UploadChunk = "UploadChunk";
    public const string UploadFinish = "UploadFinish";
    public const string DownloadStart = "DownloadStart";
    public const string DownloadChunk = "DownloadChunk";
}

/// <summary>
/// Client-to-server request. The first 4 parameters stay backwards-compatible with starter code.
/// </summary>
public record Request(
    Guid Id,
    string Action,
    string Name = "",
    bool Appointment = false,
    // Optional clinical / queue / reception fields for F2-F4
    string? PatientId = null,
    long? VisitNumber = null,
    string? Room = null,
    string? Notes = null,
    string? AppointmentTime = null,
    // Optional chunked file transfer & attachment fields for F1/F4
    string? FileId = null,
    string? FileName = null,
    long? TotalBytes = null,
    int? Seq = null,
    byte[]? ChunkData = null,
    string? Sha256 = null,
    // Optional JSON extension for structured F2-F4 payloads (batch, prescription, etc.)
    string? PayloadJson = null, string? BirthDate = null
);

/// <summary>
/// Server-to-client reply. First 3 parameters stay backwards-compatible with starter code.
/// </summary>
public record Reply(
    Ticket[] Queue,
    long? Number = null,
    string? Error = null,
    // Optional file transfer fields for F1/F4
    FileRef? File = null,
    int? Seq = null,
    byte[]? ChunkData = null,
    bool IsLast = false,
    // Optional JSON extension for F2-F4 (dated history, patient lookup, batch results)
    string? PayloadJson = null, string? Warning = null
);
