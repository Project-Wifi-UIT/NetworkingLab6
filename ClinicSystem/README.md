# ClinicSystem

ENT clinic for Đề B. Open [ClinicSystem.sln](ClinicSystem.sln) on Windows with the .NET 10 SDK and Windows desktop development tools. Run the commands below from the ClinicSystem directory.

## Four parallel tasks

| Member | Branch and checklist | Deliverable |
|---|---|---|
| F1 | [feature/f1-network](../tasks/f1-network.md) · [Copy prompt](../prompts/f1-network.txt) | TCP, reconnect and image transfer |
| F2 | [feature/f2-queue](../tasks/f2-queue.md) · [Copy prompt](../prompts/f2-queue.txt) | Queue fairness and room 1 |
| F3 | [feature/f3-data](../tasks/f3-data.md) · [Copy prompt](../prompts/f3-data.txt) | SQLite, reception and recovery |
| F4 | [feature/f4-clinical](../tasks/f4-clinical.md) · [Copy prompt](../prompts/f4-clinical.txt) | Rooms 2–4, history and prescriptions |

The Client and Server projects use matching team folders. Shared contains the message contracts, models, visit states and TCP framing. Checks links the two networking source files from Client/F1_Network so it can exercise the same transport without loading WinForms.

## Run the clinic

```powershell
dotnet build ClinicSystem.sln
dotnet run --project Checks
dotnet run --project Server
# In another terminal
dotnet run --project Client
```

Default endpoint is 127.0.0.1 port 5050. On an isolated lab LAN pass the server's actual LAN IPv4 address to both commands, e.g. `dotnet run --project Server -- 192.168.1.20` and `dotnet run --project Client -- 192.168.1.20`. Allow inbound TCP 5050 on the lab network. Use synthetic records only. There is no authentication or encryption.

Control commands use one request and reply per TCP connection. File transfers use a separate connection for a sequence of chunks. Each frame has a four-byte big-endian byte count followed by UTF-8 JSON, limited to 16 MiB. Register uses a stable GUID for retries. Snapshot polls every two seconds. SQLite stores clinic.db beside Server.exe. Keep the same build directory between restarts.

With a local server running, run `dotnet run --project Checks -- 11111111-1111-1111-1111-111111111111` twice across a restart. Each run sends three concurrent registrations with the same ID. Expect one ticket with the same number.

## Integrated checks

Use a separate copy of the Release server output with a fresh database and upload folder. The workflow check requires an empty session and creates synthetic visits. Run these commands in separate terminals, starting the server first.

```powershell
dotnet build ClinicSystem.sln -c Release
$demo = New-Item -ItemType Directory (Join-Path $env:TEMP ([guid]::NewGuid()))
Copy-Item Server/bin/Release/net10.0/* $demo -Recurse -Exclude *.db*,uploads
& "$demo/Server.exe" 127.0.0.1 45531
```

```powershell
dotnet run --project Checks -c Release --no-build -- --workflow 45531
dotnet run --project Checks -c Release --no-build -- --all 127.0.0.1 45531
```

The workflow exercises referrals, a room 1 call during a BMP upload, a retried completion, prescription, pharmacy, follow-up routing and history downloads. The transport checks cover framing, duplicate registration and interruption. Use Server/F3_Data/Reports.sql for session reconciliation. Keep clinic.db and uploads together between restarts. To demonstrate D5, open two reception clients and select desks A and B. A desk saves pending work under the current user's local application data. Reopen it on the same machine and server address.

## D1–D2 queue rule

Reception sends the appointment timestamp. The server determines eligibility within 15 minutes on either side and preserves it for that visit. Migrated registrations retain their original eligibility.

Keep the original ticket number throughout the visit. Show its current projected position separately. Maintain three FIFO lanes in room 1. Rotate **appointment in slot → walk-in → return**. Skip empty lanes and advance the persisted cursor after the lane actually served. Start a fresh session on appointment. Append returns by completion time. Show projections by simulating calls on a copy. Rooms 2–4 use FIFO.

- Fresh queue with A1, W2, A3, W4, A5, W6 gives 1, 2, 3, 4, 5, 6. With ten appointments and two walk-ins waiting before calls, walk-ins are called second and fourth.
- After serving A1, admit ten walk-ins before A1 returns. With no further calls in between, the next two are W2 then returning A1.
- Each nonempty lane receives a turn within three calls. With k people ahead in the same lane the bound is 3(k+1) calls, even under continuous returns. Two new walk-ins in an otherwise empty walk-in lane get called within six calls. At one call every 10 seconds during the demo this is at most 60 seconds. Without a service cadence only the call bound holds.
