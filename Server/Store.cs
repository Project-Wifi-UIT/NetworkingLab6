using Clinic;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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

    public Reply Handle(Request request)
    {
        if (request.Action == "Snapshot") return new(GetSnapshot().Tickets);
        if (request.Action != "Register") return new([], Error: "Unknown action");
        var result = RegisterPatient(new(request.Id, request.Name, LegacyAppointmentFlag: request.Appointment));
        return new(result.Snapshot.Tickets, result.TicketNumber, result.Error);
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
}
