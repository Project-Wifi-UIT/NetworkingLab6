using Clinic;
using Microsoft.Data.Sqlite;
using System.Globalization;

internal partial class Store
{
    static string Normalize(string? name) =>
        string.Join(" ", (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    static object RegistrationPayload(RegisterCommand cmd) => new
    {
        action = "Register", fullName = Normalize(cmd.FullName),
        patientNumber = Optional(cmd.PatientNumber)?.ToUpperInvariant(), birthDate = Optional(cmd.BirthDate),
        scheduledAt = cmd.ScheduledAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        legacyAppointmentFlag = cmd.LegacyAppointmentFlag
    };

    static long CreatePatient(SqliteTransaction tx, string name, string? birth, string now) =>
        Number(tx, """
            INSERT INTO patients(patient_number,full_name,normalized_name,birth_date,created_at)
            SELECT printf('BN-%06d',coalesce(max(seq),0)+1),$0,$1,$2,$3 FROM sqlite_sequence WHERE name='patients'
            RETURNING patient_id
            """, name, Normalize(name), birth, now);

    static CommandExecution<VisitResult> Reject(string code, string message) =>
        new("Rejected", ErrorCode: code, Message: message);

    static CommandExecution<VisitResult> VisitOutcome(SqliteTransaction tx, long visit, bool created = false,
        bool warning = false) => Read(tx, """
            SELECT patient_number,visit_id,ticket_number,state,appointment_eligible,session_id,patient_id,
                (SELECT order_id FROM pending_orders WHERE reserved_visit_id=visit_id AND status='Reserved' LIMIT 1)
            FROM visits JOIN patients USING(patient_id) WHERE visit_id=$0
            """, r =>
            {
                var state = r.GetString(3);
                long ticket = r.GetInt64(2);
                var result = new VisitResult(r.GetString(0), visit, ticket, state, Room(state), Id(r,7), r.GetBoolean(4));
                return new CommandExecution<VisitResult>(warning ? "Warning" : "Success", result, created,
                    r.GetInt64(5), r.GetInt64(6), visit, ticket, warning ? "ACTIVE_VISIT_EXISTS" : null,
                    warning ? $"Bệnh nhân đang có lượt khám số {ticket}." : null);
            }, visit).Single();

    public StoreCommandResult<VisitResult> RegisterPatient(RegisterCommand cmd) =>
        ExecuteCommand<VisitResult>(cmd.RequestId, "Register", RegistrationPayload(cmd), (_, tx, time) =>
        {
            string now = Stamp(time);
            long patient;
            if (Optional(cmd.PatientNumber) is string pn)
            {
                var id = Read(tx, "SELECT patient_id FROM patients WHERE patient_number=$0",
                    r => r.GetInt64(0), pn.ToUpperInvariant()).SingleOrDefault();
                if (id == 0) return Reject("PATIENT_NOT_FOUND", "Không tìm thấy mã bệnh nhân.");
                patient = id;
                var active = Read(tx, "SELECT visit_id FROM visits WHERE patient_id=$0 AND state<>'Discharged'",
                    r => r.GetInt64(0), patient).SingleOrDefault();
                if (active != 0) return VisitOutcome(tx, active, warning: true);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(cmd.FullName)) return Reject("INVALID_NAME", "Thiếu họ tên bệnh nhân.");
                string? birth = Optional(cmd.BirthDate);
                if (birth != null && (!DateOnly.TryParseExact(birth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedBirth) || parsedBirth.Year < 1753 || parsedBirth > DateOnly.FromDateTime(time.LocalDateTime)))
                    return Reject("INVALID_BIRTH_DATE", "Ngày sinh phải có dạng yyyy-MM-dd.");
                patient = CreatePatient(tx, cmd.FullName.Trim(), birth, now);
            }

            bool eligible = cmd.ScheduledAt is { } scheduled
                ? (time - scheduled).Duration() <= TimeSpan.FromMinutes(15) : cmd.LegacyAppointmentFlag;
            var order = Read(tx, """
                SELECT order_id,test_room FROM pending_orders WHERE patient_id=$0 AND status='Pending'
                AND reserved_visit_id IS NULL ORDER BY order_id LIMIT 1
                """, r => (Id: r.GetInt64(0), Room: r.GetString(1)), patient).SingleOrDefault();
            string state = order.Room switch { "P2" => VisitStatus.Waiting2, "P3" => VisitStatus.Waiting3, _ => VisitStatus.Waiting1 };
            long ticket = Number(tx, "UPDATE ticket_sequence SET last_ticket_number=last_ticket_number+1 RETURNING last_ticket_number");
            long visit = Number(tx, """
                INSERT INTO visits(session_id,patient_id,ticket_number,registration_request_id,state,
                    appointment_eligible,legacy_appointment_flag,scheduled_at,registered_at)
                VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8) RETURNING visit_id
                """, ActiveSession(tx).SessionId, patient, ticket, cmd.RequestId.ToString(), state, eligible,
                cmd.LegacyAppointmentFlag, cmd.ScheduledAt is {} at ? Stamp(at) : null, now);
            if (order.Id != 0)
                Run(tx, "UPDATE pending_orders SET status='Reserved',reserved_visit_id=$0,reserved_at=$1 WHERE order_id=$2",
                    visit, now, order.Id);
            Enqueue(tx, visit, now);
            return VisitOutcome(tx, visit, created: true);
        });

    public PatientSearchItem[] SearchPatients(string query)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction(deferred: true);
            var rows = Read(tx, """
                SELECT patient_id,patient_number,full_name,birth_date,visit_id,ticket_number,
                    (SELECT test_room FROM pending_orders o WHERE o.patient_id=p.patient_id
                     AND status='Pending' AND reserved_visit_id IS NULL ORDER BY order_id LIMIT 1)
                FROM patients p LEFT JOIN (SELECT * FROM visits WHERE state<>'Discharged') USING(patient_id)
                WHERE (instr(patient_number,$0)=1 OR instr(normalized_name,$1)>0)
                ORDER BY patient_id
                """, r => new PatientSearchItem(r.GetInt64(0), r.GetString(1), r.GetString(2),
                Text(r,3), Id(r,4), Id(r,5), Text(r,6)), query.Trim().ToUpperInvariant(), Normalize(query));
            tx.Commit();
            return rows.ToArray();
        }
    }

    public StoreCommandResult<SessionInfo> StartNewSession(Guid requestId, string? label = null) =>
        ExecuteCommand<SessionInfo>(requestId, "StartNewSession", new { label = Optional(label) }, (_, tx, time) =>
        {
            if (Number(tx, "SELECT EXISTS(SELECT 1 FROM visits WHERE state<>'Discharged')") != 0)
                return new("Rejected", ErrorCode: "ACTIVE_VISITS_EXIST", Message: "Vẫn còn lượt khám chưa kết thúc.");
            Run(tx, """
                UPDATE demo_sessions SET is_active=0,ended_at=$0 WHERE is_active=1;
                INSERT INTO demo_sessions(label,is_active,started_at) VALUES($1,1,$0);
                """, Stamp(time), Optional(label) ?? "Demo Session");
            var session = ActiveSession(tx);
            return new("Success", session, SessionId: session.SessionId);
        });
}
