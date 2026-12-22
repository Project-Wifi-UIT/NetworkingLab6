using System.Net.Sockets;
using System.Text.Json.Serialization;
using System.Text.Json;
using static Clinic.ReceptionRoomView;

namespace Clinic;

partial class Dashboard
{
    TabPage Reception()
    {
        var page = new TabPage("Nhận bệnh") { AutoScroll = true };
        var panel = new ReceptionPanel(host, new TcpReceptionGateway(host, Exchange));
        page.Controls.Add(panel);
        Shown += (_, _) => panel.OpenDesk();
        grid.DataSourceChanged += (_, _) =>
        {
            if (!IsDisposed && !panel.IsDisposed && grid.DataSource is Ticket[] queue) panel.Snapshot(queue);
        };
        timer.Tick += (_, _) => { if (!panel.IsDisposed) panel.UpdatePreview(); };
        return page;
    }
}

sealed class ReceptionPanel : FlowLayoutPanel
{
    readonly string host;
    readonly IReceptionGateway gateway;
    readonly ReceptionRoomView detail = new();
    readonly ComboBox desk = Choice(85, "Quầy A", "Quầy B");
    readonly ComboBox mode = Choice(178, "Bệnh nhân mới", "Bệnh nhân cũ (tái khám)");
    readonly TextBox name = new() { PlaceholderText = "Họ tên", Width = 146 };
    readonly CheckBox appointment = new() { AutoSize = true, Text = "Có hẹn" };
    readonly Button submit = ActionButton("Đăng ký");
    readonly Button reset = ActionButton("Bỏ qua / Sửa mới");
    readonly Button batch = ActionButton("Đăng ký 10 bệnh nhân");
    readonly Button expand = ActionButton("Mở màn hình nhận bệnh đầy đủ");
    readonly Button reopen = ActionButton("Mở lại quầy");
    readonly Label progress = Caption("");
    readonly Label receipt = Caption("");
    readonly Label notice = Caption("");
    readonly FlowLayoutPanel toolbar;
    ReceptionCoordinator? active;
    string? selected;
    Guid? correcting;
    Guid? displayed;
    RegistrationStatus? displayedStatus;
    bool running;
    bool loading;

    static ComboBox Choice(int width, params string[] values)
    {
        var box = new ComboBox { Width = width, DropDownStyle = ComboBoxStyle.DropDownList };
        box.Items.AddRange(values);
        box.SelectedIndex = 0;
        return box;
    }

