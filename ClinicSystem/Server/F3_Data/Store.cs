using Clinic;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;

internal partial class Store : IDisposable
{
    readonly object gate = new();
    readonly SqliteConnection db;
    readonly Func<DateTimeOffset> clock;

    public Store() : this(Path.Combine(AppContext.BaseDirectory, "clinic.db")) { }

    public Store(string dbPath, Func<DateTimeOffset>? clock = null)
    {
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        db = new(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        try
        {
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = """
                PRAGMA busy_timeout = 5000;
                PRAGMA foreign_keys = ON;
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;
                """;
            setup.ExecuteNonQuery();
            Migrate();
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (gate) db.Dispose();
    }

    public Reply Handle(Request request, FileTransferServer files)
    {
        lock (gate)
        {
            try { return Dispatch(request, files); }
            catch (JsonException) { return new(GetSnapshot().Tickets, Error: "Dữ liệu yêu cầu không hợp lệ."); }
        }
    }

    Reply Dispatch(Request req, FileTransferServer files)
    {
        Reply Refuse(string reason) => new(GetSnapshot().Tickets, Error: reason);
        Reply Result(StoreCommandResult<VisitResult> result) =>
            new(result.Snapshot.Tickets, result.TicketNumber, result.Error,
                PayloadJson: JsonSerializer.Serialize(result.Result), Warning: result.Message);
        switch (req.Action)
        {
            case Actions.Snapshot: return new(GetSnapshot().Tickets);
            case Actions.GetHistory:
                var queue = GetSnapshot().Tickets;
                return new(queue, PayloadJson: JsonSerializer.Serialize(Consultation(queue)));
            case Actions.LookupPatient:
                var matches = SearchPatients(req.Name ?? "").Select(p => new PatientMatch(
                    p.PatientNumber, p.FullName, p.BirthDate == null ? null : DateOnly.ParseExact(p.BirthDate,
                    "yyyy-MM-dd", CultureInfo.InvariantCulture), p.ActiveTicketNumber, p.PendingOrderRoom));
                return new(GetSnapshot().Tickets, PayloadJson: JsonSerializer.Serialize(matches));
            case Actions.Register:
                DateTimeOffset? appointment = null;
                if (req.AppointmentTime != null)
                {
                    if (!DateTimeOffset.TryParseExact(req.AppointmentTime, "O", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var at)) return Refuse("Giờ hẹn không hợp lệ.");
                    appointment = at;
                }
                return Result(RegisterPatient(new(req.Id, req.Name, req.PatientId, req.BirthDate,
                    appointment, appointment == null && req.Appointment)));
            case Actions.CallRoom1: return Result(CallNext(req.Id, "P1"));
            case Actions.CallRoom when req.Room is "P2" or "P3": return Result(CallNext(req.Id, req.Room));
            case Actions.StartSession:
                var session = StartNewSession(req.Id, req.Name);
                return new(session.Snapshot.Tickets, Error: session.Error);
        }

        if (req.Action is not (Actions.SaveExam or Actions.ReferTest or Actions.SavePrescription
            or Actions.CompleteHearing or Actions.CompleteEndoscopy or Actions.MarkPharmacyReady
            or Actions.CallRoom or Actions.Dispense))
            return Refuse("Thao tác không hợp lệ.");

        // The public visit number is the ticket. Migrated tickets can differ from SQLite row IDs.
        using var lookup = db.CreateCommand();
        lookup.CommandText = "SELECT visit_id FROM visits WHERE ticket_number=$ticket";
        lookup.Parameters.AddWithValue("$ticket", req.VisitNumber ?? -1);
        if (lookup.ExecuteScalar() is not long visit) return Refuse("Không tìm thấy số phiếu.");
        switch (req.Action)
        {
            case Actions.SaveExam: return Result(SaveExam(req.Id, visit, req.Notes ?? ""));
            case Actions.ReferTest: return Result(OrderTest(req.Id, visit, req.Room ?? "", notes: req.Notes));
            case Actions.SavePrescription:
                var draft = JsonSerializer.Deserialize<ConsultationPrescription>(req.PayloadJson ?? "null");
                if (draft == null || string.IsNullOrWhiteSpace(draft.Medication)
                    || string.IsNullOrWhiteSpace(draft.Instructions) || draft.NextVisitReferral is not (null or 2 or 3))
                    return Refuse("Đơn thuốc không hợp lệ.");
                return Result(PrescribeAndQueuePharmacy(req.Id, visit,
                    $"{draft.Medication} • {draft.Instructions}", req.Notes,
                    draft.FollowUpDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    draft.NextVisitReferral is int n ? $"P{n}" : null));
            case Actions.CompleteHearing:
            case Actions.CompleteEndoscopy:
                if (!files.Exists(req.FileId)) return Refuse("Chưa có tệp kết quả hoàn chỉnh.");
                if (req.Action == Actions.CompleteEndoscopy && string.IsNullOrWhiteSpace(req.Notes))
                    return Refuse("Thiếu mô tả nội soi.");
                return Result(CompleteTest(req.Id, visit, req.Action == Actions.CompleteHearing ? "P2" : "P3",
                    req.Notes ?? "", req.FileId));
            case Actions.MarkPharmacyReady: return Result(AdvancePharmacy(req.Id, visit, VisitStatus.PharmacyReady));
            case Actions.CallRoom when req.Room == "P4": return Result(AdvancePharmacy(req.Id, visit, VisitStatus.PharmacyCalled));
            case Actions.Dispense: return Result(AdvancePharmacy(req.Id, visit, VisitStatus.Discharged));
            default: return Refuse("Thao tác không hợp lệ.");
        }
    }

    static string Stamp(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    static SqliteCommand Command(SqliteTransaction tx, string sql, params object?[] args)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++)
            cmd.Parameters.AddWithValue("$" + i, args[i] ?? DBNull.Value);
        return cmd;
    }

    static void Run(SqliteTransaction tx, string sql, params object?[] args)
    {
        using var cmd = Command(tx, sql, args);
        cmd.ExecuteNonQuery();
    }

    static long Number(SqliteTransaction tx, string sql, params object?[] args)
    {
        using var cmd = Command(tx, sql, args);
        return (long)(cmd.ExecuteScalar() ?? throw new InvalidDataException("Missing database row"));
    }

    static List<T> Read<T>(SqliteTransaction tx, string sql, Func<SqliteDataReader,T> map, params object?[] args)
    {
        using var cmd = Command(tx, sql, args);
        using var reader = cmd.ExecuteReader();
        List<T> rows = [];
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    static long? Id(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : row.GetInt64(i);
    static string? Text(SqliteDataReader row, int i) => row.IsDBNull(i) ? null : row.GetString(i);

    // Sort object keys recursively. Array order is part of command identity.
    static object? Canonical(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(p => p.Name, p => Canonical(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Select(Canonical).ToArray(),
        _ => element
    };

    static string Payload(object value) => JsonSerializer.Serialize(Canonical(JsonSerializer.SerializeToElement(value)));
    static string Hash(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    static void Log<T>(SqliteTransaction tx, string id, string action, string json, CommandExecution<T> result, string now)
    {
        Run(tx, """
            INSERT INTO command_log(request_id,action,payload_hash,canonical_payload,outcome_kind,
                created_visit,session_id,patient_id,visit_id,ticket_number,error_code,message,result_json,created_at)
            VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13)
            """, id, action, Hash(json), json, result.OutcomeKind, result.CreatedVisit, result.SessionId,
            result.PatientId, result.VisitId, result.TicketNumber, result.ErrorCode, result.Message,
            JsonSerializer.Serialize(result.Result), now);
    }

    public StoreCommandResult<T> ExecuteCommand<T>(Guid requestId, string action, object normalizedPayload,
        Func<SqliteConnection, SqliteTransaction, DateTimeOffset, CommandExecution<T>> handler)
    {
        lock (gate)
        {
            if (requestId == Guid.Empty)
                return new(new("Rejected", ErrorCode: "INVALID_REQUEST_ID", Message: "Thiếu mã yêu cầu."), GetSnapshot(), false);

            var json = Payload(normalizedPayload);
            var id = requestId.ToString();
            using var tx = db.BeginTransaction(deferred: false);
            bool replay = false;
            var outcome = Read<CommandExecution<T>>(tx, """
                SELECT action,payload_hash,outcome_kind,result_json,created_visit,session_id,
                       patient_id,visit_id,ticket_number,error_code,message FROM command_log WHERE request_id=$0
                """, r =>
                {
                    if (r.GetString(0) != action || r.GetString(1) != Hash(json))
                        return new("Rejected", ErrorCode: "PAYLOAD_CONFLICT",
                            Message: "Mã yêu cầu đã dùng cho thao tác hoặc dữ liệu khác.");
                    replay = true;
                    return new(r.GetString(2), r.IsDBNull(3) ? default : JsonSerializer.Deserialize<T>(r.GetString(3)),
                        r.GetBoolean(4), Id(r,5), Id(r,6), Id(r,7), Id(r,8), Text(r,9), Text(r,10));
                }, id).SingleOrDefault();

            if (outcome is null)
            {
                var now = clock().ToUniversalTime();
                tx.Save("domain");
                outcome = handler(db, tx, now);
                if (outcome.OutcomeKind == "Rejected") tx.Rollback("domain");
                tx.Release("domain");
                Log(tx, id, action, json, outcome, Stamp(now));
            }
            tx.Commit();
            return new(outcome, GetSnapshot(), replay);
        }
    }
    const string Schema = """
        CREATE TABLE IF NOT EXISTS schema_migrations(
            version INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            applied_at TEXT NOT NULL
        );
        CREATE TABLE demo_sessions(
            session_id INTEGER PRIMARY KEY AUTOINCREMENT,
            label TEXT NOT NULL,
            is_active INTEGER NOT NULL CHECK(is_active IN (0,1)), next_p1_lane TEXT NOT NULL DEFAULT 'Appointment' CHECK(next_p1_lane IN ('Appointment','WalkIn','Return')),
            started_at TEXT NOT NULL,
            ended_at TEXT NULL
        );
        CREATE TABLE ticket_sequence(
            id INTEGER PRIMARY KEY CHECK(id = 1),
            last_ticket_number INTEGER NOT NULL
        );
        CREATE TABLE queue_sequence(
            id INTEGER PRIMARY KEY CHECK(id = 1),
            last_enqueue_seq INTEGER NOT NULL
        );
        CREATE TABLE patients(
            patient_id INTEGER PRIMARY KEY AUTOINCREMENT,
            patient_number TEXT NOT NULL UNIQUE,
            full_name TEXT NOT NULL,
            normalized_name TEXT NOT NULL,
            birth_date TEXT NULL,
            created_at TEXT NOT NULL
        );
        CREATE TABLE visits(
            visit_id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id INTEGER NOT NULL REFERENCES demo_sessions(session_id),
            patient_id INTEGER NOT NULL REFERENCES patients(patient_id),
            ticket_number INTEGER NOT NULL UNIQUE,
            registration_request_id TEXT NOT NULL UNIQUE,
            state TEXT NOT NULL,
            appointment_eligible INTEGER NOT NULL CHECK(appointment_eligible IN (0,1)),
            legacy_appointment_flag INTEGER NOT NULL DEFAULT 0 CHECK(legacy_appointment_flag IN (0,1)),
            scheduled_at TEXT NULL,
            registered_at TEXT NOT NULL,
            discharged_at TEXT NULL
        );
        CREATE TABLE queue_entries(
            entry_id INTEGER PRIMARY KEY AUTOINCREMENT,
            visit_id INTEGER NOT NULL UNIQUE REFERENCES visits(visit_id),
            session_id INTEGER NOT NULL REFERENCES demo_sessions(session_id),
            room_code TEXT NOT NULL CHECK(room_code IN ('P1','P2','P3','P4')),
            lane TEXT NOT NULL CHECK(lane IN ('Appointment','WalkIn','Return','Fifo')),
            enqueue_seq INTEGER NOT NULL UNIQUE,
            enqueued_at TEXT NOT NULL
        );
        CREATE TABLE room_occupancy(
            room_code TEXT PRIMARY KEY CHECK(room_code IN ('P1','P2','P3','P4')),
            visit_id INTEGER NOT NULL UNIQUE REFERENCES visits(visit_id),
            occupied_at TEXT NOT NULL
        );
        CREATE TABLE pending_orders(
            order_id INTEGER PRIMARY KEY AUTOINCREMENT,
            patient_id INTEGER NOT NULL REFERENCES patients(patient_id),
            source_visit_id INTEGER NULL REFERENCES visits(visit_id),
            reserved_visit_id INTEGER NULL REFERENCES visits(visit_id),
            test_room TEXT NOT NULL CHECK(test_room IN ('P2','P3')),
            status TEXT NOT NULL CHECK(status IN ('Pending','Reserved','Completed','Cancelled')),
            notes TEXT NULL,
            created_at TEXT NOT NULL,
            reserved_at TEXT NULL,
            completed_at TEXT NULL
        );
        CREATE TABLE test_results(
            result_id INTEGER PRIMARY KEY AUTOINCREMENT,
            visit_id INTEGER NOT NULL REFERENCES visits(visit_id),
            order_id INTEGER NULL UNIQUE REFERENCES pending_orders(order_id),
            room_code TEXT NOT NULL CHECK(room_code IN ('P2','P3')),
            summary TEXT NOT NULL,
            artifact_path TEXT NULL,
            recorded_at TEXT NOT NULL,
            UNIQUE(visit_id, room_code)
        );
        CREATE TABLE prescriptions(
            prescription_id INTEGER PRIMARY KEY AUTOINCREMENT,
            visit_id INTEGER NOT NULL UNIQUE REFERENCES visits(visit_id),
            content TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE TABLE dispensing_records(
            dispensing_id INTEGER PRIMARY KEY AUTOINCREMENT,
            visit_id INTEGER NOT NULL UNIQUE REFERENCES visits(visit_id),
            prescription_id INTEGER NOT NULL REFERENCES prescriptions(prescription_id),
            dispensed_at TEXT NOT NULL
        );
        CREATE TABLE command_log(
            request_id TEXT PRIMARY KEY,
            action TEXT NOT NULL,
            payload_hash TEXT NOT NULL,
            canonical_payload TEXT NOT NULL,
            outcome_kind TEXT NOT NULL CHECK(outcome_kind IN ('Success','Warning','Rejected')),
            created_visit INTEGER NOT NULL DEFAULT 0 CHECK(created_visit IN (0,1)),
            session_id INTEGER NULL REFERENCES demo_sessions(session_id),
            patient_id INTEGER NULL REFERENCES patients(patient_id),
            visit_id INTEGER NULL REFERENCES visits(visit_id),
            ticket_number INTEGER NULL,
            error_code TEXT NULL,
            message TEXT NULL,
            result_json TEXT NULL,
            created_at TEXT NOT NULL
        );
        CREATE UNIQUE INDEX ux_demo_sessions_one_active ON demo_sessions(is_active) WHERE is_active = 1;
        CREATE UNIQUE INDEX ux_visits_one_active_per_patient ON visits(patient_id) WHERE state <> 'Discharged';
        CREATE INDEX ix_visits_session_state ON visits(session_id, state);
        CREATE INDEX ix_queue_entries_room_lane_seq ON queue_entries(room_code, lane, enqueue_seq);
        CREATE INDEX ix_pending_orders_patient_status_room ON pending_orders(patient_id, status, test_room);
        """;

    static void UpgradeClinical(SqliteTransaction tx, string now)
    {
        if (Number(tx, "SELECT count(*) FROM schema_migrations WHERE version=2") != 0) return;
        Run(tx, """
            ALTER TABLE visits ADD COLUMN exam_notes TEXT NOT NULL DEFAULT '';
            ALTER TABLE prescriptions ADD COLUMN follow_up TEXT;
            ALTER TABLE prescriptions ADD COLUMN next_room TEXT;
            CREATE UNIQUE INDEX one_reserved_test ON pending_orders(reserved_visit_id,test_room)
                WHERE status='Reserved';
            INSERT INTO schema_migrations VALUES(2,'clinical_details',$0);
            """, now);
    }

    void Migrate()
    {
        using var tx = db.BeginTransaction(deferred: false);
        bool HasTable(string name) => Number(tx, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$0", name) != 0;
        if (HasTable("schema_migrations") && Number(tx, "SELECT count(*) FROM schema_migrations WHERE version=1") != 0)
        {
            UpgradeClinical(tx, Stamp(clock()));
            tx.Commit();
            return;
        }

        var now = Stamp(clock());
        bool legacy = HasTable("visits");
        long high = 0;
        if (legacy)
        {
            var columns = Read(tx, "SELECT name FROM pragma_table_info('visits')", r => r.GetString(0));
            if (!columns.Contains("number") || columns.Contains("visit_id"))
                throw new InvalidDataException("Unknown visits schema");
            if (HasTable("sqlite_sequence"))
                high = Number(tx, "SELECT coalesce(max(seq),0) FROM sqlite_sequence WHERE name='visits'");
            Run(tx, "ALTER TABLE visits RENAME TO visits_legacy");
        }

        Run(tx, Schema);
        Run(tx, """
            INSERT INTO demo_sessions(label,is_active,started_at) VALUES('Initial Session',1,$0);
            INSERT INTO queue_sequence VALUES(1,0);
            """, now);
        if (legacy)
        {
            var rows = Read(tx, "SELECT number,request_id,name,appointment,state FROM visits_legacy ORDER BY number",
                r => (Ticket: r.GetInt64(0), Request: r.GetString(1), Name: r.GetString(2),
                      Flag: r.GetInt64(3), State: r.GetString(4)));
            long session = ActiveSession(tx).SessionId;
            foreach (var row in rows)
            {
                if (row.Flag is not (0 or 1)) throw new InvalidDataException("Invalid appointment flag");
                bool flag = row.Flag == 1;
                high = Math.Max(high, row.Ticket);
                var patient = CreatePatient(tx, row.Name, null, now);
                long visit = Number(tx, """
                    INSERT INTO visits(session_id,patient_id,ticket_number,registration_request_id,state,
                        appointment_eligible,legacy_appointment_flag,registered_at,discharged_at)
                    VALUES($0,$1,$2,$3,$4,$5,$5,$6,$7) RETURNING visit_id
                    """, session, patient, row.Ticket, row.Request, row.State, flag, now,
                    row.State == VisitStatus.Discharged ? now : null);
                switch (row.State)
                {
                    case VisitStatus.Waiting1: case VisitStatus.Returned1: case VisitStatus.Waiting2: case VisitStatus.Waiting3:
                    case VisitStatus.WaitingPharmacy: case VisitStatus.PharmacyReady:
                        Enqueue(tx, visit, now);
                        break;
                    case VisitStatus.Consulting1: case VisitStatus.InService2: case VisitStatus.InService3: case VisitStatus.PharmacyCalled:
                        Run(tx, "INSERT INTO room_occupancy VALUES($0,$1,$2)", Room(row.State), visit, now);
                        break;
                    case VisitStatus.Discharged: break;
                    default: throw new InvalidDataException("Unknown legacy visit state");
                }
                var input = new RegisterCommand(Guid.Empty, row.Name, LegacyAppointmentFlag: flag);
                Log(tx, Guid.TryParse(row.Request, out var guid) ? guid.ToString() : row.Request,
                    "Register", Payload(RegistrationPayload(input)), VisitOutcome(tx, visit, created: true), now);
            }
            if (Number(tx, "SELECT count(*) FROM patients") != rows.Count ||
                Number(tx, "SELECT count(*) FROM visits") != rows.Count ||
                Number(tx, "SELECT count(*) FROM command_log") != rows.Count ||
                Number(tx, "SELECT count(*) FROM visits JOIN patients USING(patient_id) JOIN demo_sessions USING(session_id)") != rows.Count)
                throw new InvalidDataException("Incomplete legacy import");
            Run(tx, "DROP TABLE visits_legacy");
        }
        Run(tx, "INSERT INTO ticket_sequence VALUES(1,$0)", Math.Max(0, high));
        if (Read(tx, "PRAGMA foreign_key_check", r => r.GetString(0)).Count != 0)
            throw new InvalidDataException("Broken foreign keys");
        Run(tx, "INSERT INTO schema_migrations VALUES(1,'f3_initial_schema_and_legacy_migration',$0)", now);
        UpgradeClinical(tx, now);
        tx.Commit();
    }
}

namespace Clinic
{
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
}
