using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Clinic;
using Microsoft.Data.Sqlite;

// TODO(integration): Align state string constants with F2/F3 canonical state enum/constants once merged.
public static class ClinicalStates
{
    public const string Waiting1 = "Waiting1";
    public const string In1 = "In1";
    public const string Waiting2 = "Waiting2";
    public const string In2 = "In2";
    public const string Waiting3 = "Waiting3";
    public const string In3 = "In3";
    public const string WaitingPharmacy = "WaitingPharmacy";
    public const string Ready = "Ready";
    public const string CalledPharmacy = "CalledPharmacy";
    public const string Dispensed = "Dispensed";

    public static readonly string[] AllValidStates =
    [
        Waiting1,
        In1,
        Waiting2,
        In2,
        Waiting3,
        In3,
        WaitingPharmacy,
        Ready,
        CalledPharmacy,
        Dispensed
    ];

    static readonly HashSet<string> ValidSet = new(AllValidStates, StringComparer.Ordinal);

    public static bool IsValid(string? state) =>
        !string.IsNullOrWhiteSpace(state) && ValidSet.Contains(state);

    public static bool IsActive(string? state) =>
        IsValid(state) && !string.Equals(state, Dispensed, StringComparison.Ordinal);

    public static string GetVietnameseLabel(string? state) => state switch
    {
        Waiting1 => "Chờ khám P1",
        In1 => "Đang khám P1",
        Waiting2 => "Chờ đo thính lực (P2)",
        In2 => "Đang đo thính lực (P2)",
        Waiting3 => "Chờ nội soi (P3)",
        In3 => "Đang nội soi (P3)",
        WaitingPharmacy => "Chờ soạn thuốc",
        Ready => "Mời đến lấy thuốc",
        CalledPharmacy => "Đang gọi nhận thuốc",
        Dispensed => "Đã phát thuốc",
        _ => string.IsNullOrWhiteSpace(state) ? "Không xác định" : state
    };
}

public enum ClinicalOrderType
{
    Hearing,
    Endoscopy
}

public static class ClinicalOrderTypeExtensions
{
    public static string ToStorageValue(this ClinicalOrderType type) => type switch
    {
        ClinicalOrderType.Hearing => "Hearing",
        ClinicalOrderType.Endoscopy => "Endoscopy",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Loại chỉ định không hợp lệ.")
    };

    public static string ToVietnameseLabel(this ClinicalOrderType type) => type switch
    {
        ClinicalOrderType.Hearing => "Đo thính lực (P2)",
        ClinicalOrderType.Endoscopy => "Nội soi (P3)",
        _ => "Không xác định"
    };

    public static string ToWaitingState(this ClinicalOrderType type) => type switch
    {
        ClinicalOrderType.Hearing => ClinicalStates.Waiting2,
        ClinicalOrderType.Endoscopy => ClinicalStates.Waiting3,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Loại chỉ định không hợp lệ.")
    };

    public static string ToInProgressState(this ClinicalOrderType type) => type switch
    {
        ClinicalOrderType.Hearing => ClinicalStates.In2,
        ClinicalOrderType.Endoscopy => ClinicalStates.In3,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Loại chỉ định không hợp lệ.")
    };

    public static bool TryParse(string? value, out ClinicalOrderType type)
    {
        if (string.Equals(value, "Hearing", StringComparison.OrdinalIgnoreCase))
        {
            type = ClinicalOrderType.Hearing;
            return true;
        }
        if (string.Equals(value, "Endoscopy", StringComparison.OrdinalIgnoreCase))
        {
            type = ClinicalOrderType.Endoscopy;
            return true;
        }
        type = default;
        return false;
    }
}

// TODO(integration): Bind IAttachmentVerifier to F1's chunked upload / attachment registry once merged.
public sealed record AttachmentMetadata(
    string AttachmentId,
    bool IsCompleted,
    long? PatientId,
    long? VisitId,
    string? TestType,
    string? StoredPath,
    string OriginalFileName,
    long ByteSize,
    string Sha256);

public interface IAttachmentVerifier
{
    AttachmentMetadata? Resolve(string attachmentId);
}

public sealed record VisitSnapshot(
    long VisitId,
    long TicketNumber,
    long PatientId,
    string PatientName,
    bool Appointment,
    string State);

public sealed record VisitTableMapping(
    string TableName,
    string VisitIdColumn,
    string TicketNumberColumn,
    string PatientIdExpression,
    string PatientNameColumn,
    string AppointmentColumn,
    string StateColumn);

// TODO(integration): F3 can supply a custom IVisitStateAdapter matching migrated visits/patients tables, or use DefaultSqliteVisitStateAdapter.
public interface IVisitStateAdapter
{
    VisitSnapshot? GetVisit(SqliteConnection connection, SqliteTransaction? tx, long visitId);
    void UpdateState(SqliteConnection connection, SqliteTransaction tx, long visitId, string newState);
    IReadOnlyList<VisitSnapshot> GetActiveVisits(SqliteConnection connection, SqliteTransaction? tx);
    VisitTableMapping ResolveMapping(SqliteConnection connection, SqliteTransaction? tx);
}

public sealed class DefaultSqliteVisitStateAdapter : IVisitStateAdapter
{
    public VisitTableMapping ResolveMapping(SqliteConnection connection, SqliteTransaction? tx)
    {
        var cols = GetColumns(connection, tx, "visits");
        if (cols.Count == 0)
            throw new InvalidOperationException("Bảng visits chưa tồn tại trong cơ sở dữ liệu.");

        string visitIdCol = Pick(cols, "visit_id", "number");
        string ticketCol = Pick(cols, "ticket_number", "number", visitIdCol);
        string patientIdExpr = cols.Contains("patient_id")
            ? "COALESCE(patient_id, " + visitIdCol + ")"
            : visitIdCol;
        string nameCol = Pick(cols, "patient_name", "name");
        string apptCol = Pick(cols, "appointment", "has_appointment");
        string stateCol = Pick(cols, "state");

        return new VisitTableMapping("visits", visitIdCol, ticketCol, patientIdExpr, nameCol, apptCol, stateCol);
    }

    public VisitSnapshot? GetVisit(SqliteConnection connection, SqliteTransaction? tx, long visitId)
    {
        var m = ResolveMapping(connection, tx);
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"""
            SELECT {m.VisitIdColumn}, {m.TicketNumberColumn}, {m.PatientIdExpression},
                   {m.PatientNameColumn}, {m.AppointmentColumn}, {m.StateColumn}
            FROM {m.TableName}
            WHERE {m.VisitIdColumn} = $visitId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$visitId", visitId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return ReadVisit(reader);
    }

    public void UpdateState(SqliteConnection connection, SqliteTransaction tx, long visitId, string newState)
    {
        var m = ResolveMapping(connection, tx);
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"UPDATE {m.TableName} SET {m.StateColumn} = $state WHERE {m.VisitIdColumn} = $visitId;";
        cmd.Parameters.AddWithValue("$state", newState);
        cmd.Parameters.AddWithValue("$visitId", visitId);
        int affected = cmd.ExecuteNonQuery();
        if (affected != 1)
            throw new InvalidOperationException($"Không thể cập nhật trạng thái lượt khám #{visitId}.");
    }

    public IReadOnlyList<VisitSnapshot> GetActiveVisits(SqliteConnection connection, SqliteTransaction? tx)
    {
        var m = ResolveMapping(connection, tx);
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"""
            SELECT {m.VisitIdColumn}, {m.TicketNumberColumn}, {m.PatientIdExpression},
                   {m.PatientNameColumn}, {m.AppointmentColumn}, {m.StateColumn}
            FROM {m.TableName}
            WHERE {m.StateColumn} <> $dispensed
            ORDER BY {m.TicketNumberColumn} ASC, {m.VisitIdColumn} ASC;
            """;
        cmd.Parameters.AddWithValue("$dispensed", ClinicalStates.Dispensed);
        using var reader = cmd.ExecuteReader();
        List<VisitSnapshot> list = [];
        while (reader.Read())
            list.Add(ReadVisit(reader));
        return list;
    }

    static VisitSnapshot ReadVisit(SqliteDataReader r) =>
        new(
            VisitId: r.GetInt64(0),
            TicketNumber: r.GetInt64(1),
            PatientId: r.GetInt64(2),
            PatientName: r.IsDBNull(3) ? string.Empty : r.GetString(3),
            Appointment: !r.IsDBNull(4) && r.GetInt64(4) != 0,
            State: r.IsDBNull(5) ? string.Empty : r.GetString(5));

    static HashSet<string> GetColumns(SqliteConnection connection, SqliteTransaction? tx, string tableName)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = cmd.ExecuteReader();
        HashSet<string> cols = new(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            cols.Add(reader.GetString(1));
        return cols;
    }

    static string Pick(HashSet<string> cols, params string[] candidates)
    {
        foreach (var c in candidates)
            if (cols.Contains(c)) return c;
        throw new InvalidOperationException(
            $"Bảng visits thiếu cột bắt buộc. Ứng viên: {string.Join(", ", candidates)}");
    }

    static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction? tx)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        return cmd;
    }
}

public sealed record ClinicalResult<T>(
    bool Success,
    T? Data,
    string? Error,
    bool IsIdempotentReplay = false)
{
    public static ClinicalResult<T> Ok(T data, bool isIdempotentReplay = false) =>
        new(true, data, null, isIdempotentReplay);

    public static ClinicalResult<T> Fail(string error) =>
        new(false, default, error, false);
}

public sealed record ClinicalOrderRecord(
    long OrderId,
    long VisitId,
    long PatientId,
    ClinicalOrderType RoomType,
    string Status,
    string Source,
    long? SourceFollowUpId,
    bool ReturnedToP1,
    string CreatedAt,
    string? CompletedAt,
    string? RequestId);

public sealed record RoomQueueItem(
    long OrderId,
    long VisitId,
    long TicketNumber,
    long PatientId,
    string PatientName,
    bool Appointment,
    ClinicalOrderType RoomType,
    string OrderStatus,
    string VisitState,
    string Source,
    long? SourceFollowUpId,
    string CreatedAt);

public sealed record AudiogramRecord(
    long Id,
    long VisitId,
    long PatientId,
    long OrderId,
    string AttachmentId,
    string OriginalFileName,
    long FileSize,
    string Sha256,
    string Summary,
    string PerformedAt,
    string RequestId);

public sealed record EndoscopyRecord(
    long Id,
    long VisitId,
    long PatientId,
    long OrderId,
    string AttachmentId,
    string OriginalFileName,
    long FileSize,
    string Sha256,
    string Description,
    string PerformedAt,
    string RequestId);

public sealed record MedicationItem(
    string Name,
    string Dosage,
    string Instructions,
    int Quantity);

public sealed record PrescriptionRecord(
    long Id,
    long VisitId,
    long PatientId,
    string DiagnosisNotes,
    IReadOnlyList<MedicationItem> Medications,
    string? FollowUpDate,
    string CreatedAt,
    string RequestId);

public sealed record FollowUpOrderRecord(
    long FollowUpId,
    long SourceVisitId,
    long PatientId,
    ClinicalOrderType OrderType,
    string Status,
    long? RoutedVisitId,
    string CreatedAt,
    string? RoutedAt,
    string? CompletedAt,
    string? RequestId);

public sealed record PrescriptionHistoryItem(
    PrescriptionRecord Prescription,
    IReadOnlyList<FollowUpOrderRecord> NextVisitOrders);

public sealed record PharmacyRecord(
    long VisitId,
    long PatientId,
    long PrescriptionId,
    string Status,
    string StatusLabel,
    string EnqueuedAt,
    string? ReadyAt,
    string? CalledAt,
    string? DispensedAt,
    string? DispenseRequestId);

public sealed record PharmacyQueueItem(
    long VisitId,
    long TicketNumber,
    long PatientId,
    string PatientName,
    bool Appointment,
    long PrescriptionId,
    string Status,
    string StatusLabel,
    string MedicationSummary,
    string? FollowUpDate,
    string NextVisitOrdersBadge,
    string EnqueuedAt,
    string? ReadyAt,
    string? CalledAt,
    string? DispensedAt);

public sealed record PatientHistoryResult(
    long PatientId,
    long? CurrentVisitId,
    IReadOnlyList<AudiogramRecord> CurrentAudiograms,
    IReadOnlyList<AudiogramRecord> PriorAudiograms,
    IReadOnlyList<EndoscopyRecord> CurrentEndoscopies,
    IReadOnlyList<EndoscopyRecord> PriorEndoscopies,
    PrescriptionHistoryItem? CurrentPrescription,
    IReadOnlyList<PrescriptionHistoryItem> PriorPrescriptions,
    IReadOnlyList<FollowUpOrderRecord> PendingFollowUpOrders);

public sealed record SavePrescriptionResult(
    PrescriptionRecord Prescription,
    IReadOnlyList<FollowUpOrderRecord> CreatedFollowUpOrders,
    PharmacyRecord PharmacyRecord,
    string NewVisitState);

public sealed record FollowUpRoutingResult(
    bool WasRoutedFromFollowUp,
    FollowUpOrderRecord? FollowUpOrder,
    ClinicalOrderRecord? ClinicalOrder,
    string TargetState);

public sealed record ClinicalReconciliationReport(
    IReadOnlyDictionary<string, long> VisitCountsByState,
    long TotalVisits,
    long ActiveQueueCount,
    long DischargedCount,
    long OrphanClinicalOrders,
    long OrphanAudiograms,
    long OrphanEndoscopies,
    long OrphanPrescriptions,
    long OrphanFollowUpOrders,
    long OrphanPharmacyRecords,
    long DeadEndVisits,
    long MismatchedPharmacyStates,
    long InvalidStateVisits,
    bool IsHealthy);

public sealed record CompleteAudiogramCommand(
    long VisitId,
    string AttachmentId,
    string? Summary,
    Guid RequestId,
    string? ExpectedSha256 = null,
    DateTimeOffset? PerformedAt = null);

public sealed record CompleteEndoscopyCommand(
    long VisitId,
    string AttachmentId,
    string Description,
    Guid RequestId,
    string? ExpectedSha256 = null,
    DateTimeOffset? PerformedAt = null);

public sealed record SavePrescriptionCommand(
    long VisitId,
    string? DiagnosisNotes,
    IReadOnlyList<MedicationItem> Medications,
    string? FollowUpDate,
    IReadOnlyList<ClinicalOrderType>? NextVisitOrders,
    Guid RequestId,
    DateTimeOffset? CreatedAt = null);

public sealed class ClinicalService
{
    public const long MaxAttachmentBytes = 20L * 1024 * 1024; // 20 MiB (comfortably supports >= 2 MB images)

    public const string ReconciliationReportSql = """
        SELECT state, COUNT(*) AS cnt
        FROM visits
        GROUP BY state
        ORDER BY state;
        """;

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    readonly IAttachmentVerifier attachmentVerifier;
    readonly IVisitStateAdapter visitAdapter;

    public ClinicalService(
        IAttachmentVerifier? attachmentVerifier = null,
        IVisitStateAdapter? visitAdapter = null)
    {
        this.attachmentVerifier = attachmentVerifier ?? new NullAttachmentVerifier();
        this.visitAdapter = visitAdapter ?? new DefaultSqliteVisitStateAdapter();
    }

    sealed class NullAttachmentVerifier : IAttachmentVerifier
    {
        public AttachmentMetadata? Resolve(string attachmentId) => null;
    }

    public void EnsureSchema(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        if (transaction == null)
        {
            using var fk = connection.CreateCommand();
            fk.CommandText = "PRAGMA foreign_keys = ON;";
            fk.ExecuteNonQuery();
        }

        // Ensure starter-compatible visits table exists when running against a fresh DB.
        using (var cmd = CreateCommand(connection, transaction))
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS visits(
                    number INTEGER PRIMARY KEY AUTOINCREMENT,
                    request_id TEXT UNIQUE NOT NULL,
                    name TEXT NOT NULL,
                    appointment INTEGER NOT NULL,
                    state TEXT NOT NULL DEFAULT 'Waiting1'
                );
                """;
            cmd.ExecuteNonQuery();
        }

