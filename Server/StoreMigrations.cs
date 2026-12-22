using Clinic;
using Microsoft.Data.Sqlite;

internal partial class Store
{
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

    void Migrate()
    {
        using var tx = db.BeginTransaction(deferred: false);
        bool HasTable(string name) => Number(tx, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name=$0", name) != 0;
        if (HasTable("schema_migrations") && Number(tx, "SELECT count(*) FROM schema_migrations WHERE version=1") != 0)
        {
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
                    row.State == "Discharged" ? now : null);
                switch (row.State)
                {
                    case "Waiting1": case "Returned1": case "Waiting2": case "Waiting3":
                    case "WaitingPharmacy": case "PharmacyReady":
                        Enqueue(tx, visit, now);
                        break;
                    case "Consulting1": case "InService2": case "InService3": case "PharmacyCalled":
                        Run(tx, "INSERT INTO room_occupancy VALUES($0,$1,$2)", Room(row.State), visit, now);
                        break;
                    case "Discharged": break;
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
        tx.Commit();
    }
}