    public ReceptionPanel(string host, IReceptionGateway gateway)
    {
        this.host = host;
        this.gateway = gateway;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        toolbar = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Margin = new(0) };
        notice.ForeColor = Color.DarkRed;
        notice.MaximumSize = new(595, 0);
        name.Margin = new(2, 1, 2, 0);
        mode.Margin = desk.Margin = new(2, 1, 2, 0);
        appointment.Margin = new(2, 2, 2, 0);
        notice.Margin = receipt.Margin = new(3, 0, 3, 0);
        progress.Margin = new(3, 3, 3, 0);
        receipt.ForeColor = Color.DarkGreen;
        toolbar.Controls.AddRange([Row(desk, mode, name, appointment, submit, reset, reopen),
            Row(batch, expand, progress), Row(receipt, notice)]);
        Controls.Add(toolbar);
        desk.SelectedIndex = ReceptionDeskStore.LastDesk(host) == "B" ? 1 : 0;
        desk.SelectedIndexChanged += (_, _) => OpenDesk();
        reopen.Click += (_, _) => OpenDesk();
        expand.Click += (_, _) =>
        {
            expand.Visible = false;
            detail.Stack.Controls.Add(toolbar);
            detail.Stack.Controls.SetChildIndex(toolbar, 0);
            try { detail.ShowDialog(FindForm()); }
            finally
            {
                if (!IsDisposed) { Controls.Add(toolbar); expand.Visible = true; }
            }
        };
        mode.SelectedIndexChanged += (_, _) =>
        {
            if (loading) return;
            selected = null;
            SetBirth(null);
            detail.Selected.Text = "Chưa chọn mã bệnh nhân";
            name.Clear();
            notice.Text = mode.SelectedIndex == 1 ? "Mở màn hình đầy đủ để tra cứu và chọn bệnh nhân." : "";
            EnableActions();
        };
        appointment.CheckedChanged += (_, _) =>
        {
            if (!loading && appointment.Checked) detail.Schedule.Value = DateTime.Now;
            UpdatePreview();
        };
        detail.Schedule.ValueChanged += (_, _) => UpdatePreview();
        detail.Query.TextChanged += (_, _) => detail.Candidates.Items.Clear();
        detail.Search.Click += async (_, _) => await Run(async _ =>
        {
            detail.Candidates.Items.Clear();
            var result = await gateway.SearchPatientsAsync(detail.Query.Text.Trim());
            if (IsDisposed) return;
            if (result is PatientMatches matches)
            {
                foreach (var p in matches.Patients)
                    detail.Candidates.Items.Add(new ListViewItem(new[] { p.PatientNumber.ToString(), p.FullName,
                        p.BirthDate?.ToString("dd/MM/yyyy") ?? "—", p.ActiveTicket?.ToString() ?? "—",
                        p.PendingOrder ?? "—" }) { Tag = p });
                notice.Text = "Chọn bệnh nhân theo mã.";
            }
            else Receive(result);
        });
        detail.SelectPatient.Click += (_, _) =>
        {
            if (detail.Candidates.SelectedItems.Count != 1 ||
                detail.Candidates.SelectedItems[0].Tag is not PatientMatch p) return;
            mode.SelectedIndex = 1;
            selected = p.PatientNumber;
            detail.Selected.Text = $"Mã bệnh nhân {selected}";
            name.Text = p.FullName;
            SetBirth(p.BirthDate);
            notice.Text = "";
        };
        reset.Click += (_, _) =>
        {
            correcting = active?.State.SingleEntry?.RequestId;
            notice.Text = "Sửa thông tin rồi bấm Đăng ký để gửi yêu cầu mới.";
            EnableActions();
            name.Focus();
        };
        submit.Click += async (_, _) => await Run(c =>
        {
            if (c.State.SingleEntry is { Status: RegistrationStatus.Pending } e) return c.RetryAsync(e.RequestId);
            if (mode.SelectedIndex == 1 && selected is null)
                throw new InvalidOperationException("Tìm và chọn mã bệnh nhân để tái khám.");
            return c.SubmitAsync(name.Text, selected, detail.Birth.Checked ? DateOnly.FromDateTime(detail.Birth.Value) : null,
                appointment.Checked ? new DateTimeOffset(detail.Schedule.Value) : null, correcting);
        });
        batch.Click += async (_, _) => await Run(c => c.BatchAsync());
        detail.Retry.Click += async (_, _) => await Run(c => c.RetryAsync(Chosen(detail.Pending)));
        detail.Correct.Click += async (_, _) => await Run(c => c.CorrectBatchAsync(Chosen(detail.Rejected), detail.Correction.Text));
        EnableActions();
    }

    static Guid Chosen(ListView list) => list.SelectedItems.Count == 1 && list.SelectedItems[0].Tag is Guid id
        ? id : throw new InvalidOperationException("Hãy chọn một mục trong lô.");

    public void OpenDesk()
    {
        if (IsDisposed || running) return;
        active?.Dispose();
        active = null;
        correcting = displayed = null;
        Restore(null);
        detail.ShowDesk(null);
        detail.Query.Clear();
        detail.Candidates.Items.Clear();
        detail.Correction.Clear();
        progress.Text = receipt.Text = notice.Text = "";
        try
        {
            active = new(new ReceptionDeskStore(host, desk.SelectedIndex == 0 ? "A" : "B"), gateway);
            active.Changed += Render;
            active.Received += Receive;
            Render();
            Resume();
        }
        catch (DeskStorageException e) { Block(e); }
    }

    void Block(DeskStorageException e)
    {
        active?.Dispose();
        active = null;
        notice.Text = e.Message;
        EnableActions();
        // Keep the other room tabs usable if another client owns this reception desk.
    }

    public void Snapshot(Ticket[] queue)
    {
        detail.ShowQueue(queue);
        Resume();
    }

    void Resume()
    {
        if (running || active is null) return;
        var state = active.State;
        if (state.SingleEntry is { Status: RegistrationStatus.Pending }
            || state.Batch?.Entries.Any(e => e.Status == RegistrationStatus.Pending) == true)
            _ = Run(c => c.ResumeAsync());
    }

    async Task Run(Func<ReceptionCoordinator, Task> action)
    {
        if (running || active is null || IsDisposed) return;
        running = true;
        EnableActions();
        try { await action(active); }
        catch (DeskStorageException e) { if (!IsDisposed) Block(e); }
        catch (Exception e) { if (!IsDisposed) notice.Text = e.Message; }
        finally
        {
            running = false;
            if (!IsDisposed) EnableActions();
        }
    }

    void Receive(ReceptionOutcome outcome)
    {
        if (IsDisposed) return;
        switch (outcome)
        {
            case Confirmed ok: notice.Text = ok.Message ?? $"Đã cấp phiếu {ok.TicketNumber}"; break;
            case DefinitiveRejection no:
                notice.Text = "Bị từ chối • " + no.Reason + (no.ExistingTicket is long n ? $" • Phiếu đang mở {n}" : "");
                break;
            case TransportUncertain lost: notice.Text = lost.Detail; break;
        }
    }

    void SetBirth(DateOnly? birth)
    {
        detail.Birth.Value = birth?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Today;
        detail.Birth.Checked = birth.HasValue;
    }

    void Restore(DeskRegistrationEntry? e)
    {
        loading = true;
        mode.SelectedIndex = e?.Mode == RegistrationMode.Returning ? 1 : 0;
        name.Text = e?.FullName ?? "";
        selected = e?.PatientNumber;
        detail.Selected.Text = selected is not null ? $"Mã bệnh nhân {selected}" : "Chưa chọn mã bệnh nhân";
        SetBirth(e?.BirthDate);
        detail.Schedule.Value = e?.ScheduledAt?.LocalDateTime ?? DateTime.Now;
        appointment.Checked = e?.ScheduledAt.HasValue == true;
        loading = false;
    }

    void Render()
    {
        if (IsDisposed || active is null) return;
        var state = active.State;
        var single = state.SingleEntry;
        if (single != null && (displayed != single.RequestId || displayedStatus != single.Status))
        {
            displayed = single.RequestId;
            displayedStatus = single.Status;
            correcting = null;
            Restore(single.Status == RegistrationStatus.Confirmed ? null : single);
        }
        notice.Text = single?.Status switch
        {
            RegistrationStatus.Pending => "Chờ xác nhận • " + Error(single),
            RegistrationStatus.Rejected => "Bị từ chối • " + Error(single),
            _ => ""
        };
        receipt.Text = state.ConfirmedHistory.LastOrDefault() is { } h ? $"Đã xác nhận phiếu {h.Ticket}" : "";
        var entries = state.Batch?.Entries ?? [];
        int Count(RegistrationStatus status) => entries.Count(e => e.Status == status);
        progress.Text = $"Đã xác nhận: {Count(RegistrationStatus.Confirmed)}/10 • Chờ xác nhận: {Count(RegistrationStatus.Pending)} • Bị từ chối: {Count(RegistrationStatus.Rejected)}";
        detail.ShowDesk(state);
        EnableActions();
    }

    void EnableActions()
    {
        var single = active?.State.SingleEntry;
        bool pending = single?.Status == RegistrationStatus.Pending;
        bool rejected = single?.Status == RegistrationStatus.Rejected;
        bool ready = active != null && !running;
        bool edit = ready && !pending;
        desk.Enabled = !running;
        reopen.Visible = active is null;
        mode.Enabled = appointment.Enabled = detail.Query.Enabled = detail.Search.Enabled = detail.SelectPatient.Enabled =
            detail.Candidates.Enabled = edit;
        name.Enabled = detail.Birth.Enabled = edit && mode.SelectedIndex == 0;
        submit.Text = pending ? "Gửi lại" : "Đăng ký";
        reset.Enabled = ready && rejected;
        submit.Enabled = ready && (!rejected || correcting.HasValue);
        var entries = active?.State.Batch?.Entries ?? [];
        bool unfinished = entries.Any(e => e.Status == RegistrationStatus.Pending);
        batch.Enabled = ready && (unfinished || entries.All(e => e.Status == RegistrationStatus.Confirmed));
        batch.Text = unfinished ? "Tiếp tục lô 10 bệnh nhân" : "Đăng ký 10 bệnh nhân";
        detail.Retry.Enabled = ready && unfinished;
        detail.Correct.Enabled = ready && entries.Any(e => e.Status == RegistrationStatus.Rejected);
        UpdatePreview();
    }

    public void UpdatePreview()
    {
        detail.Schedule.Enabled = appointment.Enabled && appointment.Checked;
        bool eligible = active?.State.SingleEntry is { Status: RegistrationStatus.Pending } e
            ? e.LegacyAppointmentFlag : ReceptionCoordinator.Eligible(detail.Schedule.Value, DateTimeOffset.Now);
        detail.Preview.Text = !appointment.Checked ? "Không hẹn" : eligible ? "Trong ±15 phút" : "Ngoài ±15 phút";
        appointment.Text = !appointment.Checked ? "Có hẹn" : eligible ? "Hẹn ±15′ (máy quầy)" : "Ngoài ±15′ (máy quầy)";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            active?.Dispose();
            detail.Dispose();
        }
        base.Dispose(disposing);
    }
}

