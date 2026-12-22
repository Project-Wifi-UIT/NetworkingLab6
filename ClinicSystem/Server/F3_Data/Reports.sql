-- F3 | SQLite recovery and reconciliation
-- On a dedicated connection to the migrated database, run these commands
-- individually around the report, keeping the same connection throughout:
--   PRAGMA query_only = ON;
--   BEGIN DEFERRED;
--   (run this file, saving each result set)
--   ROLLBACK;
-- Start a fresh transaction for each capture. To select a historical session,
-- replace WHERE is_active = 1 with WHERE session_id = 1 (use the desired ID)
-- only in selected_session CTEs. Sections 1 and 4 and the overview are global.
--
-- D5: save section 1 global counts and query 3a session counts before EACH run.
-- Repeat afterwards in the same demo session. Subtract before counts from after
-- counts for patients, visits, distinct tickets and successful registrations.
-- Expect +20 each for two batches of ten new patients. Never subtract ticket
-- numbers or infer counts from the largest ticket or sequence. Gaps are legal.
-- D4: pause inputs, settle replies and export sections 1 and 2 before forced stop
-- and after restart on the same database, before new actions. Diff in output order
-- excluding volatile timestamps (already omitted). Expect identical rows.
-- Finish any P1 consultation without adding a return before testing the prediction.

-- 1. Active session and global sequence baseline (D4 / D5)
SELECT (SELECT MAX(version) FROM schema_migrations) AS schema_version,
       s.session_id, s.label, s.is_active, s.next_p1_lane,
       (SELECT last_ticket_number FROM ticket_sequence WHERE id = 1) AS last_ticket_number,
       (SELECT last_enqueue_seq FROM queue_sequence WHERE id = 1) AS last_enqueue_seq,
       (SELECT COUNT(*) FROM patients) AS total_patients,
       (SELECT COUNT(*) FROM visits) AS total_visits,
       (SELECT COUNT(DISTINCT ticket_number) FROM visits) AS total_distinct_tickets,
       (SELECT COUNT(DISTINCT request_id) FROM command_log
        WHERE action = 'Register' AND outcome_kind = 'Success' AND created_visit = 1)
           AS total_successful_visit_creating_requests,
       (SELECT COUNT(*) FROM command_log
        WHERE action = 'Register' AND outcome_kind = 'Rejected' AND session_id IS NULL)
           AS unassigned_rejected_register_requests
FROM (SELECT 1) AS baseline LEFT JOIN demo_sessions s ON s.is_active = 1
ORDER BY s.session_id;

-- 2a. Ordered recovery snapshot (D4)
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1)
SELECT s.session_id, p.patient_number, p.full_name, v.visit_id, v.ticket_number,
       v.state, v.appointment_eligible, v.legacy_appointment_flag,
       r.room_code AS occupied_room, q.room_code AS queue_room,
       q.lane, q.enqueue_seq, s.next_p1_lane
FROM selected_session s JOIN visits v USING (session_id)
LEFT JOIN patients p USING (patient_id)
LEFT JOIN room_occupancy r ON r.visit_id = v.visit_id
LEFT JOIN queue_entries q ON q.visit_id = v.visit_id
ORDER BY s.session_id, COALESCE(r.room_code, q.room_code, 'ZZ'),
         CASE q.lane WHEN 'Appointment' THEN 1 WHEN 'WalkIn' THEN 2
                     WHEN 'Return' THEN 3 WHEN 'Fifo' THEN 4 ELSE 0 END,
         q.enqueue_seq, v.visit_id;

