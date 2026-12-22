using Clinic;
using Microsoft.Data.Sqlite;
using System.Globalization;

internal partial class Store
{

    static string? Room(string state) => state switch
    {
        VisitStatus.Waiting1 or VisitStatus.Returned1 or VisitStatus.Consulting1 => "P1",
        VisitStatus.Waiting2 or VisitStatus.InService2 => "P2",
        VisitStatus.Waiting3 or VisitStatus.InService3 => "P3",
        VisitStatus.WaitingPharmacy or VisitStatus.PharmacyReady or VisitStatus.PharmacyCalled => "P4",
        VisitStatus.Discharged => null,
        _ => throw new InvalidDataException("Unknown state")
    };

    static SessionInfo ActiveSession(SqliteTransaction tx) => Read(tx, """
        SELECT session_id,label,next_p1_lane,started_at FROM demo_sessions WHERE is_active=1
        """, r => new SessionInfo(r.GetInt64(0), r.GetString(1), true, r.GetString(2),
            DateTimeOffset.Parse(r.GetString(3), CultureInfo.InvariantCulture), null)).Single();

    static void Enqueue(SqliteTransaction tx, long visit, string now)
    {
        var item = Read(tx, "SELECT session_id,state,appointment_eligible FROM visits WHERE visit_id=$0",
            r => (Session: r.GetInt64(0), State: r.GetString(1), Eligible: r.GetBoolean(2)), visit).Single();
        string lane = item.State switch
        {
            VisitStatus.Waiting1 => item.Eligible ? "Appointment" : "WalkIn",
            VisitStatus.Returned1 => "Return",
            _ => "Fifo"
        };
        Run(tx, """
            UPDATE queue_sequence SET last_enqueue_seq=last_enqueue_seq+1;
            INSERT INTO queue_entries(visit_id,session_id,room_code,lane,enqueue_seq,enqueued_at)
            SELECT $0,$1,$2,$3,last_enqueue_seq,$4 FROM queue_sequence WHERE id=1;
            """, visit, item.Session, Room(item.State), lane, now);
    }

