using static Clinic.ReceptionRoomView;

namespace Clinic;

partial class Dashboard
{
    TabPage Reception()
    {
        var page = new TabPage("Nhận bệnh") { AutoScroll = true };
        var panel = new ReceptionPanel(host, queue =>
        {
            if (IsDisposed) return;
            grid.DataSource = queue;
            status.Text = $"Đã kết nối • {queue.Length} lượt";
        });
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
    readonly Action<Ticket[]> publish;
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

    public ReceptionPanel(string host, Action<Ticket[]> publish)
    {
        this.host = host;
        this.publish = publish;
        gateway = new StarterTcpReceptionGateway(host);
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
            notice.Text = mode.SelectedIndex == 1 ? "Chờ tích hợp giao thức F1: tra cứu và đăng ký theo mã bệnh nhân." : "";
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
                detail.Candidates.SelectedItems[0].Tag is not ReceptionPatient p) return;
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
                throw new InvalidOperationException("Chờ tích hợp giao thức F1: tìm và chọn mã bệnh nhân để tái khám.");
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
        MessageBox.Show(FindForm(), e.Message, "Không mở được quầy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
        if (state.SingleEntry is { Status: RegistrationStatus.Pending, AwaitingIntegration: false }
            || state.Batch?.Entries.Any(e => e.Status == RegistrationStatus.Pending && !e.AwaitingIntegration) == true)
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
            case Confirmed ok: publish(ok.Queue); break;
            case DefinitiveRejection no:
                publish(no.Queue);
                notice.Text = "Bị từ chối • " + no.Reason + (no.ExistingTicket is long n ? $" • Phiếu đang mở {n}" : "");
                break;
            case PendingIntegration gap: notice.Text = "Chờ tích hợp giao thức F1: " + gap.MissingCapability; break;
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