-- 2b. Six D4 groups, then all remaining states. Each demo group should be nonempty.
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1),
groups_in_demo(state, ordinal) AS (
    VALUES ('Waiting1',1), ('Consulting1',2), ('Waiting2',3),
           ('Waiting3',4), ('Returned1',5), ('WaitingPharmacy',6)
),
counts AS (
    SELECT session_id, state, COUNT(*) AS visits_in_group
    FROM visits JOIN selected_session USING (session_id) GROUP BY session_id, state
)
SELECT s.session_id, g.ordinal AS demo_group, g.state, COALESCE(c.visits_in_group,0) AS visits_in_group
FROM selected_session s CROSS JOIN groups_in_demo g LEFT JOIN counts c USING (session_id,state)
UNION ALL
SELECT session_id, 7, state, visits_in_group FROM counts
WHERE state NOT IN (SELECT state FROM groups_in_demo)
ORDER BY 1, 2, 3;

-- 2c. Expected next P1 call once free. NULL candidate means an empty queue.
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1),
lanes(lane, slot) AS (VALUES ('Appointment',0), ('WalkIn',1), ('Return',2)),
candidates AS (
    SELECT q.*, ROW_NUMBER() OVER (
        PARTITION BY q.session_id ORDER BY (l.slot - cursor.slot + 3) % 3, q.enqueue_seq
    ) AS position
    FROM selected_session s JOIN queue_entries q USING (session_id)
    JOIN lanes l ON l.lane = q.lane JOIN lanes cursor ON cursor.lane = s.next_p1_lane
    WHERE q.room_code = 'P1'
)
SELECT s.session_id, s.next_p1_lane, c.lane AS effective_lane,
       v.ticket_number AS expected_next_ticket_number, c.visit_id AS expected_next_visit_id,
       c.enqueue_seq AS expected_enqueue_seq
FROM selected_session s LEFT JOIN candidates c ON c.session_id = s.session_id AND c.position = 1
LEFT JOIN visits v ON v.visit_id = c.visit_id
ORDER BY s.session_id;

-- 2d. All four rooms, including free rooms
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1),
rooms(room_code) AS (VALUES ('P1'),('P2'),('P3'),('P4')),
occupied AS (
    SELECT v.session_id, r.room_code, v.visit_id, v.ticket_number, v.state
    FROM room_occupancy r JOIN visits v USING (visit_id)
)
SELECT s.session_id, rooms.room_code, o.visit_id, o.ticket_number, o.state
FROM selected_session s CROSS JOIN rooms LEFT JOIN occupied o USING (session_id,room_code)
ORDER BY s.session_id, rooms.room_code;

-- 2e. Projected positions assuming no arrivals. Take one FIFO row per P1 lane
-- per round, starting at the cursor. Missing slots naturally skip empty lanes.
-- P2 through P4 have one FIFO lane each, so each round serves one row.
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1),
lanes(lane, slot) AS (VALUES ('Appointment',0), ('WalkIn',1), ('Return',2), ('Fifo',0)),
rounds AS (
    SELECT q.*, (l.slot - cursor.slot + 3) % 3 AS lane_offset,
           ROW_NUMBER() OVER (PARTITION BY q.session_id, q.room_code, q.lane
                              ORDER BY q.enqueue_seq) AS round_number
    FROM selected_session s JOIN queue_entries q USING (session_id)
    JOIN lanes l ON l.lane = q.lane JOIN lanes cursor ON cursor.lane = s.next_p1_lane
)
SELECT q.session_id, q.room_code,
       ROW_NUMBER() OVER (PARTITION BY q.session_id, q.room_code
                          ORDER BY q.round_number, q.lane_offset, q.enqueue_seq) AS projected_position,
       q.visit_id, v.ticket_number, v.state, q.lane, q.enqueue_seq, v.appointment_eligible
FROM rounds q JOIN visits v USING (visit_id)
ORDER BY q.session_id, q.room_code, projected_position;