    static List<QueueEntryItem> Entries(SqliteTransaction tx) => Read(tx, """
        SELECT visit_id,ticket_number,state,room_code,lane,enqueue_seq,appointment_eligible
        FROM queue_entries JOIN visits USING(visit_id) ORDER BY room_code,lane,enqueue_seq
        """, r => new QueueEntryItem(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3),
            r.GetString(4), r.GetInt64(5), r.GetBoolean(6)));

    // Dispatch and display share the same non-mutating selection algorithm.
    static IEnumerable<QueueEntryItem> Ordered(List<QueueEntryItem> entries, string cursor)
    {
        var p1 = entries.Where(e => e.RoomCode == "P1").ToDictionary(e => e.TicketNumber);
        var order = Schedule.ProjectPositions(p1.Values.Select(e =>
            new QueueEntry(e.TicketNumber, Enum.Parse<QueueLane>(e.Lane), e.EnqueueSeq)), Enum.Parse<QueueLane>(cursor));
        foreach (var item in order) yield return p1[item.TicketNumber];
        foreach (var entry in entries.Where(e => e.RoomCode != "P1")) yield return entry;
    }

    public StoreSnapshot GetSnapshot()
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: true);
            var session = ActiveSession(tx);
            var rooms = Read(tx, """
                WITH rooms(room_code) AS (VALUES('P1'),('P2'),('P3'),('P4'))
                SELECT room_code,visit_id,ticket_number,state FROM rooms
                LEFT JOIN room_occupancy USING(room_code) LEFT JOIN visits USING(visit_id) ORDER BY room_code
                """, r => new RoomOccupancyItem(r.GetString(0), Id(r,1), Id(r,2), Text(r,3)));
            var entries = Entries(tx);
            var tickets = Read(tx, """
                SELECT ticket_number,full_name,appointment_eligible,state,patient_number,visit_id,
                       content,follow_up,next_room
                FROM visits JOIN patients USING(patient_id) LEFT JOIN prescriptions USING(visit_id)
                WHERE session_id=$0 ORDER BY ticket_number
                """, r => new Ticket(r.GetInt64(0), r.GetString(1), r.GetBoolean(2), r.GetString(3),
                    r.GetString(4), VisitId: r.GetInt64(5), Prescription: Text(r,6), FollowUp: Text(r,7),
                    Referral: Text(r,8)), session.SessionId);
            tx.Commit();
            var projected = Ordered(entries, session.NextP1Lane).GroupBy(e => e.RoomCode)
                .SelectMany(g => g.Select((e,i) => new ProjectedQueueItem(e.VisitId, e.TicketNumber, e.State,
                    e.RoomCode, e.Lane, e.EnqueueSeq, e.AppointmentEligible, i+1))).ToArray();
            var positions = projected.Select((e,i) => (e.TicketNumber, i)).ToDictionary(x => x.TicketNumber, x => x.i);
            return new(session, rooms.ToArray(), entries.ToArray(), projected,
                projected.FirstOrDefault(e => e.RoomCode == "P1")?.TicketNumber,
                tickets.OrderBy(t => positions.GetValueOrDefault(t.Number, int.MaxValue))
                    .Select(t => positions.TryGetValue(t.Number, out int i)
                        ? t with { Lane = projected[i].Lane, ProjectedPosition = projected[i].ProjectedPosition }
                        : t).ToArray());
        }
    }

    static bool Busy(SqliteTransaction tx, string room) =>
        Number(tx, "SELECT count(*) FROM room_occupancy WHERE room_code=$0", room) != 0;

    static void Occupy(SqliteTransaction tx, long visit, string room, string now)
    {
        string state = room switch
        {
            "P1" => VisitStatus.Consulting1, "P2" => VisitStatus.InService2, "P3" => VisitStatus.InService3, _ => VisitStatus.PharmacyCalled
        };
        Run(tx, """
            DELETE FROM queue_entries WHERE visit_id=$0;
            INSERT INTO room_occupancy VALUES($1,$0,$2);
            UPDATE visits SET state=$3 WHERE visit_id=$0;
            """, visit, room, now, state);
    }

    public StoreCommandResult<VisitResult> CallNext(Guid requestId, string roomCode)
    {
        string room = Optional(roomCode)?.ToUpperInvariant() ?? "";
        return ExecuteCommand<VisitResult>(requestId, "CallNext", new { room }, (_, tx, time) =>
        {
            if (room is not ("P1" or "P2" or "P3" or "P4")) return Reject("INVALID_ROOM", "Phòng không hợp lệ.");
            if (Busy(tx, room)) return Reject("ROOM_OCCUPIED", "Phòng đang có bệnh nhân.");
            var entry = Ordered(Entries(tx), ActiveSession(tx).NextP1Lane).FirstOrDefault(e => e.RoomCode == room);
            if (entry == null) return Reject("QUEUE_EMPTY", "Hàng đợi trống.");
            if (room == "P4")
            {
                if (!HasPrescription(tx, entry.VisitId)) return MissingPrescription();
                if (entry.State != VisitStatus.PharmacyReady) return InvalidTransition();
            }
            Occupy(tx, entry.VisitId, room, Stamp(time));
            if (room == "P1")
                Run(tx, "UPDATE demo_sessions SET next_p1_lane=$0 WHERE is_active=1",
                    Schedule.After(Enum.Parse<QueueLane>(entry.Lane)).ToString());
            return VisitOutcome(tx, entry.VisitId);
        });
    }
}

public enum VisitState
{
    New, Waiting1, Examining1, Waiting2, Examining2, Waiting3, Examining3,
    Waiting4, Ready4, Called4, Dispensed
}

public enum TestRoom { Hearing = 2, Endoscopy = 3 }

public sealed record QueueVisit(long TicketNumber, long PatientId, long VisitId,
    VisitState State = VisitState.New, QueueLane Lane = QueueLane.WalkIn,
    long EnqueueSequence = 0, bool HearingCompleted = false, bool EndoscopyCompleted = false,
    string ExamNotes = "");

public sealed record PrescriptionDraft(string Medication, string Instructions,
    DateOnly? FollowUpDate, TestRoom? NextVisitReferral);

