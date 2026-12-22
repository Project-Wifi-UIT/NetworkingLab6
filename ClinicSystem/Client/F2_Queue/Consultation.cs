using System.Text.Json;

namespace Clinic;

internal sealed record ConsultationCommand(Guid Id, string Action, long? TicketNumber = null, string? Notes = null,
    ConsultationPrescription? Prescription = null);
internal sealed record ConsultationResult(ConsultationSnapshot? Snapshot, string? Error = null);

internal interface IConsultationGateway
{
    Task<ConsultationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);
    // Transport failures throw. A server rejection returns Error. Always replay the same
    // command Id on retries; a successful reply contains the authoritative post-command snapshot.
    Task<ConsultationResult> ExecuteAsync(ConsultationCommand command, CancellationToken cancellationToken);
    Task<byte[]> DownloadImageAsync(string imageReference, CancellationToken cancellationToken);
}

partial class Dashboard
{
    private ConsultationForm? consultationForm;

    TabPage Consultation()
    {
        var page = new TabPage("P1 • Khám");
        var open = new Button { Text = "Mở phòng khám P1", AutoSize = true, Anchor = AnchorStyles.Left };
        var info = new Label { Text = "Gọi số, khám, chỉ định xét nghiệm, xem hồ sơ và kê toa", AutoSize = true };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(10) };
        bar.Controls.AddRange([open, info]);
        page.Controls.Add(bar);
        open.Click += (_, _) =>
        {
            if (consultationForm is { IsDisposed: false }) { consultationForm.Activate(); return; }
            consultationForm = new ConsultationForm(new ConsultationGateway(client));
            consultationForm.Show(this);
        };
        return page;
    }
}

