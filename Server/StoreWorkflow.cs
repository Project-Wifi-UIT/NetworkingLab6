using Clinic;
using Microsoft.Data.Sqlite;

internal partial class Store
{
    static CommandExecution<VisitResult> InvalidTransition() =>
        Reject("INVALID_TRANSITION", "Trạng thái lượt khám hoặc phòng không phù hợp.");
    static CommandExecution<VisitResult> MissingPrescription() =>
        Reject("MISSING_PRESCRIPTION", "Chưa có đơn thuốc cho lượt khám này.");

    static bool HasPrescription(SqliteTransaction tx, long visit) =>
        Number(tx, "SELECT count(*) FROM prescriptions WHERE visit_id=$0", visit) != 0;

    static bool Serving(SqliteTransaction tx, long visit, string room, string state) =>
        Number(tx, """
            SELECT count(*) FROM visits JOIN room_occupancy USING(visit_id)
            WHERE visit_id=$0 AND room_code=$1 AND state=$2
            """, visit, room, state) == 1;

    static void Transfer(SqliteTransaction tx, long visit, string state, string now)
    {
        Run(tx, """
            DELETE FROM room_occupancy WHERE visit_id=$0;
            UPDATE visits SET state=$1 WHERE visit_id=$0;
            """, visit, state);
        Enqueue(tx, visit, now);
    }

    public StoreCommandResult<VisitResult> OrderTest(Guid requestId, long visitId, string testRoom,
        bool forNextVisit = false, string? notes = null)
    {
        string room = Optional(testRoom)?.ToUpperInvariant() ?? "";
        notes = Optional(notes);
        return ExecuteCommand<VisitResult>(requestId, "OrderTest", new { visitId, room, forNextVisit, notes }, (_, tx, time) =>
        {
            if (room is not ("P2" or "P3")) return Reject("INVALID_ROOM", "Phòng xét nghiệm không hợp lệ.");
            if (Number(tx, """
                SELECT EXISTS(SELECT 1 FROM pending_orders WHERE (source_visit_id=$0 OR reserved_visit_id=$0)
                    AND test_room=$1 AND status IN ('Pending','Reserved','Completed'))
                    OR EXISTS(SELECT 1 FROM test_results WHERE visit_id=$0 AND room_code=$1)
                """, visitId, room) != 0)
                return Reject("DUPLICATE_TEST_ORDER", "Lượt khám này đã có chỉ định hoặc kết quả cho xét nghiệm này.");
            if (Number(tx, "SELECT count(*) FROM visits WHERE visit_id=$0", visitId) == 0)
                return Reject("VISIT_NOT_FOUND", "Không tìm thấy lượt khám.");
            if (!forNextVisit && !Serving(tx, visitId, "P1", "Consulting1")) return InvalidTransition();
            string now = Stamp(time);
            Run(tx, """
                INSERT INTO pending_orders(patient_id,source_visit_id,reserved_visit_id,test_room,status,notes,created_at,reserved_at)
                SELECT patient_id,visit_id,$1,$2,$3,$4,$5,$6 FROM visits WHERE visit_id=$0
                """, visitId, forNextVisit ? null : visitId, room, forNextVisit ? "Pending" : "Reserved",
                notes, now, forNextVisit ? null : now);
            if (!forNextVisit) Transfer(tx, visitId, room == "P2" ? "Waiting2" : "Waiting3", now);
            return VisitOutcome(tx, visitId);
        });
    }