// F3 implements this interface over its current SQLite transaction. Do not commit inside
// these methods. F3 must atomically commit the request result, visit, sequence, cursor,
// clinical changes and any pending-order consumption, then send the reply to F1.
// All calls are serialized by F3, including F4 completion and reception registration.
public interface IQueueTransaction
{
    IReadOnlyList<QueueVisit> ReadVisits();
    // Initialize to Appointment only for a fresh clinic session. Persist after every call.
    QueueLane P1Cursor { get; set; }
    // Allocate a unique, increasing sequence each time a visit enters any room queue.
    long AllocateEnqueueSequence();
    void SaveVisit(QueueVisit visit);
    // Delegate to F4's prescription storage using the same SQLite transaction.
    void SavePrescription(QueueVisit visit, PrescriptionDraft prescription);
}

public sealed class QueueRuleException(string message) : InvalidOperationException(message);

// F3 dispatch catches QueueRuleException and returns its Vietnamese message as a command
// error. Replay by request ID must happen before invoking a mutating handler.
public sealed class QueueService(IQueueTransaction transaction)
{
    public QueueVisit Admit(QueueVisit visit, bool appointmentInSlot, TestRoom? pendingReferral = null)
    {
        if (visit.TicketNumber <= 0 || visit.VisitId <= 0 || visit.PatientId <= 0 || visit.State != VisitState.New)
            throw new QueueRuleException("Thông tin lượt khám không hợp lệ.");
        if (transaction.ReadVisits().Any(v => (v.VisitId == visit.VisitId && v.State != VisitState.New) ||
            (v.TicketNumber == visit.TicketNumber && v.VisitId != visit.VisitId)))
            throw new QueueRuleException("Lượt khám đã được đăng ký.");
        if (visit.HearingCompleted || visit.EndoscopyCompleted)
            throw new QueueRuleException("Lượt khám mới không được có kết quả xét nghiệm cũ.");
        var state = pendingReferral is { } referral ? WaitingState(referral) : VisitState.Waiting1;
        return Enqueue(visit, state, appointmentInSlot ? QueueLane.Appointment : QueueLane.WalkIn);
    }

    public QueueVisit CallNextP1()
    {
        var visits = transaction.ReadVisits();
        EnsureRoomAvailable(visits, VisitState.Examining1, 1);
        var waiting = visits.Where(v => v.State == VisitState.Waiting1).ToArray();
        var selection = Schedule.Next(waiting.Select(ToEntry), transaction.P1Cursor)
            ?? throw new QueueRuleException("Hàng chờ phòng 1 đang trống.");
        var visit = waiting.Single(v => v.TicketNumber == selection.Entry.TicketNumber);
        var called = Save(visit with { State = VisitState.Examining1 });
        transaction.P1Cursor = selection.NextLane;
        return called;
    }

    // F4 can use this handler for P2/P3 calls, keeping those room queues FIFO.
    public QueueVisit CallNextTest(TestRoom room)
    {
        var visits = transaction.ReadVisits();
        var waitingState = WaitingState(room);
        var examiningState = ExaminingState(room);
        EnsureRoomAvailable(visits, examiningState, (int)room);
        var next = visits.Where(v => v.State == waitingState)
            .OrderBy(v => v.EnqueueSequence).ThenBy(v => v.TicketNumber).FirstOrDefault()
            ?? throw new QueueRuleException($"Hàng chờ phòng {(int)room} đang trống.");
        return Save(next with { State = examiningState });
    }

    public QueueVisit SaveExamNotes(long visitId, string notes)
    {
        var visit = RequireState(visitId, VisitState.Examining1);
        return Save(visit with { ExamNotes = notes?.Trim() ?? "" });
    }

    public QueueVisit Refer(long visitId, TestRoom room, string? examNotes = null)
    {
        var visit = RequireState(visitId, VisitState.Examining1);
        EnsureTestNotCompleted(visit, room);
        return Enqueue(WithNotes(visit, examNotes), WaitingState(room), visit.Lane);
    }