public record ReceptionPosition(int Room, long Ticket, string Name, string State, int? Position);

public static class ReceptionRoomProjector
{
    public static IEnumerable<ReceptionPosition> Project(IEnumerable<Ticket> queue)
    {

        foreach (var t in queue)
        {
            var (room, state, waiting) = t.State switch
            {
                VisitStatus.Waiting1 => (1, t.Appointment ? "Chờ khám • Có hẹn" : "Chờ khám", true),
                VisitStatus.Returned1 or "Return1" or "Returning1" => (1, "Chờ khám lại", true),
                VisitStatus.Consulting1 or "Consulting" or "Serving1" => (1, "Đang khám", false),
                VisitStatus.Waiting2 => (2, "Chờ đo", true),
                VisitStatus.InService2 or "Hearing" or "Serving2" => (2, "Đang đo", false),
                VisitStatus.Waiting3 => (3, "Chờ nội soi", true),
                VisitStatus.InService3 or "Endoscopy" or "Serving3" => (3, "Đang nội soi", false),
                VisitStatus.PharmacyReady => (4, "Thuốc đã sẵn sàng", true),
                "Waiting4" or VisitStatus.WaitingPharmacy => (4, "Chờ thuốc", true),
                VisitStatus.PharmacyCalled or "Pharmacy" or "Serving4" => (4, "Đang cấp thuốc", false),
                VisitStatus.Discharged => (0, "Đã hoàn tất", false),
                _ => (0, $"Chưa phân phòng • {t.State}", false)
            };
            yield return new(room, t.Number, t.Name, state, waiting ? t.ProjectedPosition : null);
        }
    }
}

