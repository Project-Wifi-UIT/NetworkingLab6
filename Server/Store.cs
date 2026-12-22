using Clinic;
using Microsoft.Data.Sqlite;

class Store
{
    readonly SqliteConnection db = new("Data Source=" + Path.Combine(AppContext.BaseDirectory, "clinic.db"));
    readonly object gate = new();

    public Store()
    {
        db.Open();
        using var sql = db.CreateCommand();
        sql.CommandText = """
            CREATE TABLE IF NOT EXISTS visits(
                number INTEGER PRIMARY KEY AUTOINCREMENT,
                request_id TEXT UNIQUE NOT NULL,
                name TEXT NOT NULL,
                appointment INTEGER NOT NULL,
                state TEXT NOT NULL DEFAULT 'Waiting1'
            );
            """;
        sql.ExecuteNonQuery();
    }

    public Reply Handle(Request request)
    {
        lock (gate)
        {
            long? number = null;
            using var sql = db.CreateCommand();
            if (request.Action == "Register")
            {
                if (request.Id == Guid.Empty || string.IsNullOrWhiteSpace(request.Name))
                    return new([], Error: "Missing request ID or patient name");
                sql.CommandText = """
                    INSERT INTO visits(request_id,name,appointment) VALUES($id,$name,$appt)
                    ON CONFLICT(request_id) DO NOTHING;
                    SELECT number FROM visits WHERE request_id=$id;
                    """;
                sql.Parameters.AddWithValue("$id", request.Id.ToString());
                sql.Parameters.AddWithValue("$name", request.Name.Trim());
                sql.Parameters.AddWithValue("$appt", request.Appointment);
                number = (long)sql.ExecuteScalar()!;
            }
            else if (request.Action != "Snapshot") return new([], Error: "Unknown action");
            sql.Parameters.Clear();
            sql.CommandText = "SELECT number,name,appointment,state FROM visits ORDER BY number";
            using var rows = sql.ExecuteReader();
            List<Ticket> tickets = [];
            while (rows.Read())
                tickets.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetBoolean(2), rows.GetString(3)));
            return new(Schedule.Order(tickets), number);
        }
    }
}