    // F4 saves the result and calls this in the same F3 transaction. A duplicate
    // completion must roll back any duplicate clinical write, and cannot enqueue twice.
    public QueueVisit CompleteTest(long visitId, TestRoom room)
    {
        var visit = FindVisit(visitId);
        EnsureTestNotCompleted(visit, room);
        if (visit.State != ExaminingState(room))
            throw new QueueRuleException($"Bệnh nhân chưa được gọi vào phòng {(int)room}.");
        visit = room switch
        {
            TestRoom.Hearing => visit with { HearingCompleted = true },
            TestRoom.Endoscopy => visit with { EndoscopyCompleted = true },
            _ => throw new QueueRuleException("Loại xét nghiệm không hợp lệ.")
        };
        return Enqueue(visit, VisitState.Waiting1, QueueLane.Return);
    }

    public QueueVisit Prescribe(long visitId, PrescriptionDraft prescription, string? examNotes = null)
    {
        var visit = RequireState(visitId, VisitState.Examining1);
        if (string.IsNullOrWhiteSpace(prescription.Medication) || string.IsNullOrWhiteSpace(prescription.Instructions))
            throw new QueueRuleException("Vui lòng nhập thuốc và hướng dẫn sử dụng.");
        if (prescription.NextVisitReferral is { } referral) _ = WaitingState(referral);
        visit = WithNotes(visit, examNotes);
        transaction.SavePrescription(visit, prescription with
        {
            Medication = prescription.Medication.Trim(), Instructions = prescription.Instructions.Trim()
        });
        return Enqueue(visit, VisitState.Waiting4, visit.Lane);
    }

    public QueuePosition[] GetPositions(int room)
    {
        var state = room switch
        {
            1 => VisitState.Waiting1, 2 => VisitState.Waiting2,
            3 => VisitState.Waiting3, 4 => VisitState.Waiting4,
            _ => throw new QueueRuleException("Phòng không hợp lệ.")
        };
        var waiting = transaction.ReadVisits().Where(v => v.State == state).Select(ToEntry);
        return room == 1 ? Schedule.ProjectPositions(waiting, transaction.P1Cursor) : Schedule.ProjectFifo(waiting);
    }

    private QueueVisit Enqueue(QueueVisit visit, VisitState state, QueueLane lane) => Save(visit with
    {
        State = state, Lane = lane, EnqueueSequence = transaction.AllocateEnqueueSequence()
    });

    private QueueVisit Save(QueueVisit visit)
    {
        transaction.SaveVisit(visit);
        return visit;
    }

    private QueueVisit FindVisit(long visitId) => transaction.ReadVisits().SingleOrDefault(v => v.VisitId == visitId)
        ?? throw new QueueRuleException("Không tìm thấy lượt khám.");

    private QueueVisit RequireState(long visitId, VisitState state)
    {
        var visit = FindVisit(visitId);
        if (visit.State != state) throw new QueueRuleException("Bệnh nhân không ở trạng thái phù hợp để thực hiện thao tác.");
        return visit;
    }

    private static QueueEntry ToEntry(QueueVisit visit) => new(visit.TicketNumber, visit.Lane, visit.EnqueueSequence);

    private static QueueVisit WithNotes(QueueVisit visit, string? notes) => notes is null
        ? visit : visit with { ExamNotes = notes.Trim() };

    private static void EnsureRoomAvailable(IEnumerable<QueueVisit> visits, VisitState state, int room)
    {
        if (visits.Any(v => v.State == state))
            throw new QueueRuleException($"Phòng {room} đang có bệnh nhân.");
    }

    private static void EnsureTestNotCompleted(QueueVisit visit, TestRoom room)
    {
        if (room == TestRoom.Hearing && visit.HearingCompleted)
            throw new QueueRuleException("Bệnh nhân đã đo thính lực trong lượt khám này.");
        if (room == TestRoom.Endoscopy && visit.EndoscopyCompleted)
            throw new QueueRuleException("Bệnh nhân đã nội soi trong lượt khám này.");
    }

    private static VisitState WaitingState(TestRoom room) => room switch
    {
        TestRoom.Hearing => VisitState.Waiting2, TestRoom.Endoscopy => VisitState.Waiting3,
        _ => throw new QueueRuleException("Loại xét nghiệm không hợp lệ.")
    };

    private static VisitState ExaminingState(TestRoom room) => room switch
    {
        TestRoom.Hearing => VisitState.Examining2, TestRoom.Endoscopy => VisitState.Examining3,
        _ => throw new QueueRuleException("Loại xét nghiệm không hợp lệ.")
    };
}