sealed class ReceptionRoomView : Form
{
    internal static Button ActionButton(string text) => new() { Text = text, AutoSize = true, Margin = new(2, 0, 2, 0) };
    internal static Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new(4, 5, 4, 3) };
    internal static FlowLayoutPanel Row(params Control[] children)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new(0) };
        row.Controls.AddRange(children);
        return row;
    }

    internal readonly FlowLayoutPanel Stack = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
        AutoScroll = true, WrapContents = false, Padding = new(8) };
    internal readonly TextBox Query = new() { PlaceholderText = "Tìm mã BN / họ tên", Width = 190 };
    internal readonly Button Search = ActionButton("Tìm bệnh nhân");
    internal readonly Button SelectPatient = ActionButton("Chọn mã bệnh nhân");
    internal readonly Label Selected = Caption("Chưa chọn mã bệnh nhân");
    internal readonly ListView Candidates = List(("Mã BN", 100), ("Họ tên", 260), ("Ngày sinh", 120),
        ("Phiếu đang mở", 140), ("Chỉ định chờ", 180));
    internal readonly DateTimePicker Birth = new() { Format = DateTimePickerFormat.Short,
        ShowCheckBox = true, Checked = false, Width = 145, MaxDate = DateTime.Today };
    internal readonly DateTimePicker Schedule = new() { Format = DateTimePickerFormat.Custom,
        CustomFormat = "dd/MM/yyyy HH:mm:ss", Width = 190 };
    internal readonly Label Preview = Caption("");
    internal readonly ListView Pending = List(("Họ tên", 250), ("Lần gửi", 75), ("Tình trạng", 500));
    internal readonly ListView Rejected = List(("Họ tên", 250), ("Lý do từ chối", 575));
    internal readonly Button Retry = ActionButton("Gửi lại mục đã chọn");
    internal readonly TextBox Correction = new() { PlaceholderText = "Họ tên đã sửa", Width = 230 };
    internal readonly Button Correct = ActionButton("Gửi đăng ký đã sửa");
    readonly ListView receipts = List(("Số phiếu", 110), ("Họ tên", 400), ("Quầy / Lô", 290));
    readonly ListView[] rooms = Enumerable.Range(0, 5).Select(_ =>
        List(("Phiếu", 90), ("Họ tên", 300), ("Trạng thái", 270), ("Thứ tự dự kiến", 150))).ToArray();

    static ListView List(params (string Name, int Width)[] columns)
    {
        var view = new ListView { Width = 860, Height = 100, View = View.Details, FullRowSelect = true,
            HideSelection = false, MultiSelect = false };
        foreach (var (name, width) in columns) view.Columns.Add(name, width);
        return view;
    }

    public ReceptionRoomView()
    {
        Text = "Nhận bệnh • Chi tiết quầy và trạng thái phòng";
        StartPosition = FormStartPosition.CenterParent;
        Size = new(960, 750);
        Controls.Add(Stack);
        var tabs = new TabControl { Width = 878, Height = 320 };
        void AddTab(string title, params Control[] children)
        {
            var page = new TabPage(title);
            var body = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true,
                FlowDirection = FlowDirection.TopDown, WrapContents = false };
            body.Controls.AddRange(children);
            page.Controls.Add(body);
            tabs.TabPages.Add(page);
        }
        receipts.Height = 260;
        AddTab("Phiếu đã xác nhận", receipts);
        AddTab("Lô • Chờ xác nhận", Pending, Retry);
        AddTab("Lô • Bị từ chối", Rejected, Row(Correction, Correct));
        string[] names = ["Khác", "P1 • Khám", "P2 • Thính lực", "P3 • Nội soi", "P4 • Quầy thuốc"];
        foreach (var i in new[] { 1, 2, 3, 4, 0 })
        {
            rooms[i].Height = 230;
            AddTab(names[i], Caption(i == 1
                ? "Thứ tự dự kiến theo lượt gọi phòng 1."
                : "Thứ tự dự kiến theo danh sách máy chủ."), rooms[i]);
        }
        Stack.Controls.AddRange([Row(Caption("Ngày sinh"), Birth, Caption("Giờ hẹn"), Schedule, Preview),
            Caption("Giờ máy quầy chỉ để tham khảo. Máy chủ xét khung ±15 phút khi đăng ký."),
            Row(Query, Search, SelectPatient, Selected), Candidates, tabs]);
        Rejected.SelectedIndexChanged += (_, _) =>
        {
            if (Rejected.SelectedItems.Count == 1) Correction.Text = Rejected.SelectedItems[0].Text;
        };
    }

    public void ShowQueue(Ticket[] queue)
    {
        foreach (var list in rooms) list.Items.Clear();
        foreach (var p in ReceptionRoomProjector.Project(queue))
            rooms[p.Room].Items.Add(new ListViewItem(new[] { p.Ticket.ToString(), p.Name, p.State, p.Position?.ToString() ?? "—" }));
    }

    public static string Error(DeskRegistrationEntry e) => e.LastError +
        (e.ExistingTicket is long n ? $" • Phiếu đang mở {n}" : "");

    public void ShowDesk(DeskState? state)
    {
        receipts.Items.Clear();
        Pending.Items.Clear();
        Rejected.Items.Clear();
        if (state is null) return;
        foreach (var h in state.ConfirmedHistory.Reverse())
            receipts.Items.Add(new ListViewItem(new[] { h.Ticket.ToString(), h.FullName, h.Label }));
        foreach (var e in state.Batch?.Entries ?? [])
        {
            if (e.Status == RegistrationStatus.Pending)
                Pending.Items.Add(new ListViewItem(new[] { e.FullName, e.AttemptCount.ToString(), e.LastError ?? "Chờ xác nhận" }) { Tag = e.RequestId });
            if (e.Status == RegistrationStatus.Rejected)
                Rejected.Items.Add(new ListViewItem(new[] { e.FullName, Error(e) }) { Tag = e.RequestId });
        }
    }
}