        // Safely add optional columns on starter visits table without breaking starter INSERTs.
        var visitCols = GetTableColumns(connection, transaction, "visits");
        if (!visitCols.Contains("patient_id"))
        {
            using var alter = CreateCommand(connection, transaction);
            alter.CommandText = "ALTER TABLE visits ADD COLUMN patient_id INTEGER;";
            alter.ExecuteNonQuery();
        }
        if (!visitCols.Contains("created_at"))
        {
            using var alter = CreateCommand(connection, transaction);
            alter.CommandText = "ALTER TABLE visits ADD COLUMN created_at TEXT;";
            alter.ExecuteNonQuery();
        }

        using var schema = CreateCommand(connection, transaction);
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS follow_up_orders(
                follow_up_id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_visit_id INTEGER NOT NULL,
                patient_id INTEGER NOT NULL,
                order_type TEXT NOT NULL CHECK(order_type IN ('Hearing','Endoscopy')),
                status TEXT NOT NULL DEFAULT 'Pending' CHECK(status IN ('Pending','Routed','Completed')),
                routed_visit_id INTEGER UNIQUE,
                created_at TEXT NOT NULL,
                routed_at TEXT,
                completed_at TEXT,
                request_id TEXT UNIQUE,
                UNIQUE(source_visit_id, order_type)
            );
            CREATE INDEX IF NOT EXISTS idx_follow_up_patient_status
                ON follow_up_orders(patient_id, status, follow_up_id);

            CREATE TABLE IF NOT EXISTS clinical_orders(
                order_id INTEGER PRIMARY KEY AUTOINCREMENT,
                visit_id INTEGER NOT NULL,
                patient_id INTEGER NOT NULL,
                room_type TEXT NOT NULL CHECK(room_type IN ('Hearing','Endoscopy')),
                status TEXT NOT NULL DEFAULT 'Pending' CHECK(status IN ('Pending','InProgress','Completed')),
                source TEXT NOT NULL CHECK(source IN ('Consultation','FollowUp')),
                source_follow_up_id INTEGER REFERENCES follow_up_orders(follow_up_id),
                returned_to_p1 INTEGER NOT NULL DEFAULT 0 CHECK(returned_to_p1 IN (0,1)),
                created_at TEXT NOT NULL,
                completed_at TEXT,
                request_id TEXT UNIQUE,
                call_request_id TEXT UNIQUE,
                UNIQUE(visit_id, room_type)
            );
            CREATE INDEX IF NOT EXISTS idx_clinical_orders_room_status
                ON clinical_orders(room_type, status, order_id);
            CREATE INDEX IF NOT EXISTS idx_clinical_orders_patient
                ON clinical_orders(patient_id, visit_id);

            CREATE TABLE IF NOT EXISTS audiograms(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                visit_id INTEGER NOT NULL,
                patient_id INTEGER NOT NULL,
                order_id INTEGER NOT NULL UNIQUE REFERENCES clinical_orders(order_id),
                attachment_id TEXT NOT NULL,
                original_file_name TEXT NOT NULL,
                file_size INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                summary TEXT NOT NULL DEFAULT '',
                performed_at TEXT NOT NULL,
                request_id TEXT NOT NULL UNIQUE
            );
            CREATE INDEX IF NOT EXISTS idx_audiograms_patient_time
                ON audiograms(patient_id, performed_at DESC, id DESC);

            CREATE TABLE IF NOT EXISTS endoscopies(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                visit_id INTEGER NOT NULL,
                patient_id INTEGER NOT NULL,
                order_id INTEGER NOT NULL UNIQUE REFERENCES clinical_orders(order_id),
                attachment_id TEXT NOT NULL,
                original_file_name TEXT NOT NULL,
                file_size INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                description TEXT NOT NULL,
                performed_at TEXT NOT NULL,
                request_id TEXT NOT NULL UNIQUE
            );
            CREATE INDEX IF NOT EXISTS idx_endoscopies_patient_time
                ON endoscopies(patient_id, performed_at DESC, id DESC);

            CREATE TABLE IF NOT EXISTS prescriptions(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                visit_id INTEGER NOT NULL UNIQUE,
                patient_id INTEGER NOT NULL,
                diagnosis_notes TEXT NOT NULL DEFAULT '',
                medications TEXT NOT NULL,
                follow_up_date TEXT,
                created_at TEXT NOT NULL,
                request_id TEXT NOT NULL UNIQUE
            );
            CREATE INDEX IF NOT EXISTS idx_prescriptions_patient_time
                ON prescriptions(patient_id, created_at DESC, id DESC);