-- 3a. Independent session reconciliation counts (D7 / D5)
-- A retry reads the original request_id without adding a row. Replay attempts
-- are unobservable (NULL). Compare request IDs with desk logs to measure retries.
-- Only outcomes attributed to this session are counted here. See section 1 for
-- unassigned rejections. Payload conflicts and empty request IDs leave no new row.
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1),
registrations AS (SELECT * FROM command_log WHERE action = 'Register'),
counts AS (
    SELECT s.session_id,
           (SELECT COUNT(DISTINCT request_id) FROM registrations WHERE session_id = s.session_id
            AND outcome_kind = 'Success' AND created_visit = 1) AS successful_visit_creating_requests,
           (SELECT COUNT(*) FROM visits WHERE session_id = s.session_id) AS visit_rows,
           (SELECT COUNT(DISTINCT ticket_number) FROM visits WHERE session_id = s.session_id) AS distinct_tickets,
           (SELECT COUNT(*) FROM visits WHERE session_id = s.session_id AND state <> 'Discharged') AS active_visits,
           (SELECT COUNT(*) FROM visits WHERE session_id = s.session_id AND state = 'Discharged') AS discharged_visits,
           (SELECT COUNT(DISTINCT patient_id) FROM visits WHERE session_id = s.session_id) AS distinct_patients,
           NULL AS replayed_register_requests,
           (SELECT COUNT(*) FROM registrations WHERE session_id = s.session_id AND outcome_kind = 'Warning') AS warning_register_requests,
           (SELECT COUNT(*) FROM registrations WHERE session_id = s.session_id AND outcome_kind = 'Rejected') AS rejected_register_requests
    FROM selected_session s
),
totals AS (SELECT *, active_visits + discharged_visits AS active_plus_discharged_visits FROM counts)
SELECT *, (successful_visit_creating_requests = visit_rows AND visit_rows = distinct_tickets
           AND visit_rows = active_plus_discharged_visits) AS counts_agree
FROM totals ORDER BY session_id;

-- 3b. Totals by valid state, including zeros
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1),
states(state) AS (
    VALUES ('Waiting1'), ('Consulting1'), ('Waiting2'), ('InService2'), ('Waiting3'),
           ('InService3'), ('Returned1'), ('WaitingPharmacy'), ('PharmacyReady'),
           ('PharmacyCalled'), ('Discharged')
)
SELECT s.session_id, states.state, COUNT(v.visit_id) AS visit_rows
FROM selected_session s CROSS JOIN states LEFT JOIN visits v USING (session_id,state)
GROUP BY s.session_id, states.state ORDER BY s.session_id, states.state;