public sealed class ReceptionCoordinator : IDisposable
{
    readonly ReceptionDeskStore store;
    readonly IReceptionGateway gateway;
    readonly object sync = new();
    readonly Dictionary<Guid, SemaphoreSlim> attempts = [];
    bool closed;
    public DeskState State { get { lock (sync) return store.State; } }
    public event Action? Changed;
    public event Action<ReceptionOutcome>? Received;

    public ReceptionCoordinator(ReceptionDeskStore store, IReceptionGateway gateway)
    {
        if (store.State.ServerScope != gateway.ServerScope)
            throw new DeskStorageException("Máy chủ không khớp với dữ liệu quầy.");
        this.store = store;
        this.gateway = gateway;
    }

    public static bool Eligible(DateTimeOffset? scheduled, DateTimeOffset now) =>
        scheduled.HasValue && (scheduled.Value - now).Duration() <= TimeSpan.FromMinutes(15);

    static DeskRegistrationEntry Create(string name, string? patient, DateOnly? birth, DateTimeOffset? scheduled)
    {
        var now = DateTimeOffset.UtcNow;
        name = string.Join(" ", name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (name.Length == 0) throw new ArgumentException("Vui lòng nhập họ tên.");
        return new(Guid.NewGuid(), patient is not null ? RegistrationMode.Returning : RegistrationMode.New,
            patient, name, birth, scheduled, Eligible(scheduled, now), RegistrationStatus.Pending,
            null, null, null, 0, now, false);
    }

    public Task SubmitAsync(string name, string? patient = null, DateOnly? birth = null,
        DateTimeOffset? scheduled = null, Guid? correctionOf = null)
    {
        Guid id;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (State.SingleEntry is { Status: RegistrationStatus.Pending } pending) id = pending.RequestId;
            else
            {
                Guid? rejected = State.SingleEntry is { Status: RegistrationStatus.Rejected } old ? old.RequestId : null;
                if (correctionOf != rejected) throw new InvalidOperationException("Chọn Bỏ qua / Sửa mới trước khi gửi.");
                var entry = Create(name, patient, birth, scheduled);
                store.Save(State with { SingleEntry = entry });
                id = entry.RequestId;
            }
        }
        return RetryAsync(id);
    }