#if F2_TESTS
// Define F2_TESTS on the server project to include these in-memory scheduling checks.
public static class F2FocusedTests
{
    private sealed class MemoryTransaction : IQueueTransaction
    {
        public Dictionary<long, QueueVisit> Visits { get; } = new();
        public Dictionary<long, PrescriptionDraft> Prescriptions { get; } = new();
        public QueueLane P1Cursor { get; set; } = QueueLane.Appointment;
        public long Sequence { get; set; }
        public IReadOnlyList<QueueVisit> ReadVisits() => Visits.Values.ToArray();
        public long AllocateEnqueueSequence() => ++Sequence;
        public void SaveVisit(QueueVisit visit) => Visits[visit.VisitId] = visit;
        public void SavePrescription(QueueVisit visit, PrescriptionDraft prescription) => Prescriptions.Add(visit.VisitId, prescription);
    }

    private static QueueEntry Entry(long number, QueueLane lane, long? sequence = null) => new(number, lane, sequence ?? number);
    private static QueueVisit Visit(long number) => new(number, number, number);
    private static void Expect(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
    }

    private static void Reject(Action action, string reason)
    {
        try { action(); }
        catch (QueueRuleException ex) { Expect(ex.Message.Contains(reason), "Vietnamese reason: " + reason); return; }
        throw new Exception("Expected rejection: " + reason);
    }