-- 4. Global integrity and offending IDs (D7)
-- Audit every session so broken session links and cross-session collisions survive.
-- Zero detail rows and one final summary row with exception_count = 0 means PASS.
-- For detail alone replace the final compound SELECT with SELECT * FROM exceptions.
-- The state map describes legal continuations. Waiting requires a matching queue,
-- service requires a matching occupant, and discharge is terminal. A busy room
-- alone never strands a waiting visit. This checks current prerequisites, not
-- the chronology of earlier transitions.
WITH
created AS (
    SELECT * FROM command_log
    WHERE action = 'Register' AND outcome_kind = 'Success' AND created_visit = 1
),
linked AS (
    SELECT v.visit_id, c.request_id FROM visits v JOIN created c
      ON c.request_id = v.registration_request_id AND c.visit_id = v.visit_id
     AND c.session_id = v.session_id AND c.ticket_number = v.ticket_number
     AND c.patient_id = v.patient_id
),
paths(state, queue_room, lane, occupied_room, next_step) AS (
    VALUES ('Waiting1',       'P1', NULL,     NULL, 'Consulting1'),
           ('Returned1',      'P1', 'Return', NULL, 'Consulting1'),
           ('Consulting1',    NULL, NULL,     'P1', 'test or prescription'),
           ('Waiting2',       'P2', 'Fifo',   NULL, 'InService2'),
           ('Waiting3',       'P3', 'Fifo',   NULL, 'InService3'),
           ('InService2',     NULL, NULL,     'P2', 'result and Returned1'),
           ('InService3',     NULL, NULL,     'P3', 'result and Returned1'),
           ('WaitingPharmacy','P4', 'Fifo',   NULL, 'PharmacyReady'),
           ('PharmacyReady',  'P4', 'Fifo',   NULL, 'PharmacyCalled'),
           ('PharmacyCalled', NULL, NULL,     'P4', 'dispense and Discharged'),
           ('Discharged',     NULL, NULL,     NULL, NULL)
),
expected AS (
    SELECT v.*, p.queue_room, p.occupied_room, p.next_step,
           CASE WHEN v.state = 'Waiting1' THEN
               CASE v.appointment_eligible WHEN 1 THEN 'Appointment' WHEN 0 THEN 'WalkIn' END
           ELSE p.lane END AS expected_lane
    FROM visits v LEFT JOIN paths p USING (state)
),
queued AS (
    SELECT visit_id, COUNT(*) AS n, MIN(room_code) AS room, MIN(lane) AS lane
    FROM queue_entries GROUP BY visit_id
),
occupied AS (
    SELECT visit_id, COUNT(*) AS n, MIN(room_code) AS room
    FROM room_occupancy GROUP BY visit_id
),
discharges AS (
    SELECT visit_id, CASE WHEN registered_at = discharged_at
                            AND registered_at = (SELECT applied_at FROM schema_migrations WHERE version = 1)
           THEN 'possible legacy discharge (migration timestamp)'
           ELSE 'pharmacy violation' END AS provenance
    FROM visits WHERE state = 'Discharged'
),
exceptions(check_name, offending_id, detail) AS (
    SELECT 'missing_registration', v.visit_id, 'request ' || v.registration_request_id
    FROM visits v LEFT JOIN linked l USING (visit_id) WHERE l.request_id IS NULL
    UNION ALL
    SELECT 'missing_registered_visit', c.request_id, printf('visit %s ticket %s', c.visit_id, c.ticket_number)
    FROM created c LEFT JOIN linked l USING (request_id) WHERE l.visit_id IS NULL
    UNION ALL
    SELECT 'multiple_creation_requests', visit_id, GROUP_CONCAT(request_id)
    FROM command_log WHERE created_visit = 1 GROUP BY visit_id HAVING COUNT(*) > 1
    UNION ALL
    SELECT 'duplicate_registration_request', registration_request_id, 'visits ' || GROUP_CONCAT(visit_id)
    FROM visits GROUP BY registration_request_id HAVING COUNT(*) > 1

    UNION ALL
    SELECT 'orphan_command', c.request_id, printf('session %s patient %s visit %s', c.session_id, c.patient_id, c.visit_id)
    FROM command_log c LEFT JOIN demo_sessions s USING (session_id)
    LEFT JOIN patients p USING (patient_id) LEFT JOIN visits v ON v.visit_id = c.visit_id
    WHERE (c.session_id IS NOT NULL AND s.session_id IS NULL)
       OR (c.patient_id IS NOT NULL AND p.patient_id IS NULL)
       OR (c.visit_id IS NOT NULL AND v.visit_id IS NULL)
    UNION ALL
    SELECT 'orphan_visit', v.visit_id, printf('patient %s session %s', v.patient_id, v.session_id)
    FROM visits v LEFT JOIN patients p USING (patient_id) LEFT JOIN demo_sessions s USING (session_id)
    WHERE p.patient_id IS NULL OR s.session_id IS NULL
    UNION ALL
    SELECT 'invalid_queue_link', q.entry_id, printf('visit %s session %s', q.visit_id, q.session_id)
    FROM queue_entries q LEFT JOIN visits v ON v.visit_id = q.visit_id
    LEFT JOIN demo_sessions s ON s.session_id = q.session_id
    WHERE v.visit_id IS NULL OR s.session_id IS NULL OR v.session_id IS NOT q.session_id
    UNION ALL
    SELECT 'orphan_occupancy', r.room_code, 'visit ' || r.visit_id
    FROM room_occupancy r LEFT JOIN visits v USING (visit_id) WHERE v.visit_id IS NULL
    UNION ALL
    -- Source and reservation are nullable. When present, both must match the patient.
    SELECT 'invalid_order_link', o.order_id,
           printf('patient %s source %s reserved %s', o.patient_id, o.source_visit_id, o.reserved_visit_id)
    FROM pending_orders o LEFT JOIN patients p USING (patient_id)
    LEFT JOIN visits src ON src.visit_id = o.source_visit_id
    LEFT JOIN visits dst ON dst.visit_id = o.reserved_visit_id
    WHERE p.patient_id IS NULL OR (o.source_visit_id IS NOT NULL AND src.patient_id IS NOT o.patient_id)
       OR (o.reserved_visit_id IS NOT NULL AND dst.patient_id IS NOT o.patient_id)
       OR (o.status = 'Reserved' AND o.reserved_visit_id IS NULL)
       OR (o.status = 'Pending' AND o.reserved_visit_id IS NOT NULL)
       OR (o.status = 'Completed' AND NOT EXISTS (
           SELECT 1 FROM test_results t WHERE t.order_id = o.order_id))
    UNION ALL
    SELECT 'invalid_result_link', t.result_id, printf('visit %s order %s', t.visit_id, t.order_id)
    FROM test_results t LEFT JOIN visits v USING (visit_id) LEFT JOIN pending_orders o USING (order_id)
    WHERE v.visit_id IS NULL OR (t.order_id IS NOT NULL AND
          (o.order_id IS NULL OR o.test_room IS NOT t.room_code OR o.reserved_visit_id IS NOT t.visit_id
           OR o.status IS NOT 'Completed'))
    UNION ALL
    SELECT 'orphan_prescription', p.prescription_id, 'visit ' || p.visit_id
    FROM prescriptions p LEFT JOIN visits v USING (visit_id) WHERE v.visit_id IS NULL
    UNION ALL
    SELECT 'invalid_dispensing_link', d.dispensing_id, printf('visit %s prescription %s', d.visit_id, d.prescription_id)
    FROM dispensing_records d LEFT JOIN visits v USING (visit_id)
    LEFT JOIN prescriptions p ON p.prescription_id = d.prescription_id
    WHERE v.visit_id IS NULL OR p.visit_id IS NOT d.visit_id

    UNION ALL
    SELECT 'reused_ticket', ticket_number, 'visits ' || GROUP_CONCAT(visit_id)
    FROM visits GROUP BY ticket_number HAVING COUNT(*) > 1
    UNION ALL
    SELECT 'multiple_active_visits', patient_id, 'visits ' || GROUP_CONCAT(visit_id)
    FROM visits WHERE state <> 'Discharged' GROUP BY patient_id HAVING COUNT(*) > 1
    UNION ALL
    SELECT 'active_session_count', COALESCE(GROUP_CONCAT(session_id),'none'), 'active sessions ' || COUNT(*)
    FROM demo_sessions WHERE is_active = 1 HAVING COUNT(*) <> 1
    UNION ALL
    SELECT 'inactive_session_active_visit', v.visit_id, 'closed session ' || s.session_id
    FROM visits v JOIN demo_sessions s USING (session_id)
    WHERE s.is_active = 0 AND v.state <> 'Discharged'
    UNION ALL
    SELECT 'unknown_state', visit_id, 'no legal continuation from ' || COALESCE(state,'NULL')
    FROM expected WHERE state IS NOT 'Discharged' AND next_step IS NULL
    UNION ALL
    SELECT 'multiple_room_occupants', room_code, 'visits ' || GROUP_CONCAT(visit_id)
    FROM room_occupancy GROUP BY room_code HAVING COUNT(*) > 1
    UNION ALL
    SELECT 'multiple_occupied_rooms', visit_id, GROUP_CONCAT(room_code)
    FROM room_occupancy GROUP BY visit_id HAVING COUNT(*) > 1
    UNION ALL
    SELECT 'queue_membership', e.visit_id,
           printf('%s expects %s/%s, found %d entries %s/%s', e.state, e.queue_room,
                  e.expected_lane, COALESCE(q.n,0), q.room, q.lane)
    FROM expected e LEFT JOIN queued q USING (visit_id)
    WHERE COALESCE(q.n,0) <> (e.queue_room IS NOT NULL)
       OR q.room IS NOT e.queue_room OR q.lane IS NOT e.expected_lane
    UNION ALL
    SELECT 'room_membership', e.visit_id,
           printf('%s expects %s, found %d rooms %s', e.state, e.occupied_room, COALESCE(r.n,0), r.room)
    FROM expected e LEFT JOIN occupied r USING (visit_id)
    WHERE COALESCE(r.n,0) <> (e.occupied_room IS NOT NULL) OR r.room IS NOT e.occupied_room
    UNION ALL
    SELECT 'duplicate_dispensing', visit_id, 'dispensing IDs ' || GROUP_CONCAT(dispensing_id)
    FROM dispensing_records GROUP BY visit_id HAVING COUNT(*) > 1
    UNION ALL
    SELECT 'duplicate_test_result', visit_id, room_code || ' results ' || GROUP_CONCAT(result_id)
    FROM test_results GROUP BY visit_id, room_code HAVING COUNT(*) > 1

    -- The legacy appointment bit is not a migration marker. Keep incomplete
    -- historical discharges visible even when provenance cannot be established.
    UNION ALL
    SELECT 'missing_prescription', v.visit_id,
           CASE WHEN state = 'Discharged' THEN 'Discharged without prescription, ' || d.provenance
                ELSE state || ' cannot advance without prescription' END
    FROM visits v LEFT JOIN discharges d USING (visit_id)
    WHERE state IN ('WaitingPharmacy','PharmacyReady','PharmacyCalled','Discharged')
      AND NOT EXISTS (SELECT 1 FROM prescriptions p WHERE p.visit_id = v.visit_id)
    UNION ALL
    SELECT 'missing_dispensing', v.visit_id, 'Discharged without dispensing, ' || v.provenance
    FROM discharges v WHERE NOT EXISTS (SELECT 1 FROM dispensing_records d WHERE d.visit_id = v.visit_id)
    UNION ALL
    SELECT 'premature_dispensing', d.dispensing_id, printf('visit %s in %s', d.visit_id, v.state)
    FROM dispensing_records d JOIN visits v USING (visit_id) WHERE v.state <> 'Discharged'
    UNION ALL
    SELECT 'return_without_result', v.visit_id, 'Returned1 requires a saved test result'
    FROM visits v WHERE state = 'Returned1'
      AND NOT EXISTS (SELECT 1 FROM test_results t WHERE t.visit_id = v.visit_id)
    UNION ALL
    SELECT 'missing_reservation', e.visit_id, e.state || ' needs a matching test order'
    FROM expected e JOIN visits v USING(visit_id)
    WHERE e.state IN ('Waiting2','Waiting3','InService2','InService3')
      AND NOT EXISTS (SELECT 1 FROM pending_orders o WHERE o.reserved_visit_id=e.visit_id
        AND o.patient_id=v.patient_id AND o.test_room=COALESCE(e.queue_room,e.occupied_room)
        AND o.status='Reserved')
    UNION ALL
    SELECT 'unlinked_result', t.visit_id, 'missing completed order'
    FROM test_results t JOIN visits v USING(visit_id)
    WHERE NOT EXISTS (SELECT 1 FROM pending_orders o WHERE o.order_id=t.order_id
        AND o.reserved_visit_id=t.visit_id AND o.patient_id=v.patient_id AND o.test_room=t.room_code
        AND o.status='Completed')
    UNION ALL
    SELECT 'stranded_reservation', o.order_id, printf('%s reserved for visit %s in %s', o.test_room, e.visit_id, e.state)
    FROM pending_orders o JOIN expected e ON e.visit_id = o.reserved_visit_id
    WHERE o.status = 'Reserved' AND COALESCE(e.queue_room,e.occupied_room) IS NOT o.test_room
    UNION ALL
    SELECT 'test_already_completed', e.visit_id, e.state || ' cannot repeat ' || t.room_code
    FROM expected e JOIN test_results t USING (visit_id)
    WHERE COALESCE(e.queue_room,e.occupied_room) = t.room_code
    UNION ALL
    SELECT 'premature_prescription', p.prescription_id, printf('visit %s in %s already prescribed', v.visit_id, v.state)
    FROM prescriptions p JOIN visits v USING (visit_id)
    WHERE v.state NOT IN ('WaitingPharmacy','PharmacyReady','PharmacyCalled','Discharged')
)
SELECT check_name, offending_id, detail, NULL AS exception_count FROM exceptions
UNION ALL
SELECT NULL, NULL, 'Summary (0 = PASS)', COUNT(*) FROM exceptions
ORDER BY exception_count, check_name, offending_id;