    public Task BatchAsync()
    {
        Guid[] ids;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (State.Batch is null || State.Batch.Entries.All(e => e.Status == RegistrationStatus.Confirmed))
            {
                var tag = Guid.NewGuid();
                var entries = Enumerable.Range(1, 10).Select(i =>
                    Create($"BN Mẫu {State.DeskCode}-{i:00} {tag.ToString("N")[..8]}", null, null, null)).ToArray();
                store.Save(State with { Batch = new(tag, DateTimeOffset.UtcNow, entries) });
            }
            ids = PendingBatch();
        }
        Changed?.Invoke();
        return SendSequence(ids);
    }

    public Task CorrectBatchAsync(Guid rejectedId, string name)
    {
        DeskRegistrationEntry replacement;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var old = State.Batch?.Entries.SingleOrDefault(e => e.RequestId == rejectedId);
            if (old?.Status != RegistrationStatus.Rejected) throw new InvalidOperationException("Chỉ sửa mục bị từ chối.");
            replacement = Create(name, null, old.BirthDate, old.ScheduledAt);
            SaveEntry(rejectedId, replacement);
        }
        return RetryAsync(replacement.RequestId);
    }

    static bool Automatic(DeskRegistrationEntry e) => e.Status == RegistrationStatus.Pending;
    Guid[] PendingBatch() => State.Batch?.Entries.Where(Automatic).Select(e => e.RequestId).ToArray() ?? [];

    public Task ResumeAsync()
    {
        Guid[] ids;
        lock (sync)
        {
            ids = PendingBatch();
            if (State.SingleEntry is { } one && Automatic(one)) ids = [one.RequestId, .. ids];
        }
        return SendSequence(ids);
    }

    async Task SendSequence(Guid[] ids)
    {
        foreach (var id in ids)
        {
            lock (sync) if (closed) return;
            if (await AttemptAsync(id, true) is TransportUncertain) break;
        }
    }

    void SaveEntry(Guid original, DeskRegistrationEntry entry)
    {
        var next = State;
        bool single = next.SingleEntry?.RequestId == original;
        if (single) next = next with { SingleEntry = entry };
        else
        {
            var batch = next.Batch!;
            next = next with { Batch = batch with
            {
                Entries = batch.Entries.Select(e => e.RequestId == original ? entry : e).ToArray()
            }};
        }
        if (entry.ConfirmedTicket is long n)
        {
            string label = $"Quầy {next.DeskCode} • " + (single ? "Đơn" : $"Lô {next.Batch!.BatchId.ToString("N")[..8]}");
            next = next with { ConfirmedHistory = [.. next.ConfirmedHistory, new(n, entry.FullName, entry.RequestId, label)] };
        }
        store.Save(next);
    }

    public Task<ReceptionOutcome?> RetryAsync(Guid id) => AttemptAsync(id, false);

    async Task<ReceptionOutcome?> AttemptAsync(Guid id, bool automatic)
    {
        SemaphoreSlim gate;
        DeskRegistrationEntry entry;
        lock (sync)
        {
            if (closed) return null;
            var current = State.SingleEntry?.RequestId == id ? State.SingleEntry :
                State.Batch?.Entries.SingleOrDefault(e => e.RequestId == id);
            if (current?.Status != RegistrationStatus.Pending || (automatic && !Automatic(current))) return null;
            if (!attempts.TryGetValue(id, out var existing)) attempts[id] = gate = new(1, 1);
            else gate = existing;
            if (!gate.Wait(0)) return null;
            entry = current with { AttemptCount = current.AttemptCount + 1, UpdatedAtUtc = DateTimeOffset.UtcNow };
        }
        try
        {
            lock (sync)
            {
                if (closed) return null;
                SaveEntry(id, entry);
            }
            Changed?.Invoke();
            var result = await gateway.RegisterAsync(entry);
            lock (sync)
            {
                if (closed) return null;
                var updated = result switch
                {
                    Confirmed ok => entry with { Status = RegistrationStatus.Confirmed, ConfirmedTicket = ok.TicketNumber,
                        AwaitingIntegration = false, LastError = null },
                    DefinitiveRejection no => entry with { Status = RegistrationStatus.Rejected, LastError = no.Reason,
                        AwaitingIntegration = false, ExistingTicket = no.ExistingTicket },
                    TransportUncertain lost => entry with { LastError = lost.Detail, AwaitingIntegration = false },
                    _ => throw new InvalidOperationException("Phản hồi đăng ký không hợp lệ.")
                };
                SaveEntry(id, updated with { UpdatedAtUtc = DateTimeOffset.UtcNow });
            }
            Changed?.Invoke();
            Received?.Invoke(result);
            return result;
        }
        finally
        {
            lock (sync)
            {
                gate.Release();
                attempts.Remove(id);
                gate.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            closed = true;
            store.Dispose();
        }
    }
}