    public static void Run()
    {
        var mixed = Enumerable.Range(1, 6).Select(n => Entry(n, n % 2 == 1 ? QueueLane.Appointment : QueueLane.WalkIn)).ToArray();
        Expect(Schedule.ProjectPositions(mixed, QueueLane.Appointment).Select(p => p.TicketNumber)
            .SequenceEqual(new long[] { 1, 2, 3, 4, 5, 6 }), "D1 alternating");
        var crowded = Enumerable.Range(1, 10).Select(n => Entry(n, QueueLane.Appointment))
            .Concat(new[] { Entry(11, QueueLane.WalkIn), Entry(12, QueueLane.WalkIn) }).ToArray();
        var crowdedOrder = Schedule.ProjectPositions(crowded, QueueLane.Appointment);
        Expect(crowdedOrder[1].TicketNumber == 11 && crowdedOrder[3].TicketNumber == 12, "D1 walk-ins at calls 2,4");
        Expect(Schedule.Next(new[] { Entry(1, QueueLane.Return) }, QueueLane.Appointment)?.NextLane == QueueLane.Appointment, "skip empty and advance actual lane");
        Expect(Schedule.Next(Array.Empty<QueueEntry>(), QueueLane.Return) == null, "empty queue");
        Expect(Schedule.ProjectPositions(crowded, QueueLane.Appointment).SequenceEqual(crowdedOrder), "projection repeatable");
        Console.WriteLine("D1 passed: 1,2,3,4,5,6; walk-ins at 2 and 4");

        var tx = new MemoryTransaction();
        var service = new QueueService(tx);
        service.Admit(Visit(1), true);
        Expect(service.CallNextP1().TicketNumber == 1, "D2 call A1");
        service.SaveExamNotes(1, "Ghi chú mẫu");
        Reject(() => service.CallNextP1(), "đang có bệnh nhân");
        service.Refer(1, TestRoom.Hearing);
        for (int n = 2; n <= 11; n++) service.Admit(Visit(n), false);
        Expect(service.CallNextTest(TestRoom.Hearing).TicketNumber == 1, "P2 FIFO");
        service.CompleteTest(1, TestRoom.Hearing);
        Expect(service.GetPositions(1).Take(2).Select(p => p.TicketNumber).SequenceEqual(new long[] { 2, 1 }), "D2 W2 then A1");
        var savedCursor = tx.P1Cursor;
        var restored = new MemoryTransaction { P1Cursor = savedCursor, Sequence = tx.Sequence };
        foreach (var visit in tx.ReadVisits()) restored.SaveVisit(visit);
        Expect(new QueueService(restored).GetPositions(1).SequenceEqual(service.GetPositions(1)), "cursor and sequence restore exact projection");
        Expect(service.CallNextP1().TicketNumber == 2, "W2 actual call");
        service.Prescribe(2, new("Thuốc mẫu", "Uống theo chỉ dẫn mẫu", null, null));
        Expect(service.CallNextP1().TicketNumber == 1, "A1 actual call");
        Reject(() => service.Refer(1, TestRoom.Hearing), "đã đo thính lực");
        Reject(() => service.CompleteTest(1, TestRoom.Hearing), "đã đo thính lực");
        service.Refer(1, TestRoom.Endoscopy);
        service.CallNextTest(TestRoom.Endoscopy);
        service.CompleteTest(1, TestRoom.Endoscopy);
        Expect(tx.Visits[1].HearingCompleted && tx.Visits[1].EndoscopyCompleted && tx.Visits[1].ExamNotes == "Ghi chú mẫu", "clinical flags and notes preserved");
        Console.WriteLine("D2 passed: W2 then returned A1; recovery projection unchanged");

        // 18 calls at the demonstration cadence of 10 seconds per call. A distinct
        // patient completes P2 per interval; the two walk-ins are alone in their lane.
        var continuous = new MemoryTransaction { P1Cursor = QueueLane.Return };
        var continuousService = new QueueService(continuous);
        for (int n = 1; n <= 18; n++) continuousService.Admit(Visit(n), false, TestRoom.Hearing);
        continuousService.Admit(Visit(1000), false);
        continuousService.Admit(Visit(1001), false);
        var walkInCalls = new List<int>();
        for (int call = 1; call <= 18; call++)
        {
            var tested = continuousService.CallNextTest(TestRoom.Hearing);
            continuousService.CompleteTest(tested.VisitId, TestRoom.Hearing);
            var called = continuousService.CallNextP1();
            if (called.Lane == QueueLane.WalkIn) walkInCalls.Add(call);
            continuousService.Prescribe(called.VisitId, new("Thuốc mẫu", "Hướng dẫn mẫu", null, null));
        }
        Expect(walkInCalls.Count == 2 && walkInCalls[0] <= 3 && walkInCalls[1] <= 6, "continuous returns bound");
        Console.WriteLine($"D2 180 simulated seconds: walk-ins at calls {string.Join(",", walkInCalls)}");

        var direct = new MemoryTransaction();
        var directService = new QueueService(direct);
        Expect(directService.Admit(Visit(20), false, TestRoom.Endoscopy).State == VisitState.Waiting3, "D3 direct P3");
        Expect(directService.Admit(Visit(21), false).State == VisitState.Waiting1, "D3 normal P1");
        Expect(directService.Admit(Visit(22), false, TestRoom.Hearing).State == VisitState.Waiting2, "D3 direct P2");
        Expect(directService.Admit(Visit(23), true, TestRoom.Endoscopy).State == VisitState.Waiting3, "second direct P3");
        Expect(directService.CallNextTest(TestRoom.Endoscopy).TicketNumber == 20, "FIFO other rooms");
        directService.CompleteTest(20, TestRoom.Endoscopy);
        Expect(direct.Visits[20].Lane == QueueLane.Return && direct.Visits[20].TicketNumber == 20, "return preserves ticket");
        var returned = direct.Visits[20];
        Reject(() => directService.CompleteTest(20, TestRoom.Endoscopy), "đã nội soi");
        Expect(direct.Visits[20] == returned, "repeated completion does not mutate queue");
        Expect(directService.CallNextP1().TicketNumber == 21, "D3 standard P1 first");
        Reject(() => directService.Prescribe(21, new("", "", null, null)), "nhập thuốc");
        directService.Prescribe(21, new("Thuốc mô phỏng", "Hướng dẫn mẫu", new DateOnly(2027, 1, 10), TestRoom.Hearing));
        Expect(direct.Visits[21].State == VisitState.Waiting4 && direct.Prescriptions[21].NextVisitReferral == TestRoom.Hearing, "prescription and P4 transition");
        Reject(() => directService.Admit(Visit(21), false), "đã được đăng ký");
        Console.WriteLine("D3 passed: direct P2/P3, FIFO, duplicate test rejection, prescription to P4");
    }
}
#endif