-- 5a. Pending, reserved and historical orders (D3 / D7). Include orders
-- originating or claimed here, plus unassigned orders for patients seen here.
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1)
SELECT s.session_id, p.patient_number, o.order_id, o.source_visit_id, o.reserved_visit_id,
       o.test_room, o.status, o.notes, o.created_at, o.reserved_at, o.completed_at
FROM selected_session s JOIN pending_orders o ON EXISTS (
    SELECT 1 FROM visits v WHERE v.session_id = s.session_id
      AND (v.visit_id IN (o.source_visit_id, o.reserved_visit_id)
           OR (o.source_visit_id IS NULL AND o.reserved_visit_id IS NULL AND v.patient_id = o.patient_id))
)
LEFT JOIN patients p USING (patient_id)
ORDER BY s.session_id, o.order_id;

-- 5b. Results, one row per test
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1)
SELECT s.session_id, v.ticket_number, t.visit_id, t.result_id, t.order_id,
       t.room_code, t.summary, t.artifact_path, t.recorded_at
FROM selected_session s JOIN visits v USING (session_id) JOIN test_results t USING (visit_id)
ORDER BY s.session_id, t.visit_id, t.result_id;

-- 5c. Prescription history
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1)
SELECT s.session_id, v.ticket_number, v.state, p.visit_id, p.prescription_id, p.content, p.created_at
FROM selected_session s JOIN visits v USING (session_id) JOIN prescriptions p USING (visit_id)
ORDER BY s.session_id, p.visit_id, p.prescription_id;

-- 5d. Dispensing history
WITH selected_session AS (SELECT * FROM demo_sessions WHERE is_active = 1)
SELECT s.session_id, v.ticket_number, v.state, d.visit_id, d.dispensing_id, d.prescription_id, d.dispensed_at
FROM selected_session s JOIN visits v USING (session_id) JOIN dispensing_records d USING (visit_id)
ORDER BY s.session_id, d.visit_id, d.dispensing_id;

-- 5e. All sessions, including empty ones
SELECT s.session_id, s.label, s.is_active, COUNT(v.visit_id) AS visit_rows,
       COUNT(DISTINCT v.ticket_number) AS distinct_tickets, COUNT(DISTINCT v.patient_id) AS distinct_patients,
       COUNT(CASE WHEN v.state = 'Discharged' THEN 1 END) AS discharged_visits,
       COUNT(CASE WHEN v.state <> 'Discharged' THEN 1 END) AS active_visits
FROM demo_sessions s LEFT JOIN visits v USING (session_id)
GROUP BY s.session_id, s.label, s.is_active ORDER BY s.session_id;