public enum RegistrationMode { New, Returning }
public enum RegistrationStatus { Pending, Confirmed, Rejected }

public record DeskRegistrationEntry(Guid RequestId, RegistrationMode Mode, string? PatientNumber,
    string FullName, DateOnly? BirthDate, DateTimeOffset? ScheduledAt, bool LegacyAppointmentFlag,
    RegistrationStatus Status, long? ConfirmedTicket, string? LastError, long? ExistingTicket,
    int AttemptCount, DateTimeOffset UpdatedAtUtc, bool AwaitingIntegration);

public record DeskBatch(Guid BatchId, DateTimeOffset CreatedAtUtc, DeskRegistrationEntry[] Entries);
public record DeskConfirmation(long Ticket, string FullName, Guid RequestId, string Label);
public record DeskState(string ServerScope, string DeskCode, DeskRegistrationEntry? SingleEntry,
    DeskBatch? Batch, DeskConfirmation[] ConfirmedHistory);

public sealed class DeskStorageException(string message, Exception? cause = null) : IOException(message, cause);

public sealed class ReceptionDeskStore : IDisposable
{
    static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(null, false) }
    };

    readonly FileStream writer;
    readonly string path;
    public DeskState State { get; private set; }

    static string DirectoryFor(string host, string? root) => Path.Combine(root ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NetworkingLab6", "Reception"), Uri.EscapeDataString($"{host}:5050"));

    static DeskStorageException Failure(Exception e) =>
        new($"Không thể đọc hoặc lưu dữ liệu quầy. Đã chặn gửi. {e.Message}", e);

    public static string LastDesk(string host, string? root = null)
    {
        try { return File.ReadAllText(Path.Combine(DirectoryFor(host, root), "last.txt")) == "B" ? "B" : "A"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "A"; }
    }

    public ReceptionDeskStore(string host, string code, string? root = null)
    {
        if (code is not ("A" or "B")) throw new ArgumentException(nameof(code));
        string folder = DirectoryFor(host, root);
        path = Path.Combine(folder, $"desk-{code}.json");
        try
        {
            Directory.CreateDirectory(folder);
            writer = new(Path.ChangeExtension(path, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        }
        catch (IOException e) when ((e.HResult & 65535) is 32 or 33)
        {
            throw new DeskStorageException($"Quầy {code} đang mở ở cửa sổ khác. Hãy đóng cửa sổ đó hoặc đổi quầy.", e);
        }
        catch (Exception e) { throw Failure(e); }

        try
        {
            var scope = $"{host}:5050";
            try
            {
                using var input = File.OpenRead(path);
                State = JsonSerializer.Deserialize<DeskState>(input, Json) ?? throw new InvalidDataException();
                if (State.ServerScope != scope || State.DeskCode != code)
                    throw new InvalidDataException("Sai máy chủ hoặc mã quầy.");
                Validate(State);
            }
            catch (FileNotFoundException) { State = new(scope, code, null, null, []); }
            try { File.WriteAllText(Path.Combine(folder, "last.txt"), code); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Preference only. */ }
        }
        catch (Exception e)
        {
            writer.Dispose();
            throw Failure(e);
        }
    }

    static void Validate(DeskState state)
    {
        if (state.Batch is { } batch && (batch.BatchId == Guid.Empty || batch.Entries.Length != 10))
            throw new InvalidDataException("Lô đăng ký không hợp lệ.");
        var receipts = state.ConfirmedHistory.ToDictionary(x => x.RequestId);
        if (receipts.Values.Any(x => x.RequestId == Guid.Empty || x.Ticket <= 0 || string.IsNullOrWhiteSpace(x.FullName)))
            throw new InvalidDataException("Lịch sử không hợp lệ.");
        HashSet<Guid> ids = [];
        if (state.Batch?.Entries.Any(e => e is null) == true) throw new InvalidDataException("Thiếu bản ghi.");
        foreach (var e in (state.Batch?.Entries ?? []).Cast<DeskRegistrationEntry?>().Append(state.SingleEntry))
        {
            if (e is null) continue;
            bool confirmed = e.Status == RegistrationStatus.Confirmed;
            if (!Enum.IsDefined(e.Status) || !Enum.IsDefined(e.Mode)
                || e.RequestId == Guid.Empty || !ids.Add(e.RequestId) || string.IsNullOrWhiteSpace(e.FullName)
                || e.AttemptCount < 0 || (e.Mode == RegistrationMode.Returning
                    ? string.IsNullOrWhiteSpace(e.PatientNumber) : e.PatientNumber is not null)
                || e.BirthDate is { } birth && (birth.Year < 1753 || birth > DateOnly.FromDateTime(DateTime.Today))
                || e.ScheduledAt is { } time && time.LocalDateTime.Year is < 1753 or > 9998
                || (e.ScheduledAt is null && e.LegacyAppointmentFlag)
                || confirmed != e.ConfirmedTicket.HasValue || confirmed != receipts.ContainsKey(e.RequestId)
                || confirmed && receipts[e.RequestId].Ticket != e.ConfirmedTicket
                || e.AwaitingIntegration && e.Status != RegistrationStatus.Pending)
                throw new InvalidDataException("Bản ghi đăng ký không hợp lệ.");
        }
    }

    internal void Save(DeskState next)
    {
        string temp = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            if (!writer.CanWrite || next.ServerScope != State.ServerScope || next.DeskCode != State.DeskCode)
                throw new InvalidOperationException("Quầy đã đóng hoặc không khớp.");
            Validate(next);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, next, Json);
                output.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
            State = next;
        }
        catch (Exception e)
        {
            try { File.Delete(temp); } catch (Exception) { /* Keep the original storage error. */ }
            throw Failure(e);
        }
    }

    public void Dispose() => writer.Dispose();
}