            CREATE TABLE IF NOT EXISTS pharmacy_records(
                visit_id INTEGER PRIMARY KEY,
                patient_id INTEGER NOT NULL,
                prescription_id INTEGER NOT NULL UNIQUE REFERENCES prescriptions(id),
                status TEXT NOT NULL DEFAULT 'WaitingPharmacy'
                    CHECK(status IN ('WaitingPharmacy','Ready','CalledPharmacy','Dispensed')),
                enqueued_at TEXT NOT NULL,
                ready_at TEXT,
                called_at TEXT,
                dispensed_at TEXT,
                ready_request_id TEXT UNIQUE,
                called_request_id TEXT UNIQUE,
                request_id TEXT UNIQUE
            );
            CREATE INDEX IF NOT EXISTS idx_pharmacy_status_time
                ON pharmacy_records(status, enqueued_at ASC, visit_id ASC);
            """;
        schema.ExecuteNonQuery();
    }

    public IReadOnlyList<VisitSnapshot> GetActiveQueue(
        SqliteConnection connection,
        SqliteTransaction? tx = null) =>
        visitAdapter.GetActiveVisits(connection, tx);

    public IReadOnlyList<RoomQueueItem> GetRoomQueue(
        SqliteConnection connection,
        SqliteTransaction? tx,
        ClinicalOrderType roomType)
    {
        var m = visitAdapter.ResolveMapping(connection, tx);
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"""
            SELECT o.order_id, o.visit_id, v.{m.TicketNumberColumn}, o.patient_id,
                   v.{m.PatientNameColumn}, v.{m.AppointmentColumn}, o.room_type,
                   o.status, v.{m.StateColumn}, o.source, o.source_follow_up_id, o.created_at
            FROM clinical_orders o
            INNER JOIN {m.TableName} v ON v.{m.VisitIdColumn} = o.visit_id
            WHERE o.room_type = $roomType
              AND o.status IN ('Pending','InProgress')
              AND v.{m.StateColumn} <> $dispensed
            ORDER BY CASE o.status WHEN 'InProgress' THEN 0 ELSE 1 END, o.order_id ASC;
            """;
        cmd.Parameters.AddWithValue("$roomType", roomType.ToStorageValue());
        cmd.Parameters.AddWithValue("$dispensed", ClinicalStates.Dispensed);

        using var r = cmd.ExecuteReader();
        List<RoomQueueItem> items = [];
        while (r.Read())
        {
            ClinicalOrderTypeExtensions.TryParse(r.GetString(6), out var rt);
            items.Add(new RoomQueueItem(
                OrderId: r.GetInt64(0),
                VisitId: r.GetInt64(1),
                TicketNumber: r.GetInt64(2),
                PatientId: r.GetInt64(3),
                PatientName: r.IsDBNull(4) ? string.Empty : r.GetString(4),
                Appointment: !r.IsDBNull(5) && r.GetInt64(5) != 0,
                RoomType: rt,
                OrderStatus: r.GetString(7),
                VisitState: r.GetString(8),
                Source: r.GetString(9),
                SourceFollowUpId: r.IsDBNull(10) ? null : r.GetInt64(10),
                CreatedAt: r.GetString(11)));
        }
        return items;
    }

    public ClinicalResult<ClinicalOrderRecord> CreateCurrentReferral(
        SqliteConnection connection,
        SqliteTransaction tx,
        long visitId,
        ClinicalOrderType roomType,
        Guid requestId,
        DateTimeOffset? createdAt = null)
    {
        if (requestId == Guid.Empty)
            return ClinicalResult<ClinicalOrderRecord>.Fail("Thiếu mã yêu cầu (request_id) khi tạo chỉ định.");

        string reqIdStr = requestId.ToString("D");
        var existingByReq = GetOrderByRequestId(connection, tx, reqIdStr);
        if (existingByReq != null)
        {
            if (existingByReq.VisitId == visitId && existingByReq.RoomType == roomType)
                return ClinicalResult<ClinicalOrderRecord>.Ok(existingByReq, isIdempotentReplay: true);

            return ClinicalResult<ClinicalOrderRecord>.Fail(
                "Xung đột yêu cầu: Mã request_id đã được sử dụng cho chỉ định khác.");
        }

        var visit = visitAdapter.GetVisit(connection, tx, visitId);
        if (visit == null)
            return ClinicalResult<ClinicalOrderRecord>.Fail($"Không tìm thấy lượt khám #{visitId}.");

        // Enforce at most one order per room type per visit regardless of current status.
        var existingSameType = GetOrderByVisitAndRoom(connection, tx, visitId, roomType);
        if (existingSameType != null)
        {
            string msg = roomType == ClinicalOrderType.Hearing
                ? "Từ chối chỉ định: Bệnh nhân đã có chỉ định đo thính lực trong lần khám này."
                : "Từ chối chỉ định: Bệnh nhân đã có chỉ định nội soi trong lần khám này.";
            return ClinicalResult<ClinicalOrderRecord>.Fail(msg);
        }

        if (!string.Equals(visit.State, ClinicalStates.In1, StringComparison.Ordinal))
        {
            return ClinicalResult<ClinicalOrderRecord>.Fail(
                $"Từ chối chỉ định: Chỉ bác sĩ đang khám tại Phòng 1 ({ClinicalStates.In1}) mới được tạo chỉ định cận lâm sàng. Trạng thái hiện tại: {ClinicalStates.GetVietnameseLabel(visit.State)}.");
        }

        // Prevent sending a patient to two rooms simultaneously.
        var openOrder = GetOpenOrderForVisit(connection, tx, visitId);
        if (openOrder != null)
        {
            return ClinicalResult<ClinicalOrderRecord>.Fail(
                $"Từ chối chỉ định: Bệnh nhân đang có chỉ định {openOrder.RoomType.ToVietnameseLabel()} chưa hoàn tất.");
        }

        string ts = FormatUtc(createdAt ?? DateTimeOffset.UtcNow);
        long orderId;
        using (var cmd = CreateCommand(connection, tx))
        {
            cmd.CommandText = """
                INSERT INTO clinical_orders(
                    visit_id, patient_id, room_type, status, source, source_follow_up_id,
                    returned_to_p1, created_at, completed_at, request_id
                )
                VALUES($visitId, $patientId, $roomType, 'Pending', 'Consultation', NULL, 0, $createdAt, NULL, $reqId);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$visitId", visit.VisitId);
            cmd.Parameters.AddWithValue("$patientId", visit.PatientId);
            cmd.Parameters.AddWithValue("$roomType", roomType.ToStorageValue());
            cmd.Parameters.AddWithValue("$createdAt", ts);
            cmd.Parameters.AddWithValue("$reqId", reqIdStr);
            orderId = (long)cmd.ExecuteScalar()!;
        }

        visitAdapter.UpdateState(connection, tx, visit.VisitId, roomType.ToWaitingState());

        var created = new ClinicalOrderRecord(
            orderId, visit.VisitId, visit.PatientId, roomType,
            "Pending", "Consultation", null, false, ts, null, reqIdStr);
        return ClinicalResult<ClinicalOrderRecord>.Ok(created);
    }

    public ClinicalResult<RoomQueueItem> CallNextForRoom(
        SqliteConnection connection,
        SqliteTransaction tx,
        ClinicalOrderType roomType,
        Guid requestId)
    {
        if (requestId == Guid.Empty)
            return ClinicalResult<RoomQueueItem>.Fail("Thiếu mã yêu cầu (request_id) khi gọi số.");

        string reqIdStr = requestId.ToString("D");
        var replay = GetRoomQueueItemByCallRequestId(connection, tx, roomType, reqIdStr);
        if (replay != null)
            return ClinicalResult<RoomQueueItem>.Ok(replay, isIdempotentReplay: true);

        // Ensure another room didn't use the same requestId.
        using (var conflictCmd = CreateCommand(connection, tx))
        {
            conflictCmd.CommandText = "SELECT room_type FROM clinical_orders WHERE call_request_id = $reqId LIMIT 1;";
            conflictCmd.Parameters.AddWithValue("$reqId", reqIdStr);
            var existingRoom = conflictCmd.ExecuteScalar() as string;
            if (existingRoom != null)
                return ClinicalResult<RoomQueueItem>.Fail("Xung đột yêu cầu: Mã gọi số đã được sử dụng cho phòng khác.");
        }

        // Check if this room already has a patient in progress.
        using (var inProgCmd = CreateCommand(connection, tx))
        {
            inProgCmd.CommandText = """
                SELECT COUNT(*) FROM clinical_orders
                WHERE room_type = $roomType AND status = 'InProgress';
                """;
            inProgCmd.Parameters.AddWithValue("$roomType", roomType.ToStorageValue());
            long inProg = (long)inProgCmd.ExecuteScalar()!;
            if (inProg > 0)
            {
                return ClinicalResult<RoomQueueItem>.Fail(
                    $"{roomType.ToVietnameseLabel()} đang có bệnh nhân thực hiện. Vui lòng hoàn tất và chuyển về P1 trước khi gọi số tiếp theo.");
            }
        }

        long? nextOrderId = null;
        long nextVisitId = 0;
        using (var nextCmd = CreateCommand(connection, tx))
        {
            nextCmd.CommandText = """
                SELECT order_id, visit_id
                FROM clinical_orders
                WHERE room_type = $roomType AND status = 'Pending'
                ORDER BY order_id ASC
                LIMIT 1;
                """;
            nextCmd.Parameters.AddWithValue("$roomType", roomType.ToStorageValue());
            using var r = nextCmd.ExecuteReader();
            if (r.Read())
            {
                nextOrderId = r.GetInt64(0);
                nextVisitId = r.GetInt64(1);
            }
        }

        if (nextOrderId == null)
        {
            return ClinicalResult<RoomQueueItem>.Fail(
                $"Hiện không có bệnh nhân nào đang chờ tại {roomType.ToVietnameseLabel()}.");
        }

        var visit = visitAdapter.GetVisit(connection, tx, nextVisitId);
        if (visit == null)
            return ClinicalResult<RoomQueueItem>.Fail($"Không tìm thấy lượt khám #{nextVisitId}.");

        if (!string.Equals(visit.State, roomType.ToWaitingState(), StringComparison.Ordinal))
        {
            return ClinicalResult<RoomQueueItem>.Fail(
                $"Trạng thái không hợp lệ: Lượt khám #{visit.TicketNumber} đang ở '{ClinicalStates.GetVietnameseLabel(visit.State)}', không thể gọi vào {roomType.ToVietnameseLabel()}.");
        }

        using (var upd = CreateCommand(connection, tx))
        {
            upd.CommandText = """
                UPDATE clinical_orders
                SET status = 'InProgress', call_request_id = $reqId
                WHERE order_id = $orderId AND status = 'Pending';
                """;
            upd.Parameters.AddWithValue("$reqId", reqIdStr);
            upd.Parameters.AddWithValue("$orderId", nextOrderId.Value);
            if (upd.ExecuteNonQuery() != 1)
                return ClinicalResult<RoomQueueItem>.Fail("Không thể gọi số do chỉ định đã thay đổi trạng thái.");
        }

        visitAdapter.UpdateState(connection, tx, nextVisitId, roomType.ToInProgressState());
        var item = GetRoomQueueItemByOrderId(connection, tx, nextOrderId.Value)!;
        return ClinicalResult<RoomQueueItem>.Ok(item);
    }

    public ClinicalResult<AudiogramRecord> CompleteAudiogram(
        SqliteConnection connection,
        SqliteTransaction tx,
        CompleteAudiogramCommand cmd,
        Action<SqliteConnection, SqliteTransaction, long, long, DateTimeOffset> enqueueReturnToP1)
    {
        ArgumentNullException.ThrowIfNull(enqueueReturnToP1);
        if (cmd.RequestId == Guid.Empty)
            return ClinicalResult<AudiogramRecord>.Fail("Thiếu mã yêu cầu (request_id) khi lưu thính lực đồ.");

        string reqIdStr = cmd.RequestId.ToString("D");
        string normalizedSummary = (cmd.Summary ?? string.Empty).Trim();

        // Check idempotency first.
        var existingByReq = GetAudiogramByRequestId(connection, tx, reqIdStr);
        if (existingByReq != null)
        {
            bool samePayload =
                existingByReq.VisitId == cmd.VisitId &&
                string.Equals(existingByReq.AttachmentId, cmd.AttachmentId?.Trim() ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(existingByReq.Summary, normalizedSummary, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(cmd.ExpectedSha256) ||
                 string.Equals(existingByReq.Sha256, cmd.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase));

            if (samePayload)
                return ClinicalResult<AudiogramRecord>.Ok(existingByReq, isIdempotentReplay: true);

            return ClinicalResult<AudiogramRecord>.Fail(
                "Xung đột dữ liệu: Mã request_id đã được dùng để lưu kết quả thính lực đồ với nội dung khác.");
        }

        var visit = visitAdapter.GetVisit(connection, tx, cmd.VisitId);
        if (visit == null)
            return ClinicalResult<AudiogramRecord>.Fail($"Không tìm thấy lượt khám #{cmd.VisitId}.");

        var order = GetOrderByVisitAndRoom(connection, tx, cmd.VisitId, ClinicalOrderType.Hearing);
        if (order == null)
            return ClinicalResult<AudiogramRecord>.Fail("Từ chối lưu: Lượt khám này chưa có chỉ định đo thính lực (P2).");

        if (string.Equals(order.Status, "Completed", StringComparison.Ordinal))
            return ClinicalResult<AudiogramRecord>.Fail("Từ chối lưu: Chỉ định đo thính lực của lượt khám này đã hoàn tất và đã chuyển về P1.");

        if (!string.Equals(visit.State, ClinicalStates.In2, StringComparison.Ordinal) ||
            !string.Equals(order.Status, "InProgress", StringComparison.Ordinal))
        {
            return ClinicalResult<AudiogramRecord>.Fail(
                $"Chuyển trạng thái không hợp lệ: Bệnh nhân phải đang thực hiện tại Phòng 2 (In2) mới có thể lưu thính lực đồ. Trạng thái hiện tại: {ClinicalStates.GetVietnameseLabel(visit.State)}.");
        }

        var verified = VerifyAttachment(cmd.AttachmentId, visit, ClinicalOrderType.Hearing, cmd.ExpectedSha256);
        if (!verified.Success)
            return ClinicalResult<AudiogramRecord>.Fail(verified.Error!);

        var att = verified.Data!;
        DateTimeOffset performedAt = (cmd.PerformedAt ?? DateTimeOffset.UtcNow).ToUniversalTime();
        string performedAtIso = FormatUtc(performedAt);

        long id;
        using (var ins = CreateCommand(connection, tx))
        {
            ins.CommandText = """
                INSERT INTO audiograms(
                    visit_id, patient_id, order_id, attachment_id, original_file_name,
                    file_size, sha256, summary, performed_at, request_id
                )
                VALUES($visitId, $patientId, $orderId, $attId, $fileName, $size, $sha, $summary, $performedAt, $reqId);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$visitId", visit.VisitId);
            ins.Parameters.AddWithValue("$patientId", visit.PatientId);
            ins.Parameters.AddWithValue("$orderId", order.OrderId);
            ins.Parameters.AddWithValue("$attId", att.AttachmentId);
            ins.Parameters.AddWithValue("$fileName", att.SanitizedFileName);
            ins.Parameters.AddWithValue("$size", att.ByteSize);
            ins.Parameters.AddWithValue("$sha", att.Sha256Lower);
            ins.Parameters.AddWithValue("$summary", normalizedSummary);
            ins.Parameters.AddWithValue("$performedAt", performedAtIso);
            ins.Parameters.AddWithValue("$reqId", reqIdStr);
            id = (long)ins.ExecuteScalar()!;
        }

        CompleteOrderAndReturnOnce(connection, tx, order, visit, performedAt, performedAtIso, enqueueReturnToP1);

        var record = new AudiogramRecord(
            id, visit.VisitId, visit.PatientId, order.OrderId,
            att.AttachmentId, att.SanitizedFileName, att.ByteSize, att.Sha256Lower,
            normalizedSummary, performedAtIso, reqIdStr);
        return ClinicalResult<AudiogramRecord>.Ok(record);
    }

    public ClinicalResult<EndoscopyRecord> CompleteEndoscopy(
        SqliteConnection connection,
        SqliteTransaction tx,
        CompleteEndoscopyCommand cmd,
        Action<SqliteConnection, SqliteTransaction, long, long, DateTimeOffset> enqueueReturnToP1)
    {
        ArgumentNullException.ThrowIfNull(enqueueReturnToP1);
        if (cmd.RequestId == Guid.Empty)
            return ClinicalResult<EndoscopyRecord>.Fail("Thiếu mã yêu cầu (request_id) khi lưu kết quả nội soi.");

        string reqIdStr = cmd.RequestId.ToString("D");
        string normalizedDesc = (cmd.Description ?? string.Empty).Trim();

        // Check idempotency first.
        var existingByReq = GetEndoscopyByRequestId(connection, tx, reqIdStr);
        if (existingByReq != null)
        {
            bool samePayload =
                existingByReq.VisitId == cmd.VisitId &&
                string.Equals(existingByReq.AttachmentId, cmd.AttachmentId?.Trim() ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(existingByReq.Description, normalizedDesc, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(cmd.ExpectedSha256) ||
                 string.Equals(existingByReq.Sha256, cmd.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase));

            if (samePayload)
                return ClinicalResult<EndoscopyRecord>.Ok(existingByReq, isIdempotentReplay: true);

            return ClinicalResult<EndoscopyRecord>.Fail(
                "Xung đột dữ liệu: Mã request_id đã được dùng để lưu kết quả nội soi với nội dung khác.");
        }

        if (string.IsNullOrWhiteSpace(normalizedDesc))
            return ClinicalResult<EndoscopyRecord>.Fail("Thiếu mô tả nội soi: Vui lòng nhập mô tả kết quả trước khi lưu.");

        var visit = visitAdapter.GetVisit(connection, tx, cmd.VisitId);
        if (visit == null)
            return ClinicalResult<EndoscopyRecord>.Fail($"Không tìm thấy lượt khám #{cmd.VisitId}.");

        var order = GetOrderByVisitAndRoom(connection, tx, cmd.VisitId, ClinicalOrderType.Endoscopy);
        if (order == null)
            return ClinicalResult<EndoscopyRecord>.Fail("Từ chối lưu: Lượt khám này chưa có chỉ định nội soi (P3).");

        if (string.Equals(order.Status, "Completed", StringComparison.Ordinal))
            return ClinicalResult<EndoscopyRecord>.Fail("Từ chối lưu: Chỉ định nội soi của lượt khám này đã hoàn tất và đã chuyển về P1.");

        if (!string.Equals(visit.State, ClinicalStates.In3, StringComparison.Ordinal) ||
            !string.Equals(order.Status, "InProgress", StringComparison.Ordinal))
        {
            return ClinicalResult<EndoscopyRecord>.Fail(
                $"Chuyển trạng thái không hợp lệ: Bệnh nhân phải đang thực hiện tại Phòng 3 (In3) mới có thể lưu kết quả nội soi. Trạng thái hiện tại: {ClinicalStates.GetVietnameseLabel(visit.State)}.");
        }

        var verified = VerifyAttachment(cmd.AttachmentId, visit, ClinicalOrderType.Endoscopy, cmd.ExpectedSha256);
        if (!verified.Success)
            return ClinicalResult<EndoscopyRecord>.Fail(verified.Error!);

        var att = verified.Data!;
        DateTimeOffset performedAt = (cmd.PerformedAt ?? DateTimeOffset.UtcNow).ToUniversalTime();
        string performedAtIso = FormatUtc(performedAt);

        long id;
        using (var ins = CreateCommand(connection, tx))
        {
            ins.CommandText = """
                INSERT INTO endoscopies(
                    visit_id, patient_id, order_id, attachment_id, original_file_name,
                    file_size, sha256, description, performed_at, request_id
                )
                VALUES($visitId, $patientId, $orderId, $attId, $fileName, $size, $sha, $desc, $performedAt, $reqId);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$visitId", visit.VisitId);
            ins.Parameters.AddWithValue("$patientId", visit.PatientId);
            ins.Parameters.AddWithValue("$orderId", order.OrderId);
            ins.Parameters.AddWithValue("$attId", att.AttachmentId);
            ins.Parameters.AddWithValue("$fileName", att.SanitizedFileName);
            ins.Parameters.AddWithValue("$size", att.ByteSize);
            ins.Parameters.AddWithValue("$sha", att.Sha256Lower);
            ins.Parameters.AddWithValue("$desc", normalizedDesc);
            ins.Parameters.AddWithValue("$performedAt", performedAtIso);
            ins.Parameters.AddWithValue("$reqId", reqIdStr);
            id = (long)ins.ExecuteScalar()!;
        }

        CompleteOrderAndReturnOnce(connection, tx, order, visit, performedAt, performedAtIso, enqueueReturnToP1);

        var record = new EndoscopyRecord(
            id, visit.VisitId, visit.PatientId, order.OrderId,
            att.AttachmentId, att.SanitizedFileName, att.ByteSize, att.Sha256Lower,
            normalizedDesc, performedAtIso, reqIdStr);
        return ClinicalResult<EndoscopyRecord>.Ok(record);
    }

    void CompleteOrderAndReturnOnce(
        SqliteConnection connection,
        SqliteTransaction tx,
        ClinicalOrderRecord order,
        VisitSnapshot visit,
        DateTimeOffset performedAt,
        string performedAtIso,
        Action<SqliteConnection, SqliteTransaction, long, long, DateTimeOffset> enqueueReturnToP1)
    {
        using (var updOrder = CreateCommand(connection, tx))
        {
            updOrder.CommandText = """
                UPDATE clinical_orders
                SET status = 'Completed', completed_at = $completedAt
                WHERE order_id = $orderId AND status <> 'Completed';
                """;
            updOrder.Parameters.AddWithValue("$completedAt", performedAtIso);
            updOrder.Parameters.AddWithValue("$orderId", order.OrderId);
            if (updOrder.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Chỉ định cận lâm sàng đã được hoàn tất trước đó.");
        }

        if (order.SourceFollowUpId.HasValue)
        {
            using var updFollowUp = CreateCommand(connection, tx);
            updFollowUp.CommandText = """
                UPDATE follow_up_orders
                SET status = 'Completed', completed_at = $completedAt
                WHERE follow_up_id = $followUpId AND status IN ('Pending','Routed');
                """;
            updFollowUp.Parameters.AddWithValue("$completedAt", performedAtIso);
            updFollowUp.Parameters.AddWithValue("$followUpId", order.SourceFollowUpId.Value);
            updFollowUp.ExecuteNonQuery();
        }

        // Guard exact-once return to Room 1 inside the same SQLite transaction.
        using (var markReturned = CreateCommand(connection, tx))
        {
            markReturned.CommandText = """
                UPDATE clinical_orders
                SET returned_to_p1 = 1
                WHERE order_id = $orderId AND returned_to_p1 = 0;
                """;
            markReturned.Parameters.AddWithValue("$orderId", order.OrderId);
            if (markReturned.ExecuteNonQuery() == 1)
            {
                visitAdapter.UpdateState(connection, tx, visit.VisitId, ClinicalStates.Waiting1);
                enqueueReturnToP1(connection, tx, visit.VisitId, visit.TicketNumber, performedAt);
            }
        }
    }

    public PatientHistoryResult GetPatientHistory(
        SqliteConnection connection,
        SqliteTransaction? tx,
        long patientId,
        long? currentVisitId = null)
    {
        List<AudiogramRecord> currentAudiograms = [];
        List<AudiogramRecord> priorAudiograms = [];
        using (var cmd = CreateCommand(connection, tx))
        {
            cmd.CommandText = """
                SELECT id, visit_id, patient_id, order_id, attachment_id, original_file_name,
                       file_size, sha256, summary, performed_at, request_id
                FROM audiograms
                WHERE patient_id = $patientId
                ORDER BY performed_at DESC, id DESC;
                """;
            cmd.Parameters.AddWithValue("$patientId", patientId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var item = ReadAudiogram(r);
                if (currentVisitId.HasValue && item.VisitId == currentVisitId.Value)
                    currentAudiograms.Add(item);
                else
                    priorAudiograms.Add(item);
            }
        }

        List<EndoscopyRecord> currentEndoscopies = [];
        List<EndoscopyRecord> priorEndoscopies = [];
        using (var cmd = CreateCommand(connection, tx))
        {
            cmd.CommandText = """
                SELECT id, visit_id, patient_id, order_id, attachment_id, original_file_name,
                       file_size, sha256, description, performed_at, request_id
                FROM endoscopies
                WHERE patient_id = $patientId
                ORDER BY performed_at DESC, id DESC;
                """;
            cmd.Parameters.AddWithValue("$patientId", patientId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var item = ReadEndoscopy(r);
                if (currentVisitId.HasValue && item.VisitId == currentVisitId.Value)
                    currentEndoscopies.Add(item);
                else
                    priorEndoscopies.Add(item);
            }
        }

        var allFollowUps = GetFollowUpOrdersByPatient(connection, tx, patientId);
        var followUpsBySourceVisit = allFollowUps
            .GroupBy(f => f.SourceVisitId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<FollowUpOrderRecord>)g.ToList());

        PrescriptionHistoryItem? currentRx = null;
        List<PrescriptionHistoryItem> priorRx = [];
        using (var cmd = CreateCommand(connection, tx))
        {
            cmd.CommandText = """
                SELECT id, visit_id, patient_id, diagnosis_notes, medications, follow_up_date, created_at, request_id
                FROM prescriptions
                WHERE patient_id = $patientId
                ORDER BY created_at DESC, id DESC;
                """;
            cmd.Parameters.AddWithValue("$patientId", patientId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var rx = ReadPrescription(r);
                var linkedFollowUps = followUpsBySourceVisit.TryGetValue(rx.VisitId, out var list)
                    ? list
                    : Array.Empty<FollowUpOrderRecord>();
                var item = new PrescriptionHistoryItem(rx, linkedFollowUps);
                if (currentVisitId.HasValue && rx.VisitId == currentVisitId.Value)
                    currentRx = item;
                else
                    priorRx.Add(item);
            }
        }

        var pendingFollowUps = allFollowUps
            .Where(f => string.Equals(f.Status, "Pending", StringComparison.Ordinal))
            .OrderBy(f => f.FollowUpId)
            .ToList();

        return new PatientHistoryResult(
            PatientId: patientId,
            CurrentVisitId: currentVisitId,
            CurrentAudiograms: currentAudiograms,
            PriorAudiograms: priorAudiograms,
            CurrentEndoscopies: currentEndoscopies,
            PriorEndoscopies: priorEndoscopies,
            CurrentPrescription: currentRx,
            PriorPrescriptions: priorRx,
            PendingFollowUpOrders: pendingFollowUps);
    }

    public ClinicalResult<SavePrescriptionResult> SavePrescription(
        SqliteConnection connection,
        SqliteTransaction tx,
        SavePrescriptionCommand cmd)
    {
        if (cmd.RequestId == Guid.Empty)
            return ClinicalResult<SavePrescriptionResult>.Fail("Thiếu mã yêu cầu (request_id) khi lưu toa thuốc.");

        string reqIdStr = cmd.RequestId.ToString("D");
        string notes = (cmd.DiagnosisNotes ?? string.Empty).Trim();
        string? normalizedFollowUpDate = NormalizeIsoDate(cmd.FollowUpDate);
        if (cmd.FollowUpDate != null && !string.IsNullOrWhiteSpace(cmd.FollowUpDate) && normalizedFollowUpDate == null)
            return ClinicalResult<SavePrescriptionResult>.Fail("Ngày tái khám không hợp lệ. Vui lòng dùng định dạng YYYY-MM-DD.");

        var normalizedMeds = (cmd.Medications ?? [])
            .Select(m => new MedicationItem(
                (m.Name ?? string.Empty).Trim(),
                (m.Dosage ?? string.Empty).Trim(),
                (m.Instructions ?? string.Empty).Trim(),
                m.Quantity))
            .ToList();

        var distinctFollowUpTypes = (cmd.NextVisitOrders ?? [])
            .Distinct()
            .OrderBy(t => t)
            .ToList();

        string medsJson = JsonSerializer.Serialize(normalizedMeds, JsonOptions);

        // Idempotency check by request_id.
        var existingByReq = GetPrescriptionByRequestId(connection, tx, reqIdStr);
        if (existingByReq != null)
        {
            var existingFollowUps = GetFollowUpOrdersBySourceVisit(connection, tx, existingByReq.VisitId);
            var existingTypes = existingFollowUps.Select(f => f.OrderType).OrderBy(t => t).ToList();
            string existingMedsJson = JsonSerializer.Serialize(existingByReq.Medications, JsonOptions);

            bool samePayload =
                existingByReq.VisitId == cmd.VisitId &&
                string.Equals(existingByReq.DiagnosisNotes, notes, StringComparison.Ordinal) &&
                string.Equals(existingByReq.FollowUpDate ?? string.Empty, normalizedFollowUpDate ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(existingMedsJson, medsJson, StringComparison.Ordinal) &&
                existingTypes.SequenceEqual(distinctFollowUpTypes);

            if (samePayload)
            {
                var ph = GetPharmacyRecordByVisit(connection, tx, existingByReq.VisitId)!;
                var visitNow = visitAdapter.GetVisit(connection, tx, existingByReq.VisitId);
                return ClinicalResult<SavePrescriptionResult>.Ok(
                    new SavePrescriptionResult(existingByReq, existingFollowUps, ph, visitNow?.State ?? ph.Status),
                    isIdempotentReplay: true);
            }

            return ClinicalResult<SavePrescriptionResult>.Fail(
                "Xung đột dữ liệu: Mã request_id đã được sử dụng cho toa thuốc khác.");
        }

        if (normalizedMeds.Count == 0 || normalizedMeds.Any(m => string.IsNullOrWhiteSpace(m.Name) || m.Quantity <= 0))
        {
            return ClinicalResult<SavePrescriptionResult>.Fail(
                "Toa thuốc không hợp lệ: Cần ít nhất một loại thuốc với tên đầy đủ và số lượng lớn hơn 0.");
        }

        var visit = visitAdapter.GetVisit(connection, tx, cmd.VisitId);
        if (visit == null)
            return ClinicalResult<SavePrescriptionResult>.Fail($"Không tìm thấy lượt khám #{cmd.VisitId}.");

        if (string.Equals(visit.State, ClinicalStates.Dispensed, StringComparison.Ordinal))
            return ClinicalResult<SavePrescriptionResult>.Fail("Từ chối kê toa: Bệnh nhân đã phát thuốc và xuất viện.");

        var existingForVisit = GetPrescriptionByVisitId(connection, tx, cmd.VisitId);
        if (existingForVisit != null)
            return ClinicalResult<SavePrescriptionResult>.Fail("Từ chối kê toa: Lượt khám này đã có toa thuốc.");

        if (!string.Equals(visit.State, ClinicalStates.In1, StringComparison.Ordinal))
        {
            return ClinicalResult<SavePrescriptionResult>.Fail(
                $"Từ chối kê toa: Bệnh nhân phải đang khám tại Phòng 1 ({ClinicalStates.In1}). Trạng thái hiện tại: {ClinicalStates.GetVietnameseLabel(visit.State)}.");
        }

        DateTimeOffset now = (cmd.CreatedAt ?? DateTimeOffset.UtcNow).ToUniversalTime();
        string nowIso = FormatUtc(now);

        long rxId;
        using (var ins = CreateCommand(connection, tx))
        {
            ins.CommandText = """
                INSERT INTO prescriptions(visit_id, patient_id, diagnosis_notes, medications, follow_up_date, created_at, request_id)
                VALUES($visitId, $patientId, $notes, $meds, $followUpDate, $createdAt, $reqId);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$visitId", visit.VisitId);
            ins.Parameters.AddWithValue("$patientId", visit.PatientId);
            ins.Parameters.AddWithValue("$notes", notes);
            ins.Parameters.AddWithValue("$meds", medsJson);
            ins.Parameters.AddWithValue("$followUpDate", (object?)normalizedFollowUpDate ?? DBNull.Value);
            ins.Parameters.AddWithValue("$createdAt", nowIso);
            ins.Parameters.AddWithValue("$reqId", reqIdStr);
            rxId = (long)ins.ExecuteScalar()!;
        }

        // Write optional next-visit orders ONLY to follow_up_orders — NEVER to current clinical_orders.
        List<FollowUpOrderRecord> createdFollowUps = [];
        foreach (var orderType in distinctFollowUpTypes)
        {
            using var insFu = CreateCommand(connection, tx);
            insFu.CommandText = """
                INSERT INTO follow_up_orders(source_visit_id, patient_id, order_type, status, routed_visit_id, created_at)
                VALUES($sourceVisitId, $patientId, $orderType, 'Pending', NULL, $createdAt);
                SELECT last_insert_rowid();
                """;
            insFu.Parameters.AddWithValue("$sourceVisitId", visit.VisitId);
            insFu.Parameters.AddWithValue("$patientId", visit.PatientId);
            insFu.Parameters.AddWithValue("$orderType", orderType.ToStorageValue());
            insFu.Parameters.AddWithValue("$createdAt", nowIso);
            long fuId = (long)insFu.ExecuteScalar()!;
            createdFollowUps.Add(new FollowUpOrderRecord(
                fuId, visit.VisitId, visit.PatientId, orderType, "Pending", null, nowIso, null, null, null));
        }

        using (var insPh = CreateCommand(connection, tx))
        {
            insPh.CommandText = """
                INSERT INTO pharmacy_records(visit_id, patient_id, prescription_id, status, enqueued_at)
                VALUES($visitId, $patientId, $rxId, $status, $enqueuedAt);
                """;
            insPh.Parameters.AddWithValue("$visitId", visit.VisitId);
            insPh.Parameters.AddWithValue("$patientId", visit.PatientId);
            insPh.Parameters.AddWithValue("$rxId", rxId);
            insPh.Parameters.AddWithValue("$status", ClinicalStates.WaitingPharmacy);
            insPh.Parameters.AddWithValue("$enqueuedAt", nowIso);
            insPh.ExecuteNonQuery();
        }

        visitAdapter.UpdateState(connection, tx, visit.VisitId, ClinicalStates.WaitingPharmacy);

        var rx = new PrescriptionRecord(
            rxId, visit.VisitId, visit.PatientId, notes, normalizedMeds, normalizedFollowUpDate, nowIso, reqIdStr);
        var phRecord = new PharmacyRecord(
            visit.VisitId, visit.PatientId, rxId, ClinicalStates.WaitingPharmacy,
            ClinicalStates.GetVietnameseLabel(ClinicalStates.WaitingPharmacy),
            nowIso, null, null, null, null);

        return ClinicalResult<SavePrescriptionResult>.Ok(
            new SavePrescriptionResult(rx, createdFollowUps, phRecord, ClinicalStates.WaitingPharmacy));
    }

    // F3 registration routing hook: preview oldest pending follow-up order.
    public FollowUpOrderRecord? PeekPendingFollowUpOrder(
        SqliteConnection connection,
        SqliteTransaction? tx,
        long patientId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT follow_up_id, source_visit_id, patient_id, order_type, status,
                   routed_visit_id, created_at, routed_at, completed_at, request_id
            FROM follow_up_orders
            WHERE patient_id = $patientId AND status = 'Pending'
            ORDER BY follow_up_id ASC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$patientId", patientId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadFollowUpOrder(r) : null;
    }

    // F3 registration routing hook: atomically claim pending follow-up order for a new visit exactly once.
    public ClinicalResult<FollowUpRoutingResult> ClaimFollowUpOrderForVisit(
        SqliteConnection connection,
        SqliteTransaction tx,
        long patientId,
        long newVisitId,
        Guid requestId,
        DateTimeOffset? routedAt = null)
    {
        if (requestId == Guid.Empty)
            return ClinicalResult<FollowUpRoutingResult>.Fail("Thiếu mã yêu cầu (request_id) khi điều phối chỉ định tái khám.");

        string reqIdStr = requestId.ToString("D");

        // Idempotency replay by request_id.
        using (var replayCmd = CreateCommand(connection, tx))
        {
            replayCmd.CommandText = """
                SELECT follow_up_id, source_visit_id, patient_id, order_type, status,
                       routed_visit_id, created_at, routed_at, completed_at, request_id
                FROM follow_up_orders
                WHERE request_id = $reqId
                LIMIT 1;
                """;
            replayCmd.Parameters.AddWithValue("$reqId", reqIdStr);
            using var r = replayCmd.ExecuteReader();
            if (r.Read())
            {
                var fu = ReadFollowUpOrder(r);
                if (fu.PatientId == patientId && fu.RoutedVisitId == newVisitId)
                {
                    var existingOrder = GetOrderByVisitAndRoom(connection, tx, newVisitId, fu.OrderType);
                    return ClinicalResult<FollowUpRoutingResult>.Ok(
                        new FollowUpRoutingResult(true, fu, existingOrder, fu.OrderType.ToWaitingState()),
                        isIdempotentReplay: true);
                }

                return ClinicalResult<FollowUpRoutingResult>.Fail(
                    "Xung đột yêu cầu: Mã request_id đã được sử dụng để điều phối lượt khám khác.");
            }
        }

        // Prevent a second follow-up order from being claimed by the same new visit.
        using (var alreadyCmd = CreateCommand(connection, tx))
        {
            alreadyCmd.CommandText = """
                SELECT follow_up_id, source_visit_id, patient_id, order_type, status,
                       routed_visit_id, created_at, routed_at, completed_at, request_id
                FROM follow_up_orders
                WHERE routed_visit_id = $visitId
                LIMIT 1;
                """;
            alreadyCmd.Parameters.AddWithValue("$visitId", newVisitId);
            using var r = alreadyCmd.ExecuteReader();
            if (r.Read())
            {
                return ClinicalResult<FollowUpRoutingResult>.Fail(
                    $"Lượt khám #{newVisitId} đã nhận một chỉ định tái khám trước đó.");
            }
        }

        var visit = visitAdapter.GetVisit(connection, tx, newVisitId);
        if (visit == null)
            return ClinicalResult<FollowUpRoutingResult>.Fail($"Không tìm thấy lượt khám #{newVisitId}.");

        if (visit.PatientId != patientId)
            return ClinicalResult<FollowUpRoutingResult>.Fail(
                $"Lượt khám #{newVisitId} không thuộc bệnh nhân #{patientId}.");

        var pending = PeekPendingFollowUpOrder(connection, tx, patientId);
        if (pending == null)
        {
            return ClinicalResult<FollowUpRoutingResult>.Ok(
                new FollowUpRoutingResult(false, null, null, ClinicalStates.Waiting1));
        }

        // Cannot claim an order from the very same visit.
        if (pending.SourceVisitId == newVisitId)
        {
            return ClinicalResult<FollowUpRoutingResult>.Ok(
                new FollowUpRoutingResult(false, null, null, ClinicalStates.Waiting1));
        }

        string ts = FormatUtc(routedAt ?? DateTimeOffset.UtcNow);
        using (var claimCmd = CreateCommand(connection, tx))
        {
            claimCmd.CommandText = """
                UPDATE follow_up_orders
                SET status = 'Routed', routed_visit_id = $newVisitId, routed_at = $routedAt, request_id = $reqId
                WHERE follow_up_id = $followUpId AND status = 'Pending' AND routed_visit_id IS NULL;
                """;
            claimCmd.Parameters.AddWithValue("$newVisitId", newVisitId);
            claimCmd.Parameters.AddWithValue("$routedAt", ts);
            claimCmd.Parameters.AddWithValue("$reqId", reqIdStr);
            claimCmd.Parameters.AddWithValue("$followUpId", pending.FollowUpId);
            if (claimCmd.ExecuteNonQuery() != 1)
                return ClinicalResult<FollowUpRoutingResult>.Fail("Chỉ định tái khám đã được điều phối cho một lượt khám khác.");
        }

        long orderId;
        using (var insOrder = CreateCommand(connection, tx))
        {
            insOrder.CommandText = """
                INSERT INTO clinical_orders(
                    visit_id, patient_id, room_type, status, source, source_follow_up_id,
                    returned_to_p1, created_at, completed_at, request_id
                )
                VALUES($visitId, $patientId, $roomType, 'Pending', 'FollowUp', $fuId, 0, $createdAt, NULL, $reqId);
                SELECT last_insert_rowid();
                """;
            insOrder.Parameters.AddWithValue("$visitId", newVisitId);
            insOrder.Parameters.AddWithValue("$patientId", patientId);
            insOrder.Parameters.AddWithValue("$roomType", pending.OrderType.ToStorageValue());
            insOrder.Parameters.AddWithValue("$fuId", pending.FollowUpId);
            insOrder.Parameters.AddWithValue("$createdAt", ts);
            insOrder.Parameters.AddWithValue("$reqId", $"fu-route:{pending.FollowUpId}:{newVisitId}");
            orderId = (long)insOrder.ExecuteScalar()!;
        }

        string targetState = pending.OrderType.ToWaitingState();
        visitAdapter.UpdateState(connection, tx, newVisitId, targetState);

        var updatedFu = pending with
        {
            Status = "Routed",
            RoutedVisitId = newVisitId,
            RoutedAt = ts,
            RequestId = reqIdStr
        };
        var clinicalOrder = new ClinicalOrderRecord(
            orderId, newVisitId, patientId, pending.OrderType, "Pending", "FollowUp",
            pending.FollowUpId, false, ts, null, $"fu-route:{pending.FollowUpId}:{newVisitId}");

        return ClinicalResult<FollowUpRoutingResult>.Ok(
            new FollowUpRoutingResult(true, updatedFu, clinicalOrder, targetState));
    }

    public IReadOnlyList<PharmacyQueueItem> GetPharmacyQueue(
        SqliteConnection connection,
        SqliteTransaction? tx = null,
        bool includeDispensed = false)
    {
        var m = visitAdapter.ResolveMapping(connection, tx);
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"""
            SELECT pr.visit_id, v.{m.TicketNumberColumn}, pr.patient_id, v.{m.PatientNameColumn},
                   v.{m.AppointmentColumn}, pr.prescription_id, pr.status, rx.medications,
                   rx.follow_up_date, pr.enqueued_at, pr.ready_at, pr.called_at, pr.dispensed_at
            FROM pharmacy_records pr
            INNER JOIN prescriptions rx ON rx.id = pr.prescription_id
            INNER JOIN {m.TableName} v ON v.{m.VisitIdColumn} = pr.visit_id
            WHERE ($includeDispensed = 1 OR pr.status <> 'Dispensed')
            ORDER BY pr.enqueued_at ASC, pr.visit_id ASC;
            """;
        cmd.Parameters.AddWithValue("$includeDispensed", includeDispensed ? 1 : 0);

        List<(long VisitId, long TicketNumber, long PatientId, string PatientName, bool Appointment,
              long RxId, string Status, string MedsJson, string? FollowUpDate,
              string EnqueuedAt, string? ReadyAt, string? CalledAt, string? DispensedAt)> rows = [];

        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                rows.Add((
                    r.GetInt64(0), r.GetInt64(1), r.GetInt64(2),
                    r.IsDBNull(3) ? string.Empty : r.GetString(3),
                    !r.IsDBNull(4) && r.GetInt64(4) != 0,
                    r.GetInt64(5), r.GetString(6), r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.GetString(9),
                    r.IsDBNull(10) ? null : r.GetString(10),
                    r.IsDBNull(11) ? null : r.GetString(11),
                    r.IsDBNull(12) ? null : r.GetString(12)));
            }
        }

        // Load next-visit order badges per source visit.
        var badges = new Dictionary<long, string>();
        if (rows.Count > 0)
        {
            using var fuCmd = CreateCommand(connection, tx);
            fuCmd.CommandText = "SELECT source_visit_id, order_type FROM follow_up_orders ORDER BY follow_up_id ASC;";
            using var fr = fuCmd.ExecuteReader();
            var map = new Dictionary<long, List<string>>();
            while (fr.Read())
            {
                long sv = fr.GetInt64(0);
                string ot = fr.GetString(1);
                if (!map.TryGetValue(sv, out var list))
                {
                    list = [];
                    map[sv] = list;
                }
                list.Add(ot == "Hearing" ? "Thính lực" : "Nội soi");
            }
            foreach (var kv in map)
                badges[kv.Key] = string.Join(", ", kv.Value);
        }

        return rows.Select(row =>
        {
            var meds = DeserializeMedications(row.MedsJson);
            string medSummary = string.Join("; ", meds.Select(x => $"{x.Name} x{x.Quantity}"));
            return new PharmacyQueueItem(
                VisitId: row.VisitId,
                TicketNumber: row.TicketNumber,
                PatientId: row.PatientId,
                PatientName: row.PatientName,
                Appointment: row.Appointment,
                PrescriptionId: row.RxId,
                Status: row.Status,
                StatusLabel: ClinicalStates.GetVietnameseLabel(row.Status),
                MedicationSummary: medSummary,
                FollowUpDate: row.FollowUpDate,
                NextVisitOrdersBadge: badges.TryGetValue(row.VisitId, out var b) ? b : string.Empty,
                EnqueuedAt: row.EnqueuedAt,
                ReadyAt: row.ReadyAt,
                CalledAt: row.CalledAt,
                DispensedAt: row.DispensedAt);
        }).ToList();
    }

    public ClinicalResult<PharmacyRecord> MarkPharmacyReady(
        SqliteConnection connection,
        SqliteTransaction tx,
        long visitId,
        Guid requestId,
        DateTimeOffset? now = null)
    {
        if (requestId == Guid.Empty)
            return ClinicalResult<PharmacyRecord>.Fail("Thiếu mã yêu cầu (request_id) khi đánh dấu sẵn sàng phát thuốc.");

        string reqIdStr = requestId.ToString("D");
        var replay = GetPharmacyByColumnRequestId(connection, tx, "ready_request_id", reqIdStr);
        if (replay != null)
        {
            if (replay.VisitId == visitId)
                return ClinicalResult<PharmacyRecord>.Ok(replay, isIdempotentReplay: true);
            return ClinicalResult<PharmacyRecord>.Fail("Xung đột yêu cầu: Mã request_id đã được dùng cho lượt khám khác.");
        }

        var visit = visitAdapter.GetVisit(connection, tx, visitId);
        if (visit == null)
            return ClinicalResult<PharmacyRecord>.Fail($"Không tìm thấy lượt khám #{visitId}.");

        var rx = GetPrescriptionByVisitId(connection, tx, visitId);
        if (rx == null)
            return ClinicalResult<PharmacyRecord>.Fail("Từ chối chuẩn bị thuốc: Lượt khám chưa có toa thuốc từ bác sĩ Phòng 1.");

        var pr = GetPharmacyRecordByVisit(connection, tx, visitId);
        if (pr == null)
            return ClinicalResult<PharmacyRecord>.Fail("Từ chối chuẩn bị thuốc: Lượt khám chưa được chuyển vào hàng đợi quầy thuốc.");

        if (!string.Equals(pr.Status, ClinicalStates.WaitingPharmacy, StringComparison.Ordinal) ||
            !string.Equals(visit.State, ClinicalStates.WaitingPharmacy, StringComparison.Ordinal))
        {
            return ClinicalResult<PharmacyRecord>.Fail(
                $"Chuyển trạng thái không hợp lệ: Chỉ lượt khám đang 'Chờ soạn thuốc' mới có thể chuyển sang 'Mời đến lấy thuốc'. Hiện tại: {ClinicalStates.GetVietnameseLabel(pr.Status)}.");
        }

        string ts = FormatUtc(now ?? DateTimeOffset.UtcNow);
        using (var upd = CreateCommand(connection, tx))
        {
            upd.CommandText = """
                UPDATE pharmacy_records
                SET status = $next, ready_at = $ts, ready_request_id = $reqId
                WHERE visit_id = $visitId AND status = $expected;
                """;
            upd.Parameters.AddWithValue("$next", ClinicalStates.Ready);
            upd.Parameters.AddWithValue("$ts", ts);
            upd.Parameters.AddWithValue("$reqId", reqIdStr);
            upd.Parameters.AddWithValue("$visitId", visitId);
            upd.Parameters.AddWithValue("$expected", ClinicalStates.WaitingPharmacy);
            if (upd.ExecuteNonQuery() != 1)
                return ClinicalResult<PharmacyRecord>.Fail("Không thể cập nhật trạng thái sẵn sàng do dữ liệu đã thay đổi.");
        }

        visitAdapter.UpdateState(connection, tx, visitId, ClinicalStates.Ready);
        return ClinicalResult<PharmacyRecord>.Ok(GetPharmacyRecordByVisit(connection, tx, visitId)!);
    }

    public ClinicalResult<PharmacyRecord> CallPharmacy(
        SqliteConnection connection,
        SqliteTransaction tx,
        long visitId,
        Guid requestId,
        DateTimeOffset? now = null)
    {
        if (requestId == Guid.Empty)
            return ClinicalResult<PharmacyRecord>.Fail("Thiếu mã yêu cầu (request_id) khi gọi bệnh nhân nhận thuốc.");

        string reqIdStr = requestId.ToString("D");
        var replay = GetPharmacyByColumnRequestId(connection, tx, "called_request_id", reqIdStr);
        if (replay != null)
        {
            if (replay.VisitId == visitId)
                return ClinicalResult<PharmacyRecord>.Ok(replay, isIdempotentReplay: true);
            return ClinicalResult<PharmacyRecord>.Fail("Xung đột yêu cầu: Mã request_id đã được dùng cho lượt khám khác.");
        }

        var visit = visitAdapter.GetVisit(connection, tx, visitId);
        if (visit == null)
            return ClinicalResult<PharmacyRecord>.Fail($"Không tìm thấy lượt khám #{visitId}.");

        var rx = GetPrescriptionByVisitId(connection, tx, visitId);
        if (rx == null)
            return ClinicalResult<PharmacyRecord>.Fail("Từ chối gọi nhận thuốc: Lượt khám chưa có toa thuốc từ bác sĩ Phòng 1.");

        var pr = GetPharmacyRecordByVisit(connection, tx, visitId);
        if (pr == null)
            return ClinicalResult<PharmacyRecord>.Fail("Từ chối gọi nhận thuốc: Lượt khám chưa có hồ sơ tại quầy thuốc.");

        if (!string.Equals(pr.Status, ClinicalStates.Ready, StringComparison.Ordinal) ||
            !string.Equals(visit.State, ClinicalStates.Ready, StringComparison.Ordinal))
        {
            return ClinicalResult<PharmacyRecord>.Fail(
                $"Chuyển trạng thái không hợp lệ: Bệnh nhân phải ở trạng thái 'Mời đến lấy thuốc' (Ready) mới có thể gọi nhận thuốc. Hiện tại: {ClinicalStates.GetVietnameseLabel(pr.Status)}.");
        }

        string ts = FormatUtc(now ?? DateTimeOffset.UtcNow);
        using (var upd = CreateCommand(connection, tx))
        {
            upd.CommandText = """
                UPDATE pharmacy_records
                SET status = $next, called_at = $ts, called_request_id = $reqId
                WHERE visit_id = $visitId AND status = $expected;
                """;
            upd.Parameters.AddWithValue("$next", ClinicalStates.CalledPharmacy);
            upd.Parameters.AddWithValue("$ts", ts);
            upd.Parameters.AddWithValue("$reqId", reqIdStr);
            upd.Parameters.AddWithValue("$visitId", visitId);
            upd.Parameters.AddWithValue("$expected", ClinicalStates.Ready);
            if (upd.ExecuteNonQuery() != 1)
                return ClinicalResult<PharmacyRecord>.Fail("Không thể gọi nhận thuốc do dữ liệu đã thay đổi.");
        }

        visitAdapter.UpdateState(connection, tx, visitId, ClinicalStates.CalledPharmacy);
        return ClinicalResult<PharmacyRecord>.Ok(GetPharmacyRecordByVisit(connection, tx, visitId)!);
    }

    public ClinicalResult<PharmacyRecord> CallNextPharmacy(
        SqliteConnection connection,
        SqliteTransaction tx,
        Guid requestId,
        DateTimeOffset? now = null)
    {
        if (requestId == Guid.Empty)
            return ClinicalResult<PharmacyRecord>.Fail("Thiếu mã yêu cầu (request_id) khi gọi số quầy thuốc.");

        string reqIdStr = requestId.ToString("D");
        var replay = GetPharmacyByColumnRequestId(connection, tx, "called_request_id", reqIdStr);
        if (replay != null)
            return ClinicalResult<PharmacyRecord>.Ok(replay, isIdempotentReplay: true);

        long? nextVisitId = null;
        using (var cmd = CreateCommand(connection, tx))
        {
            cmd.CommandText = """
                SELECT visit_id FROM pharmacy_records
                WHERE status = $ready
                ORDER BY enqueued_at ASC, visit_id ASC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$ready", ClinicalStates.Ready);
            var scalar = cmd.ExecuteScalar();
            if (scalar is long v) nextVisitId = v;
        }

        if (nextVisitId == null)
            return ClinicalResult<PharmacyRecord>.Fail("Hiện không có bệnh nhân nào ở trạng thái 'Mời đến lấy thuốc'.");

        return CallPharmacy(connection, tx, nextVisitId.Value, requestId, now);
    }

    public ClinicalResult<PharmacyRecord> DispensePharmacy(
        SqliteConnection connection,
        SqliteTransaction tx,
        long visitId,
        Guid requestId,
        DateTimeOffset? now = null)
    {
        if (requestId == Guid.Empty)
            return ClinicalResult<PharmacyRecord>.Fail("Thiếu mã yêu cầu (request_id) khi xác nhận phát thuốc.");

        string reqIdStr = requestId.ToString("D");
        var replay = GetPharmacyByColumnRequestId(connection, tx, "request_id", reqIdStr);
        if (replay != null)
        {
            if (replay.VisitId == visitId)
                return ClinicalResult<PharmacyRecord>.Ok(replay, isIdempotentReplay: true);
            return ClinicalResult<PharmacyRecord>.Fail("Xung đột yêu cầu: Mã request_id phát thuốc đã được dùng cho lượt khám khác.");
        }

        var visit = visitAdapter.GetVisit(connection, tx, visitId);
        if (visit == null)
            return ClinicalResult<PharmacyRecord>.Fail($"Không tìm thấy lượt khám #{visitId}.");

        var rx = GetPrescriptionByVisitId(connection, tx, visitId);
        if (rx == null)
            return ClinicalResult<PharmacyRecord>.Fail("Từ chối phát thuốc: Lượt khám chưa có toa thuốc từ bác sĩ Phòng 1.");

        var pr = GetPharmacyRecordByVisit(connection, tx, visitId);
        if (pr == null)
            return ClinicalResult<PharmacyRecord>.Fail("Từ chối phát thuốc: Lượt khám chưa được đưa vào hàng đợi quầy thuốc.");

        if (string.Equals(pr.Status, ClinicalStates.Dispensed, StringComparison.Ordinal) ||
            string.Equals(visit.State, ClinicalStates.Dispensed, StringComparison.Ordinal))
        {
            return ClinicalResult<PharmacyRecord>.Fail(
                "Từ chối phát thuốc: Lượt khám này đã được phát thuốc và xuất viện trước đó.");
        }

        if (!string.Equals(pr.Status, ClinicalStates.CalledPharmacy, StringComparison.Ordinal) ||
            !string.Equals(visit.State, ClinicalStates.CalledPharmacy, StringComparison.Ordinal))
        {
            return ClinicalResult<PharmacyRecord>.Fail(
                $"Chuyển trạng thái không hợp lệ: Chỉ lượt khám đang 'Đang gọi nhận thuốc' (CalledPharmacy) mới được xác nhận đã phát thuốc. Hiện tại: {ClinicalStates.GetVietnameseLabel(pr.Status)}.");
        }

        string ts = FormatUtc(now ?? DateTimeOffset.UtcNow);
        using (var upd = CreateCommand(connection, tx))
        {
            upd.CommandText = """
                UPDATE pharmacy_records
                SET status = $next, dispensed_at = $ts, request_id = $reqId
                WHERE visit_id = $visitId AND status = $expected;
                """;
            upd.Parameters.AddWithValue("$next", ClinicalStates.Dispensed);
            upd.Parameters.AddWithValue("$ts", ts);
            upd.Parameters.AddWithValue("$reqId", reqIdStr);
            upd.Parameters.AddWithValue("$visitId", visitId);
            upd.Parameters.AddWithValue("$expected", ClinicalStates.CalledPharmacy);
            if (upd.ExecuteNonQuery() != 1)
                return ClinicalResult<PharmacyRecord>.Fail("Không thể xác nhận phát thuốc do dữ liệu đã thay đổi.");
        }

        visitAdapter.UpdateState(connection, tx, visitId, ClinicalStates.Dispensed);
        return ClinicalResult<PharmacyRecord>.Ok(GetPharmacyRecordByVisit(connection, tx, visitId)!);
    }

    public ClinicalReconciliationReport GetReconciliationReport(
        SqliteConnection connection,
        SqliteTransaction? tx = null)
    {
        var m = visitAdapter.ResolveMapping(connection, tx);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        long invalidStateVisits = 0;
        long total = 0;
        long discharged = 0;

        using (var cmd = CreateCommand(connection, tx))
        {
            cmd.CommandText = $"SELECT {m.StateColumn}, COUNT(*) FROM {m.TableName} GROUP BY {m.StateColumn} ORDER BY {m.StateColumn};";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string state = r.IsDBNull(0) ? string.Empty : r.GetString(0);
                long cnt = r.GetInt64(1);
                counts[state] = cnt;
                total += cnt;
                if (!ClinicalStates.IsValid(state)) invalidStateVisits += cnt;
                if (string.Equals(state, ClinicalStates.Dispensed, StringComparison.Ordinal)) discharged += cnt;
            }
        }

        long Scalar(string sql)
        {
            using var c = CreateCommand(connection, tx);
            c.CommandText = sql;
            return (long)c.ExecuteScalar()!;
        }

        long orphanOrders = Scalar($"""
            SELECT COUNT(*) FROM clinical_orders o
            LEFT JOIN {m.TableName} v ON v.{m.VisitIdColumn} = o.visit_id
            WHERE v.{m.VisitIdColumn} IS NULL;
            """);

        long orphanAudiograms = Scalar($"""
            SELECT COUNT(*) FROM audiograms a
            LEFT JOIN clinical_orders o ON o.order_id = a.order_id
            LEFT JOIN {m.TableName} v ON v.{m.VisitIdColumn} = a.visit_id
            WHERE o.order_id IS NULL OR v.{m.VisitIdColumn} IS NULL;
            """);

        long orphanEndoscopies = Scalar($"""
            SELECT COUNT(*) FROM endoscopies e
            LEFT JOIN clinical_orders o ON o.order_id = e.order_id
            LEFT JOIN {m.TableName} v ON v.{m.VisitIdColumn} = e.visit_id
            WHERE o.order_id IS NULL OR v.{m.VisitIdColumn} IS NULL;
            """);

        long orphanRx = Scalar($"""
            SELECT COUNT(*) FROM prescriptions rx
            LEFT JOIN {m.TableName} v ON v.{m.VisitIdColumn} = rx.visit_id
            WHERE v.{m.VisitIdColumn} IS NULL;
            """);

        long orphanFollowUps = Scalar($"""
            SELECT COUNT(*) FROM follow_up_orders f
            LEFT JOIN {m.TableName} sv ON sv.{m.VisitIdColumn} = f.source_visit_id
            LEFT JOIN {m.TableName} rv ON rv.{m.VisitIdColumn} = f.routed_visit_id
            WHERE sv.{m.VisitIdColumn} IS NULL
               OR (f.routed_visit_id IS NOT NULL AND rv.{m.VisitIdColumn} IS NULL);
            """);

        long orphanPharmacy = Scalar($"""
            SELECT COUNT(*) FROM pharmacy_records pr
            LEFT JOIN {m.TableName} v ON v.{m.VisitIdColumn} = pr.visit_id
            LEFT JOIN prescriptions rx ON rx.id = pr.prescription_id
            WHERE v.{m.VisitIdColumn} IS NULL OR rx.id IS NULL;
            """);

        long deadEndVisits = Scalar($"""
            SELECT COUNT(*) FROM {m.TableName} v
            WHERE (v.{m.StateColumn} IN ('Waiting2','In2')
                   AND NOT EXISTS (SELECT 1 FROM clinical_orders o WHERE o.visit_id = v.{m.VisitIdColumn} AND o.room_type = 'Hearing' AND o.status IN ('Pending','InProgress')))
               OR (v.{m.StateColumn} IN ('Waiting3','In3')
                   AND NOT EXISTS (SELECT 1 FROM clinical_orders o WHERE o.visit_id = v.{m.VisitIdColumn} AND o.room_type = 'Endoscopy' AND o.status IN ('Pending','InProgress')))
               OR (v.{m.StateColumn} IN ('WaitingPharmacy','Ready','CalledPharmacy','Dispensed')
                   AND NOT EXISTS (SELECT 1 FROM pharmacy_records pr WHERE pr.visit_id = v.{m.VisitIdColumn}));
            """);

        long mismatchedPharmacy = Scalar($"""
            SELECT COUNT(*) FROM pharmacy_records pr
            INNER JOIN {m.TableName} v ON v.{m.VisitIdColumn} = pr.visit_id
            WHERE pr.status <> v.{m.StateColumn};
            """);

        long active = total - discharged;
        bool healthy =
            orphanOrders == 0 &&
            orphanAudiograms == 0 &&
            orphanEndoscopies == 0 &&
            orphanRx == 0 &&
            orphanFollowUps == 0 &&
            orphanPharmacy == 0 &&
            deadEndVisits == 0 &&
            mismatchedPharmacy == 0 &&
            invalidStateVisits == 0;

        return new ClinicalReconciliationReport(
            VisitCountsByState: counts,
            TotalVisits: total,
            ActiveQueueCount: active,
            DischargedCount: discharged,
            OrphanClinicalOrders: orphanOrders,
            OrphanAudiograms: orphanAudiograms,
            OrphanEndoscopies: orphanEndoscopies,
            OrphanPrescriptions: orphanRx,
            OrphanFollowUpOrders: orphanFollowUps,
            OrphanPharmacyRecords: orphanPharmacy,
            DeadEndVisits: deadEndVisits,
            MismatchedPharmacyStates: mismatchedPharmacy,
            InvalidStateVisits: invalidStateVisits,
            IsHealthy: healthy);
    }

    sealed record VerifiedAttachment(string AttachmentId, string SanitizedFileName, long ByteSize, string Sha256Lower);

    ClinicalResult<VerifiedAttachment> VerifyAttachment(
        string? attachmentId,
        VisitSnapshot visit,
        ClinicalOrderType expectedType,
        string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(attachmentId))
            return ClinicalResult<VerifiedAttachment>.Fail("Thiếu tệp đính kèm: Vui lòng tải lên hình ảnh đã hoàn tất trước khi lưu.");

        string cleanId = attachmentId.Trim();
        var meta = attachmentVerifier.Resolve(cleanId);
        if (meta == null)
            return ClinicalResult<VerifiedAttachment>.Fail($"Không tìm thấy tệp đính kèm '{cleanId}' hoặc tải lên chưa được đăng ký.");

        if (!meta.IsCompleted)
            return ClinicalResult<VerifiedAttachment>.Fail("Tệp đính kèm chưa hoàn tất quá trình tải lên (incomplete upload).");

        if (meta.ByteSize <= 0)
            return ClinicalResult<VerifiedAttachment>.Fail("Tệp đính kèm rỗng (0 byte), không hợp lệ.");

        if (meta.ByteSize > MaxAttachmentBytes)
            return ClinicalResult<VerifiedAttachment>.Fail(
                $"Tệp đính kèm vượt quá giới hạn cho phép ({MaxAttachmentBytes / (1024 * 1024)} MB).");

        if (string.IsNullOrWhiteSpace(meta.OriginalFileName) || HasPathTraversal(meta.OriginalFileName))
            return ClinicalResult<VerifiedAttachment>.Fail(
                "Tên tệp không an toàn (phát hiện ký tự đường dẫn / path traversal).");

        string sanitizedName = Path.GetFileName(meta.OriginalFileName).Trim();
        if (string.IsNullOrWhiteSpace(sanitizedName))
            return ClinicalResult<VerifiedAttachment>.Fail("Tên tệp gốc không hợp lệ.");

        if (!IsValidSha256Hex(meta.Sha256))
            return ClinicalResult<VerifiedAttachment>.Fail("Mã băm SHA-256 của tệp đính kèm không hợp lệ.");

        string metaSha = meta.Sha256.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
            !string.Equals(metaSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return ClinicalResult<VerifiedAttachment>.Fail("Xác thực tệp thất bại: Mã SHA-256 không khớp với yêu cầu.");
        }

        if (meta.PatientId.HasValue && meta.PatientId.Value != visit.PatientId)
            return ClinicalResult<VerifiedAttachment>.Fail(
                "Từ chối liên kết tệp: Tệp đính kèm thuộc về bệnh nhân khác.");

        if (meta.VisitId.HasValue && meta.VisitId.Value != visit.VisitId)
            return ClinicalResult<VerifiedAttachment>.Fail(
                "Từ chối liên kết tệp: Tệp đính kèm thuộc về lượt khám khác.");

        if (!string.IsNullOrWhiteSpace(meta.TestType) &&
            !string.Equals(meta.TestType.Trim(), expectedType.ToStorageValue(), StringComparison.OrdinalIgnoreCase))
        {
            return ClinicalResult<VerifiedAttachment>.Fail(
                $"Từ chối liên kết tệp: Tệp đính kèm không đúng loại xét nghiệm ({expectedType.ToVietnameseLabel()}).");
        }

        if (!string.IsNullOrWhiteSpace(meta.StoredPath))
        {
            if (!File.Exists(meta.StoredPath))
                return ClinicalResult<VerifiedAttachment>.Fail("Không tìm thấy tệp đã lưu trên máy chủ.");

            var info = new FileInfo(meta.StoredPath);
            if (info.Length != meta.ByteSize)
                return ClinicalResult<VerifiedAttachment>.Fail("Kích thước tệp thực tế trên đĩa không khớp siêu dữ liệu tải lên.");

            using var fs = new FileStream(meta.StoredPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            string actualSha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            if (!string.Equals(actualSha, metaSha, StringComparison.OrdinalIgnoreCase))
                return ClinicalResult<VerifiedAttachment>.Fail("Xác thực SHA-256 thất bại: Nội dung tệp trên đĩa bị sai lệch hoặc hỏng.");
        }

        return ClinicalResult<VerifiedAttachment>.Ok(
            new VerifiedAttachment(cleanId, sanitizedName, meta.ByteSize, metaSha));
    }

    static bool HasPathTraversal(string fileName) =>
        fileName.Contains("..", StringComparison.Ordinal) ||
        fileName.Contains('/') ||
        fileName.Contains('\\') ||
        fileName.Contains(':') ||
        Path.IsPathRooted(fileName) ||
        fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0;

    static bool IsValidSha256Hex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string trimmed = hex.Trim();
        if (trimmed.Length != 64) return false;
        foreach (char c in trimmed)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    static string? NormalizeIsoDate(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        return DateOnly.TryParseExact(
            input.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var d)
            ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
    }

    static string FormatUtc(DateTimeOffset dt) =>
        dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    static List<MedicationItem> DeserializeMedications(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<MedicationItem>>(json, JsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    ClinicalOrderRecord? GetOrderByRequestId(SqliteConnection connection, SqliteTransaction? tx, string reqId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT order_id, visit_id, patient_id, room_type, status, source,
                   source_follow_up_id, returned_to_p1, created_at, completed_at, request_id
            FROM clinical_orders WHERE request_id = $reqId LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$reqId", reqId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadOrder(r) : null;
    }

    ClinicalOrderRecord? GetOrderByVisitAndRoom(
        SqliteConnection connection,
        SqliteTransaction? tx,
        long visitId,
        ClinicalOrderType roomType)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT order_id, visit_id, patient_id, room_type, status, source,
                   source_follow_up_id, returned_to_p1, created_at, completed_at, request_id
            FROM clinical_orders
            WHERE visit_id = $visitId AND room_type = $roomType
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$visitId", visitId);
        cmd.Parameters.AddWithValue("$roomType", roomType.ToStorageValue());
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadOrder(r) : null;
    }

    ClinicalOrderRecord? GetOpenOrderForVisit(SqliteConnection connection, SqliteTransaction? tx, long visitId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT order_id, visit_id, patient_id, room_type, status, source,
                   source_follow_up_id, returned_to_p1, created_at, completed_at, request_id
            FROM clinical_orders
            WHERE visit_id = $visitId AND status IN ('Pending','InProgress')
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$visitId", visitId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadOrder(r) : null;
    }

    RoomQueueItem? GetRoomQueueItemByCallRequestId(
        SqliteConnection connection,
        SqliteTransaction? tx,
        ClinicalOrderType roomType,
        string callRequestId)
    {
        var m = visitAdapter.ResolveMapping(connection, tx);
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"""
            SELECT o.order_id, o.visit_id, v.{m.TicketNumberColumn}, o.patient_id,
                   v.{m.PatientNameColumn}, v.{m.AppointmentColumn}, o.room_type,
                   o.status, v.{m.StateColumn}, o.source, o.source_follow_up_id, o.created_at
            FROM clinical_orders o
            INNER JOIN {m.TableName} v ON v.{m.VisitIdColumn} = o.visit_id
            WHERE o.room_type = $roomType AND o.call_request_id = $reqId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$roomType", roomType.ToStorageValue());
        cmd.Parameters.AddWithValue("$reqId", callRequestId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRoomQueueItem(r) : null;
    }

    RoomQueueItem? GetRoomQueueItemByOrderId(SqliteConnection connection, SqliteTransaction? tx, long orderId)
    {
        var m = visitAdapter.ResolveMapping(connection, tx);
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"""
            SELECT o.order_id, o.visit_id, v.{m.TicketNumberColumn}, o.patient_id,
                   v.{m.PatientNameColumn}, v.{m.AppointmentColumn}, o.room_type,
                   o.status, v.{m.StateColumn}, o.source, o.source_follow_up_id, o.created_at
            FROM clinical_orders o
            INNER JOIN {m.TableName} v ON v.{m.VisitIdColumn} = o.visit_id
            WHERE o.order_id = $orderId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$orderId", orderId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRoomQueueItem(r) : null;
    }

    AudiogramRecord? GetAudiogramByRequestId(SqliteConnection connection, SqliteTransaction? tx, string reqId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT id, visit_id, patient_id, order_id, attachment_id, original_file_name,
                   file_size, sha256, summary, performed_at, request_id
            FROM audiograms WHERE request_id = $reqId LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$reqId", reqId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadAudiogram(r) : null;
    }

    EndoscopyRecord? GetEndoscopyByRequestId(SqliteConnection connection, SqliteTransaction? tx, string reqId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT id, visit_id, patient_id, order_id, attachment_id, original_file_name,
                   file_size, sha256, description, performed_at, request_id
            FROM endoscopies WHERE request_id = $reqId LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$reqId", reqId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadEndoscopy(r) : null;
    }

    PrescriptionRecord? GetPrescriptionByRequestId(SqliteConnection connection, SqliteTransaction? tx, string reqId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT id, visit_id, patient_id, diagnosis_notes, medications, follow_up_date, created_at, request_id
            FROM prescriptions WHERE request_id = $reqId LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$reqId", reqId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPrescription(r) : null;
    }

    PrescriptionRecord? GetPrescriptionByVisitId(SqliteConnection connection, SqliteTransaction? tx, long visitId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT id, visit_id, patient_id, diagnosis_notes, medications, follow_up_date, created_at, request_id
            FROM prescriptions WHERE visit_id = $visitId LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$visitId", visitId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPrescription(r) : null;
    }

    List<FollowUpOrderRecord> GetFollowUpOrdersByPatient(SqliteConnection connection, SqliteTransaction? tx, long patientId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT follow_up_id, source_visit_id, patient_id, order_type, status,
                   routed_visit_id, created_at, routed_at, completed_at, request_id
            FROM follow_up_orders
            WHERE patient_id = $patientId
            ORDER BY follow_up_id ASC;
            """;
        cmd.Parameters.AddWithValue("$patientId", patientId);
        using var r = cmd.ExecuteReader();
        List<FollowUpOrderRecord> list = [];
        while (r.Read()) list.Add(ReadFollowUpOrder(r));
        return list;
    }

    List<FollowUpOrderRecord> GetFollowUpOrdersBySourceVisit(SqliteConnection connection, SqliteTransaction? tx, long sourceVisitId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT follow_up_id, source_visit_id, patient_id, order_type, status,
                   routed_visit_id, created_at, routed_at, completed_at, request_id
            FROM follow_up_orders
            WHERE source_visit_id = $sourceVisitId
            ORDER BY follow_up_id ASC;
            """;
        cmd.Parameters.AddWithValue("$sourceVisitId", sourceVisitId);
        using var r = cmd.ExecuteReader();
        List<FollowUpOrderRecord> list = [];
        while (r.Read()) list.Add(ReadFollowUpOrder(r));
        return list;
    }

    PharmacyRecord? GetPharmacyRecordByVisit(SqliteConnection connection, SqliteTransaction? tx, long visitId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = """
            SELECT visit_id, patient_id, prescription_id, status,
                   enqueued_at, ready_at, called_at, dispensed_at, request_id
            FROM pharmacy_records WHERE visit_id = $visitId LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$visitId", visitId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPharmacyRecord(r) : null;
    }

    PharmacyRecord? GetPharmacyByColumnRequestId(
        SqliteConnection connection,
        SqliteTransaction? tx,
        string columnName,
        string reqId)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"""
            SELECT visit_id, patient_id, prescription_id, status,
                   enqueued_at, ready_at, called_at, dispensed_at, request_id
            FROM pharmacy_records WHERE {columnName} = $reqId LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$reqId", reqId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPharmacyRecord(r) : null;
    }

    static ClinicalOrderRecord ReadOrder(SqliteDataReader r)
    {
        ClinicalOrderTypeExtensions.TryParse(r.GetString(3), out var rt);
        return new ClinicalOrderRecord(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), rt,
            r.GetString(4), r.GetString(5),
            r.IsDBNull(6) ? null : r.GetInt64(6),
            r.GetInt64(7) != 0,
            r.GetString(8),
            r.IsDBNull(9) ? null : r.GetString(9),
            r.IsDBNull(10) ? null : r.GetString(10));
    }

    static RoomQueueItem ReadRoomQueueItem(SqliteDataReader r)
    {
        ClinicalOrderTypeExtensions.TryParse(r.GetString(6), out var rt);
        return new RoomQueueItem(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
            r.IsDBNull(4) ? string.Empty : r.GetString(4),
            !r.IsDBNull(5) && r.GetInt64(5) != 0,
            rt, r.GetString(7), r.GetString(8), r.GetString(9),
            r.IsDBNull(10) ? null : r.GetInt64(10),
            r.GetString(11));
    }

    static AudiogramRecord ReadAudiogram(SqliteDataReader r) =>
        new(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
            r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetString(7),
            r.GetString(8), r.GetString(9), r.GetString(10));

    static EndoscopyRecord ReadEndoscopy(SqliteDataReader r) =>
        new(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
            r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetString(7),
            r.GetString(8), r.GetString(9), r.GetString(10));

    static PrescriptionRecord ReadPrescription(SqliteDataReader r) =>
        new(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3),
            DeserializeMedications(r.GetString(4)),
            r.IsDBNull(5) ? null : r.GetString(5),
            r.GetString(6), r.GetString(7));

    static FollowUpOrderRecord ReadFollowUpOrder(SqliteDataReader r)
    {
        ClinicalOrderTypeExtensions.TryParse(r.GetString(3), out var ot);
        return new FollowUpOrderRecord(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), ot,
            r.GetString(4),
            r.IsDBNull(5) ? null : r.GetInt64(5),
            r.GetString(6),
            r.IsDBNull(7) ? null : r.GetString(7),
            r.IsDBNull(8) ? null : r.GetString(8),
            r.IsDBNull(9) ? null : r.GetString(9));
    }

    static PharmacyRecord ReadPharmacyRecord(SqliteDataReader r)
    {
        string status = r.GetString(3);
        return new PharmacyRecord(
            r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), status,
            ClinicalStates.GetVietnameseLabel(status),
            r.GetString(4),
            r.IsDBNull(5) ? null : r.GetString(5),
            r.IsDBNull(6) ? null : r.GetString(6),
            r.IsDBNull(7) ? null : r.GetString(7),
            r.IsDBNull(8) ? null : r.GetString(8));
    }

    static HashSet<string> GetTableColumns(SqliteConnection connection, SqliteTransaction? tx, string tableName)
    {
        using var cmd = CreateCommand(connection, tx);
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var r = cmd.ExecuteReader();
        HashSet<string> cols = new(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) cols.Add(r.GetString(1));
        return cols;
    }

    static SqliteCommand CreateCommand(SqliteConnection connection, SqliteTransaction? tx)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        return cmd;
    }
}