internal sealed class ConsultationForm : Form
{
    private readonly IConsultationGateway gateway;
    private readonly CancellationTokenSource lifetime = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };
    private readonly DataGridView queue = CreateGrid();
    private readonly DataGridView history = CreateGrid();
    private readonly Label patientLabel = new() { Text = "Chưa có bệnh nhân đang khám", AutoSize = true };
    private readonly Label resultLabel = new() { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(8) };
    private readonly TextBox notes = new() { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
    private readonly TextBox medication = new() { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
    private readonly TextBox instructions = new() { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
    private readonly DateTimePicker followUp = new() { ShowCheckBox = true, Checked = false, Format = DateTimePickerFormat.Short };
    private readonly ComboBox referral = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    private readonly Button call = new() { Text = "Gọi bệnh nhân tiếp theo", AutoSize = true };
    private readonly Button save = new() { Text = "Lưu ghi chú khám", AutoSize = true };
    private readonly Button hearing = new() { Text = "Chỉ định đo thính lực", AutoSize = true };
    private readonly Button endoscopy = new() { Text = "Chỉ định nội soi", AutoSize = true };
    private readonly Button prescribe = new() { Text = "Lưu toa và chuyển P4", AutoSize = true };
    private readonly Button imageButton = new() { Text = "Mở ảnh kết quả", AutoSize = true };
    private readonly Button retry = new() { Text = "Gửi lại thao tác", AutoSize = true, Visible = false };
    private ConsultationPatient? current;
    private ConsultationHistory[] historyItems = [];
    private ConsultationCommand? pending;
    private bool busy;
    private bool refreshing;
    private int commandVersion;

    public ConsultationForm(IConsultationGateway gateway)
    {
        this.gateway = gateway;
        Text = "Phòng 1 • Khám tai mũi họng";
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(940, 680);
        Size = new Size(1150, 800);
        referral.Items.AddRange(["Không chỉ định", "Đo thính lực (P2)", "Nội soi (P3)"]);
        referral.SelectedIndex = 0;
        queue.Columns.Add("ticket", "Số thứ tự");
        queue.Columns.Add("patient", "Họ tên");
        queue.Columns.Add("lane", "Nhóm hàng chờ");
        queue.Columns.Add("position", "Vị trí dự kiến");
        history.Columns.Add("date", "Ngày thực hiện");
        history.Columns.Add("kind", "Loại kết quả");
        history.Columns.Add("description", "Nội dung");
        history.Columns.Add("image", "Ảnh");

        foreach (DataGridViewColumn column in queue.Columns) column.SortMode = DataGridViewColumnSortMode.NotSortable;
        foreach (DataGridViewColumn column in history.Columns) column.SortMode = DataGridViewColumnSortMode.NotSortable;

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, Size = new Size(1100, 700) };
        split.SplitterDistance = 410;
        var waitingPanel = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Padding = new Padding(10) };
        waitingPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        waitingPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        waitingPanel.Controls.Add(new Label { Text = "HÀNG CHỜ PHÒNG 1", AutoSize = true }, 0, 0);
        waitingPanel.Controls.Add(queue, 0, 1);
        split.Panel1.Controls.Add(waitingPanel);

        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(10) };
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 21));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 34));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(patientLabel, 0, 0);
        panel.Controls.Add(Buttons(call, save, retry), 0, 1);
        panel.Controls.Add(Group("Ghi chú và kết quả khám", notes), 0, 2);
        panel.Controls.Add(Buttons(hearing, endoscopy), 0, 3);
        panel.Controls.Add(Group("Lịch sử các lần khám và xét nghiệm", history), 0, 4);
        panel.Controls.Add(CreatePrescriptionPanel(), 0, 5);
        panel.Controls.Add(Buttons(imageButton, prescribe), 0, 6);
        split.Panel2.Controls.Add(panel);
        Controls.Add(split);
        Controls.Add(resultLabel);

        call.Click += async (_, _) => await SendCommand(new(Guid.NewGuid(), Actions.CallRoom1));
        save.Click += async (_, _) => await SendForCurrent(Actions.SaveExam, notes.Text);
        hearing.Click += async (_, _) => await Refer("ReferHearing");
        endoscopy.Click += async (_, _) => await Refer("ReferEndoscopy");
        prescribe.Click += async (_, _) => await Prescribe();
        imageButton.Click += async (_, _) => await OpenImage();
        retry.Click += async (_, _) => { if (pending is { } command) await SendCommand(command); };
        timer.Tick += async (_, _) => await RefreshSnapshot();
        Shown += async (_, _) =>
        {
            await RefreshSnapshot();
            if (!IsDisposed) timer.Start();
        };
        FormClosed += (_, _) => { timer.Dispose(); lifetime.Cancel(); lifetime.Dispose(); };
        UpdateButtons();
    }

    private Control CreatePrescriptionPanel()
    {
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4, Padding = new Padding(4) };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        fields.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        fields.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.Controls.Add(new Label { Text = "Thuốc / liều lượng", AutoSize = true }, 0, 0);
        fields.Controls.Add(medication, 1, 0);
        fields.Controls.Add(new Label { Text = "Hướng dẫn sử dụng", AutoSize = true }, 0, 1);
        fields.Controls.Add(instructions, 1, 1);
        fields.Controls.Add(new Label { Text = "Ngày tái khám", AutoSize = true }, 0, 2);
        fields.Controls.Add(followUp, 1, 2);
        fields.Controls.Add(new Label { Text = "Chỉ định lần sau", AutoSize = true }, 0, 3);
        fields.Controls.Add(referral, 1, 3);
        return Group("Kê toa thuốc", fields);
    }

    private sealed class BufferedGrid : DataGridView
    {
        public BufferedGrid() => DoubleBuffered = true;
    }

    private static DataGridView CreateGrid() => new BufferedGrid()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false, RowHeadersVisible = false
    };

    private static GroupBox Group(string title, Control child)
    {
        var group = new GroupBox { Text = title, Dock = DockStyle.Fill };
        group.Controls.Add(child);
        return group;
    }

    private static FlowLayoutPanel Buttons(params Control[] children)
    {
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        flow.Controls.AddRange(children);
        return flow;
    }

    private async Task RefreshSnapshot()
    {
        if (busy || refreshing || IsDisposed) return;
        refreshing = true;
        // A command may finish while an earlier poll is still in flight.
        int version = commandVersion;
        try
        {
            var snapshot = await gateway.GetSnapshotAsync(lifetime.Token);
            if (version == commandVersion && !IsDisposed) ApplySnapshot(snapshot);
        }
        catch (Exception ex)
        {
            if (version == commandVersion && !IsDisposed)
                SetStatus($"Không thể cập nhật phòng 1: {ex.Message}", true);
        }
        finally { refreshing = false; }
    }

    private async Task SendForCurrent(string action, string? examNotes = null)
    {
        if (current is { } patient) await SendCommand(new(Guid.NewGuid(), action, patient.TicketNumber, examNotes));
    }

    private async Task Refer(string action)
    {
        // The server also validates repeated tests, even if the UI knows the test is complete.
        await SendForCurrent(action, notes.Text);
    }

    private async Task Prescribe()
    {
        if (current is not { } patient) return;
        if (string.IsNullOrWhiteSpace(medication.Text) || string.IsNullOrWhiteSpace(instructions.Text))
        { SetStatus("Vui lòng nhập thuốc và hướng dẫn sử dụng.", true); return; }
        int? next = referral.SelectedIndex switch { 1 => 2, 2 => 3, _ => null };
        var draft = new ConsultationPrescription(medication.Text, instructions.Text,
            followUp.Checked ? DateOnly.FromDateTime(followUp.Value) : null, next);
        await SendCommand(new(Guid.NewGuid(), Actions.SavePrescription, patient.TicketNumber, notes.Text, draft));
    }

    private async Task SendCommand(ConsultationCommand command)
    {
        if (busy || IsDisposed || (pending is not null && pending.Id != command.Id)) return;
        commandVersion++;
        pending = command;
        busy = true;
        UpdateButtons();
        try
        {
            ConsultationResult reply = await gateway.ExecuteAsync(command, lifetime.Token);
            if (IsDisposed) return;
            if (reply.Error is { } error)
            {
                pending = null;
                SetStatus(error, true);
                return;
            }
            if (reply.Snapshot is null) throw new InvalidDataException("Phản hồi thiếu trạng thái phòng khám.");
            pending = null;
            ApplySnapshot(reply.Snapshot, forceNotes: true);
            SetStatus("Đã thực hiện thao tác.", false);
        }
        catch (Exception ex) when (!IsDisposed) { SetStatus($"Chưa nhận được xác nhận. Hãy gửi lại thao tác: {ex.Message}", true); }
        catch (Exception) when (IsDisposed) { }
        finally { busy = false; if (!IsDisposed) UpdateButtons(); }
    }

    private void UpdateQueue(ConsultationPatient[] waiting)
    {
        // Keep the grid, selection and scroll position intact during routine polls.
        int index = 0;
        foreach (var item in waiting.OrderBy(v => v.Position))
        {
            string position = item.Position?.ToString() ?? "";
            if (index == queue.Rows.Count)
                queue.Rows.Add(item.TicketNumber, item.Name, item.Lane, position);
            else
            {
                var cells = queue.Rows[index].Cells;
                if (!Equals(cells[0].Value, item.TicketNumber)) cells[0].Value = item.TicketNumber;
                if (!Equals(cells[1].Value, item.Name)) cells[1].Value = item.Name;
                if (!Equals(cells[2].Value, item.Lane)) cells[2].Value = item.Lane;
                if (!Equals(cells[3].Value, position)) cells[3].Value = position;
            }
            index++;
        }
        while (queue.Rows.Count > index) queue.Rows.RemoveAt(queue.Rows.Count - 1);
    }

    private void ApplySnapshot(ConsultationSnapshot snapshot, bool forceNotes = false)
    {
        if (IsDisposed) return;
        bool patientChanged = current?.VisitId != snapshot.Current?.VisitId;
        current = snapshot.Current;
        UpdateQueue(snapshot.Waiting);
        patientLabel.Text = current is { } patient
            ? $"Đang khám: {patient.TicketNumber} • {patient.Name} | Thính lực: {(patient.HearingCompleted ? "Đã đo" : "Chưa đo")} | Nội soi: {(patient.EndoscopyCompleted ? "Đã soi" : "Chưa soi") }"
            : "Chưa có bệnh nhân đang khám";
        if (patientChanged || forceNotes) notes.Text = current?.ExamNotes ?? "";
        if (patientChanged) { medication.Clear(); instructions.Clear(); followUp.Checked = false; referral.SelectedIndex = 0; }
        var newHistory = snapshot.History.OrderByDescending(item => item.Date).ToArray();
        if (patientChanged || !newHistory.SequenceEqual(historyItems))
        {
            historyItems = newHistory;
            history.Rows.Clear();
            foreach (var item in historyItems)
                history.Rows.Add(item.Date.ToString("dd/MM/yyyy HH:mm"), item.Kind, item.Description, item.ImageReference is null ? "" : "Có ảnh");
        }
        UpdateButtons();
    }

    private async Task OpenImage()
    {
        if (busy || history.CurrentRow is not { } row || row.Index >= historyItems.Length) return;
        if (historyItems[row.Index].ImageReference is not { } reference) { SetStatus("Kết quả này không có ảnh.", true); return; }
        busy = true;
        UpdateButtons();
        try
        {
            var bytes = await gateway.DownloadImageAsync(reference, lifetime.Token);
            if (IsDisposed) return;
            using var stream = new MemoryStream(bytes);
            using var original = Image.FromStream(stream);
            var picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Image = new Bitmap(original) };
            var viewer = new Form { Text = "Ảnh kết quả xét nghiệm", Size = new Size(850, 650), StartPosition = FormStartPosition.CenterParent };
            viewer.Controls.Add(picture);
            viewer.FormClosed += (_, _) => picture.Image?.Dispose();
            viewer.Show(this);
        }
        catch (Exception ex) when (!IsDisposed) { SetStatus($"Không thể mở ảnh: {ex.Message}", true); }
        catch (Exception) when (IsDisposed) { }
        finally { busy = false; if (!IsDisposed) UpdateButtons(); }
    }

    private void UpdateButtons()
    {
        bool ready = !busy && pending is null;
        call.Enabled = ready && current is null;
        save.Enabled = hearing.Enabled = endoscopy.Enabled = prescribe.Enabled = ready && current is not null;
        notes.Enabled = medication.Enabled = instructions.Enabled = followUp.Enabled = referral.Enabled = ready && current is not null;
        imageButton.Enabled = ready && historyItems.Any(h => h.ImageReference is not null);
        retry.Visible = pending is not null;
        retry.Enabled = !busy && pending is not null;
    }

    private void SetStatus(string text, bool error)
    {
        if (IsDisposed) return;
        resultLabel.ForeColor = error ? Color.Firebrick : Color.DarkGreen;
        resultLabel.Text = text;
    }
}