public abstract record ReceptionOutcome;
public record Confirmed(long TicketNumber, Ticket[] Queue, string? Message = null) : ReceptionOutcome;
public record DefinitiveRejection(string Reason, long? ExistingTicket, Ticket[] Queue) : ReceptionOutcome;
public record TransportUncertain(string Detail) : ReceptionOutcome;
public record ReceptionSnapshot(Ticket[] Queue, string? NextP1Lane = null) : ReceptionOutcome;
public record PatientMatches(PatientMatch[] Patients) : ReceptionOutcome;

public interface IReceptionGateway
{
    string ServerScope { get; }
    Task<ReceptionOutcome> RegisterAsync(DeskRegistrationEntry entry);
    Task<ReceptionOutcome> FetchSnapshotAsync();
    Task<ReceptionOutcome> SearchPatientsAsync(string query);
}

public sealed class TcpReceptionGateway(string host, Func<Request, Task<Reply>> send) : IReceptionGateway
{
    public string ServerScope => $"{host}:5050";
    public Task<ReceptionOutcome> SearchPatientsAsync(string query) =>
        Exchange(new(Guid.NewGuid(), Actions.LookupPatient, query));

    public Task<ReceptionOutcome> FetchSnapshotAsync() => Exchange(new(Guid.NewGuid(), Actions.Snapshot));

    public Task<ReceptionOutcome> RegisterAsync(DeskRegistrationEntry entry) =>
        Exchange(new(entry.RequestId, Actions.Register, entry.FullName,
            PatientId: entry.PatientNumber, AppointmentTime: entry.ScheduledAt?.ToString("O"),
            BirthDate: entry.BirthDate?.ToString("yyyy-MM-dd")));

    async Task<ReceptionOutcome> Exchange(Request request)
    {
        try
        {
            var reply = await send(request);
            if (reply.Error is string error)
                return new DefinitiveRejection(error, reply.Number, reply.Queue);
            if (request.Action == Actions.LookupPatient)
                return new PatientMatches(JsonSerializer.Deserialize<PatientMatch[]>(reply.PayloadJson ?? "[]") ?? []);
            if (request.Action == Actions.Snapshot) return new ReceptionSnapshot(reply.Queue);
            return reply.Number is long n ? new Confirmed(n, reply.Queue, reply.Warning)
                : new TransportUncertain("Máy chủ chưa trả số phiếu.");
        }
        catch (Exception e) when (e is SocketException or TimeoutException or IOException or InvalidDataException
            or JsonException or ArgumentException or OperationCanceledException)
        {
            return new TransportUncertain($"Chưa nhận được phản hồi • {e.Message}");
        }
    }
}
