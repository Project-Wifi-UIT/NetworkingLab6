namespace Clinic;

internal record RegisterCommand(Guid RequestId, string FullName, string? PatientNumber = null,
    string? BirthDate = null, DateTimeOffset? ScheduledAt = null, bool LegacyAppointmentFlag = false);

internal record VisitResult(string PatientNumber, long VisitId, long TicketNumber, string State,
    string? RoutedRoom, long? ReservedOrderId, bool AppointmentEligible);

internal record PatientSearchItem(long PatientId, string PatientNumber, string FullName, string? BirthDate,
    long? ActiveVisitId, long? ActiveTicketNumber, string? PendingOrderRoom);

internal record SessionInfo(long SessionId, string Label, bool IsActive, string NextP1Lane,
    DateTimeOffset StartedAt, DateTimeOffset? EndedAt);

internal record RoomOccupancyItem(string RoomCode, long? VisitId, long? TicketNumber, string? State);
internal record QueueEntryItem(long VisitId, long TicketNumber, string State, string RoomCode,
    string Lane, long EnqueueSeq, bool AppointmentEligible);
internal record ProjectedQueueItem(long VisitId, long TicketNumber, string State, string RoomCode,
    string Lane, long EnqueueSeq, bool AppointmentEligible, int ProjectedPosition);
internal record StoreSnapshot(SessionInfo Session, RoomOccupancyItem[] RoomOccupancy,
    QueueEntryItem[] QueueEntries, ProjectedQueueItem[] ProjectedQueue, long? ExpectedNextP1Ticket,
    Ticket[] Tickets);

internal record CommandExecution<T>(string OutcomeKind, T? Result = default, bool CreatedVisit = false,
    long? SessionId = null, long? PatientId = null, long? VisitId = null, long? TicketNumber = null,
    string? ErrorCode = null, string? Message = null);

internal record StoreCommandResult<T>(CommandExecution<T> Outcome, StoreSnapshot Snapshot, bool IsReplay)
{
    public string OutcomeKind => Outcome.OutcomeKind;
    public T? Result => Outcome.Result;
    public bool CreatedVisit => Outcome.CreatedVisit;
    public long? SessionId => Outcome.SessionId;
    public long? PatientId => Outcome.PatientId;
    public long? VisitId => Outcome.VisitId;
    public long? TicketNumber => Outcome.TicketNumber;
    public string? ErrorCode => Outcome.ErrorCode;
    public string? Message => Outcome.Message;
    public string? Error => OutcomeKind == "Rejected" ? Message : null;
}