    public StoreCommandResult<VisitResult> CompleteTest(Guid requestId, long visitId, string roomCode,
        string summary, string? artifactPath = null)
    {
        string room = Optional(roomCode)?.ToUpperInvariant() ?? "";
        summary = Optional(summary) ?? "";
        artifactPath = Optional(artifactPath);
        return ExecuteCommand<VisitResult>(requestId, "CompleteTest", new { visitId, room, summary, artifactPath }, (_, tx, time) =>
        {
            if (room is not ("P2" or "P3")) return Reject("INVALID_ROOM", "Phòng xét nghiệm không hợp lệ.");
            if (Number(tx, "SELECT count(*) FROM test_results WHERE visit_id=$0 AND room_code=$1", visitId, room) != 0)
                return Reject("RESULT_ALREADY_EXISTS", "Đã có kết quả cho xét nghiệm này.");
            if (!Serving(tx, visitId, room, room == "P2" ? "InService2" : "InService3")) return InvalidTransition();
            string now = Stamp(time);
            Run(tx, """
                INSERT INTO test_results(visit_id,order_id,room_code,summary,artifact_path,recorded_at)
                VALUES($0,(SELECT order_id FROM pending_orders WHERE reserved_visit_id=$0
                    AND test_room=$1 AND status='Reserved'),$1,$2,$3,$4);
                UPDATE pending_orders SET status='Completed',completed_at=$4
                    WHERE reserved_visit_id=$0 AND test_room=$1 AND status='Reserved';
                """, visitId, room, summary, artifactPath, now);
            Transfer(tx, visitId, "Returned1", now);
            return VisitOutcome(tx, visitId);
        });
    }

    public StoreCommandResult<VisitResult> PrescribeAndQueuePharmacy(Guid requestId, long visitId, string content)
    {
        content = Optional(content) ?? "";
        return ExecuteCommand<VisitResult>(requestId, "PrescribeAndQueuePharmacy", new { visitId, content }, (_, tx, time) =>
        {
            if (content.Length == 0) return Reject("EMPTY_PRESCRIPTION", "Đơn thuốc trống.");
            if (HasPrescription(tx, visitId)) return Reject("DUPLICATE_PRESCRIPTION", "Đã có đơn thuốc.");
            if (!Serving(tx, visitId, "P1", "Consulting1")) return InvalidTransition();
            string now = Stamp(time);
            Run(tx, "INSERT INTO prescriptions(visit_id,content,created_at) VALUES($0,$1,$2)", visitId, content, now);
            Transfer(tx, visitId, "WaitingPharmacy", now);
            return VisitOutcome(tx, visitId);
        });
    }

    public StoreCommandResult<VisitResult> AdvancePharmacy(Guid requestId, long visitId, string targetState) =>
        ExecuteCommand<VisitResult>(requestId, "AdvancePharmacy", new { visitId, targetState }, (_, tx, time) =>
        {
            if (!HasPrescription(tx, visitId)) return MissingPrescription();
            string now = Stamp(time);
            var state = Read(tx, """
                SELECT state FROM visits JOIN queue_entries USING(visit_id) WHERE visit_id=$0 AND room_code='P4'
                """, r => r.GetString(0), visitId).SingleOrDefault();
            switch (targetState)
            {
                case "PharmacyReady" when state == "WaitingPharmacy":
                    Run(tx, "UPDATE visits SET state='PharmacyReady' WHERE visit_id=$0", visitId);
                    break;
                case "PharmacyCalled" when state == "PharmacyReady":
                    if (Busy(tx, "P4")) return Reject("ROOM_OCCUPIED", "Phòng đang có bệnh nhân.");
                    if (Number(tx, "SELECT visit_id FROM queue_entries WHERE room_code='P4' ORDER BY enqueue_seq LIMIT 1") != visitId)
                        return InvalidTransition();
                    Occupy(tx, visitId, "P4", now);
                    break;
                case "Discharged" when Serving(tx, visitId, "P4", "PharmacyCalled"):
                    if (Number(tx, "SELECT count(*) FROM dispensing_records WHERE visit_id=$0", visitId) != 0)
                        return InvalidTransition();
                    Run(tx, """
                        INSERT INTO dispensing_records(visit_id,prescription_id,dispensed_at)
                        SELECT visit_id,prescription_id,$1 FROM prescriptions WHERE visit_id=$0;
                        DELETE FROM room_occupancy WHERE visit_id=$0;
                        UPDATE visits SET state='Discharged',discharged_at=$1 WHERE visit_id=$0;
                        """, visitId, now);
                    break;
                default: return InvalidTransition();
            }
            return VisitOutcome(tx, visitId);
        });
}
