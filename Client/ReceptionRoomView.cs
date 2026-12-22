namespace Clinic;

public record ReceptionPosition(int Room, long Ticket, string Name, string State, int? Position);

public static class ReceptionRoomProjector
{
    // The starter snapshot has only display order. Never infer a rotation cursor from ticket numbers.
    public static IEnumerable<ReceptionPosition> Project(IEnumerable<Ticket> queue)
    {
        int[] counts = new int[5];
        foreach (var t in queue)
        {
            var (room, state, waiting) = t.State switch
            {
                "Waiting1" => (1, t.Appointment ? "Chờ khám • Có hẹn" : "Chờ khám", true),
                "Returned1" or "Return1" or "Returning1" => (1, "Chờ khám lại", true),
                "Consulting1" or "Consulting" or "Serving1" => (1, "Đang khám", false),
                "Waiting2" => (2, "Chờ đo", true),
                "InService2" or "Hearing" or "Serving2" => (2, "Đang đo", false),
                "Waiting3" => (3, "Chờ nội soi", true),
                "InService3" or "Endoscopy" or "Serving3" => (3, "Đang nội soi", false),
                "PharmacyReady" => (4, "Thuốc đã sẵn sàng", true),
                "Waiting4" or "WaitingPharmacy" => (4, "Chờ thuốc", true),
                "PharmacyCalled" or "Pharmacy" or "Serving4" => (4, "Đang cấp thuốc", false),
                "Discharged" => (0, "Đã hoàn tất", false),
                _ => (0, $"Chưa phân phòng • {t.State}", false)
            };
            yield return new(room, t.Number, t.Name, state, waiting ? ++counts[room] : null);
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
                ? "Theo thứ tự hiển thị • Chờ tích hợp F1/F2 để biết lượt luân phiên P1."
                : "Thứ tự dự kiến theo danh sách máy chủ."), rooms[i]);
        }
        Stack.Controls.AddRange([Row(Caption("Ngày sinh"), Birth, Caption("Giờ hẹn"), Schedule, Preview),
            Caption("±15 phút theo máy quầy • Chờ tích hợp F1 để gửi giờ hẹn và xét theo đồng hồ máy chủ."),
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
