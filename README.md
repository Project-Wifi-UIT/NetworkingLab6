# NetworkingLab6

ENT clinic starter for Đề B. Open **Clinic.sln** on Windows with the .NET 10 SDK and Windows desktop development tools.

## Four parallel tasks

| Member | Branch and checklist | Deliverable |
|---|---|---|
| F1 | [feature/f1-network](tasks/f1-network.md) · [Copy prompt](prompts/f1-network.txt) | TCP, reconnect and image transfer |
| F2 | [feature/f2-queue](tasks/f2-queue.md) · [Copy prompt](prompts/f2-queue.txt) | Queue fairness and room 1 |
| F3 | [feature/f3-data](tasks/f3-data.md) · [Copy prompt](prompts/f3-data.txt) | SQLite, reception and recovery |
| F4 | [feature/f4-clinical](tasks/f4-clinical.md) · [Copy prompt](prompts/f4-clinical.txt) | Rooms 2–4, history and prescriptions |

Each person clones the repository and switches to their branch. Example for F2, with the last four commands run after editing.

```powershell
git clone https://github.com/Project-Wifi-UIT/NetworkingLab6.git
cd NetworkingLab6
git switch feature/f2-queue
git add Server/Schedule.cs Client/Consultation.cs
git commit -m "Implement fair room 1 scheduling"
git pull --no-rebase origin main
git push -u origin HEAD
```

Open a PR into main. Use each member's own Git identity and preserve individual commits when merging. Keep the PDF, databases, images and real patient data out of this public repository.

**120-minute plan** — First 10 minutes agree on actions and DTOs. F1 commits shared types and F3 commits schema and dispatch hooks first. Merge those small PRs and pull main into all branches. Through minute 75 build features in owned files, using sample data until dependencies land. Integrate by minute 95. Reserve 25 minutes for D1–D7 on at least three PCs with five client windows and a second reception window for D5.

## Run the starter

```powershell
dotnet build Clinic.sln
dotnet run --project Checks
dotnet run --project Server
# In another terminal
dotnet run --project Client
```

Default endpoint is 127.0.0.1 port 5050. On an isolated lab LAN pass the server's actual LAN IPv4 address to both commands, e.g. `dotnet run --project Server -- 192.168.1.20` and `dotnet run --project Client -- 192.168.1.20`. Allow inbound TCP 5050 on the lab network. Use synthetic records only. There is no authentication or encryption.

Each TCP connection carries one request and reply. Each frame has a four-byte big-endian byte count followed by UTF-8 JSON, limited to 16 MiB. Register uses a stable GUID for retries. Snapshot polls every two seconds. SQLite stores clinic.db beside Server.exe. Keep the same build directory between restarts.

With a local server running, run `dotnet run --project Checks -- 11111111-1111-1111-1111-111111111111` twice across a restart. Each run sends three concurrent registrations with the same ID. Expect one ticket with the same number.

**Current scope** — Registration, retry, persistence and the shared visit list work. The four room tabs are placeholders. The starter lists tickets in registration order. Scheduling, clinical actions, full recovery, batch registration, file transfer and reports remain assigned above.

## Proposed D1–D2 rule for F2

Keep the original ticket number throughout the visit. Show its current projected position separately. Maintain three FIFO lanes in room 1. Rotate **appointment in slot → walk-in → return**. Skip empty lanes and advance the persisted cursor after the lane actually served. Start a fresh session on appointment. Append returns by completion time. Show projections by simulating calls on a copy. Rooms 2–4 use FIFO.

- Fresh queue with A1, W2, A3, W4, A5, W6 gives 1, 2, 3, 4, 5, 6. With ten appointments and two walk-ins waiting before calls, walk-ins are called second and fourth.
- After serving A1, admit ten walk-ins before A1 returns. With no further calls in between, the next two are W2 then returning A1.
- Each nonempty lane receives a turn within three calls. With k people ahead in the same lane the bound is 3(k+1) calls, even under continuous returns. Two new walk-ins in an otherwise empty walk-in lane get called within six calls. At one call every 10 seconds during the demo this is at most 60 seconds. Without a service cadence only the call bound holds.