internal sealed class ConsultationGateway(NetworkClient client) : IConsultationGateway
{
    public async Task<ConsultationSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        var reply = await client.SendOnceAsync(new(Guid.NewGuid(), Actions.GetHistory), ct);
        if (reply.Error is string error) throw new InvalidDataException(error);
        return JsonSerializer.Deserialize<ConsultationSnapshot>(reply.PayloadJson ?? "null")
            ?? throw new InvalidDataException("Thiếu hồ sơ khám.");
    }

    public async Task<ConsultationResult> ExecuteAsync(ConsultationCommand command, CancellationToken ct)
    {
        var room = command.Action switch { "ReferHearing" => "P2", "ReferEndoscopy" => "P3", _ => null };
        var request = new Request(command.Id, room == null ? command.Action : Actions.ReferTest,
            VisitNumber: command.TicketNumber, Room: room, Notes: command.Notes,
            PayloadJson: command.Prescription == null ? null : JsonSerializer.Serialize(command.Prescription));
        var reply = await client.SendWithRetryAsync(request, ct: ct);
        return reply.Error != null ? new(null, reply.Error) : new(await GetSnapshotAsync(ct));
    }

    public async Task<byte[]> DownloadImageAsync(string imageReference, CancellationToken ct)
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            await client.DownloadFileAsync(imageReference, path, ct: ct);
            return await File.ReadAllBytesAsync(path, ct);
        }
        finally { File.Delete(path); }
    }
}
