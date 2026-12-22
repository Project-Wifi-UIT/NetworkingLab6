using Clinic;
using Microsoft.Data.Sqlite;
using System.Globalization;

internal partial class Store
{
    static readonly string[] Lanes = ["Appointment", "WalkIn", "Return"];

    static string? Room(string state) => state switch
    {
        "Waiting1" or "Returned1" or "Consulting1" => "P1",
        "Waiting2" or "InService2" => "P2",
        "Waiting3" or "InService3" => "P3",
        "WaitingPharmacy" or "PharmacyReady" or "PharmacyCalled" => "P4",
        "Discharged" => null,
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
            "Waiting1" => item.Eligible ? "Appointment" : "WalkIn",
            "Returned1" => "Return",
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
        var queues = Lanes.Select(l => new Queue<QueueEntryItem>(entries.Where(e => e.Lane == l))).ToArray();
        int index = Array.IndexOf(Lanes, cursor);
        while (queues.Any(q => q.Count > 0))
        {
            if (queues[index].TryDequeue(out var entry)) yield return entry;
            index = (index + 1) % Lanes.Length;
        }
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
                SELECT ticket_number,full_name,appointment_eligible,state
                FROM visits JOIN patients USING(patient_id) ORDER BY ticket_number
                """, r => new Ticket(r.GetInt64(0), r.GetString(1), r.GetBoolean(2), r.GetString(3)));
            tx.Commit();
            var projected = Ordered(entries, session.NextP1Lane).GroupBy(e => e.RoomCode)
                .SelectMany(g => g.Select((e,i) => new ProjectedQueueItem(e.VisitId, e.TicketNumber, e.State,
                    e.RoomCode, e.Lane, e.EnqueueSeq, e.AppointmentEligible, i+1))).ToArray();
            var positions = projected.Select((e,i) => (e.TicketNumber, i)).ToDictionary(x => x.TicketNumber, x => x.i);
            return new(session, rooms.ToArray(), entries.ToArray(), projected,
                projected.FirstOrDefault(e => e.RoomCode == "P1")?.TicketNumber,
                Schedule.Order(tickets.OrderBy(t => positions.GetValueOrDefault(t.Number, int.MaxValue))));
        }
    }

    static bool Busy(SqliteTransaction tx, string room) =>
        Number(tx, "SELECT count(*) FROM room_occupancy WHERE room_code=$0", room) != 0;

    static void Occupy(SqliteTransaction tx, long visit, string room, string now)
    {
        string state = room switch
        {
            "P1" => "Consulting1", "P2" => "InService2", "P3" => "InService3", _ => "PharmacyCalled"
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
                if (entry.State != "PharmacyReady") return InvalidTransition();
            }
            Occupy(tx, entry.VisitId, room, Stamp(time));
            if (room == "P1")
                Run(tx, "UPDATE demo_sessions SET next_p1_lane=$0 WHERE is_active=1",
                    Lanes[(Array.IndexOf(Lanes, entry.Lane)+1) % Lanes.Length]);
            return VisitOutcome(tx, entry.VisitId);
        });
    }
}
