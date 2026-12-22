namespace Clinic;

public sealed record PharmacyRowView(
    long SốPhiếu,
    string HọTên,
    string TrạngThái,
    string MãTrạngThái,
    string TómTắtToaThuốc,
    string NgàyTáiKhám,
    string ChỉĐịnhLầnSau);

// TODO(integration): Wire IPharmacyRoomClient to F1/F3 pharmacy queue and transition actions once merged.
public interface IPharmacyRoomClient
{
    Task<ClinicalClientActionResult<PharmacyRowView[]>> GetQueueAsync(
        bool includeDispensed,
        bool includeAllActiveVisits,
        CancellationToken ct = default);
    Task<ClinicalClientActionResult<string>> MarkReadyAsync(
        Guid requestId,
        long visitNumber,
        CancellationToken ct = default);
    Task<ClinicalClientActionResult<string>> CallPatientAsync(
        Guid requestId,
        long visitNumber,
        CancellationToken ct = default);
    Task<ClinicalClientActionResult<string>> DispenseAsync(
        Guid requestId,
        long visitNumber,
        CancellationToken ct = default);
}

internal sealed class TcpPharmacyRoomClient(string host) : IPharmacyRoomClient
{
    static readonly HashSet<string> PharmacyStates = new(StringComparer.Ordinal)
    {
        "WaitingPharmacy",
        "Ready",
        "CalledPharmacy",
        "Dispensed"
    };

    public async Task<ClinicalClientActionResult<PharmacyRowView[]>> GetQueueAsync(
        bool includeDispensed,
        bool includeAllActiveVisits,
        CancellationToken ct = default)
    {
        var res = await ClinicalWireHelper.SendRawAsync(host, new Request(Guid.NewGuid(), "Snapshot"), ct);
        if (!res.Success || res.Data == null)
            return new(false, null, res.Error ?? "Không thể tải danh sách quầy thuốc.", res.IsBusinessRejection);

        IEnumerable<Ticket> query = res.Data.Queue;
        if (includeAllActiveVisits)
        {
            query = query.Where(t => includeDispensed || t.State != "Dispensed");
        }
        else
        {
            query = query.Where(t => PharmacyStates.Contains(t.State) && (includeDispensed || t.State != "Dispensed"));
        }

        var rows = query
            .OrderBy(t => t.Number)
            .Select(t => new PharmacyRowView(
                SốPhiếu: t.Number,
                HọTên: t.Name,
                TrạngThái: ClinicalUiHelpers.GetStateVietnamese(t.State),
                MãTrạngThái: t.State,
                TómTắtToaThuốc: PharmacyStates.Contains(t.State) ? "(Chờ dữ liệu toa từ F1/F3)" : "Chưa có toa thuốc",
                NgàyTáiKhám: "—",
                ChỉĐịnhLầnSau: "—"))
            .ToArray();

        return new(true, rows, null);
    }

    public Task<ClinicalClientActionResult<string>> MarkReadyAsync(
        Guid requestId,
        long visitNumber,
        CancellationToken ct = default) =>
        Task.FromResult(new ClinicalClientActionResult<string>(
            false,
            null,
            $"Chưa kết nối API quầy thuốc (đang chờ F1/F3 tích hợp MarkPharmacyReady cho #{visitNumber}, mã: {requestId:D}).",
            IsBusinessRejection: true));

    public Task<ClinicalClientActionResult<string>> CallPatientAsync(
        Guid requestId,
        long visitNumber,
        CancellationToken ct = default) =>
        Task.FromResult(new ClinicalClientActionResult<string>(
            false,
            null,
            $"Chưa kết nối API quầy thuốc (đang chờ F1/F3 tích hợp CallPharmacy cho #{visitNumber}, mã: {requestId:D}).",
            IsBusinessRejection: true));

    public Task<ClinicalClientActionResult<string>> DispenseAsync(
        Guid requestId,
        long visitNumber,
        CancellationToken ct = default) =>
        Task.FromResult(new ClinicalClientActionResult<string>(
            false,
            null,
            $"Chưa kết nối API quầy thuốc (đang chờ F1/F3 tích hợp DispensePharmacy cho #{visitNumber}, mã: {requestId:D}).",
            IsBusinessRejection: true));
}

partial class Dashboard
{
    PharmacyRoomForm? pharmacyWindow;

    TabPage Pharmacy()
    {
        var page = new TabPage("P4 • Quầy thuốc");
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(10, 6, 10, 6),
            AutoSize = false
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var info = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true
        };
        var title = new Label
        {
            Text = "Phòng 4 • Quầy thuốc (FIFO • Soạn / Mời nhận / Phát thuốc)",
            Font = new Font(Font, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        };
        var summary = new Label
        {
            Text = "Chờ soạn: 0 • Mời nhận: 0 • Đang gọi: 0 • Cửa sổ P4: Chưa mở",
            AutoSize = true,
            Margin = new Padding(0)
        };
        info.Controls.AddRange([title, summary]);

        var openButton = new Button
        {
            Text = "Mở màn hình Quầy thuốc",
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Padding = new Padding(10, 6, 10, 6)
        };

        void UpdateSummary()
        {
            if (IsDisposed) return;
            var tickets = ClinicalUiHelpers.ExtractTickets(grid.DataSource);
            int waiting = tickets.Count(t => t.State == "WaitingPharmacy");
            int ready = tickets.Count(t => t.State == "Ready");
            int called = tickets.Count(t => t.State == "CalledPharmacy");
            string winState = pharmacyWindow is { IsDisposed: false } ? "Đang mở" : "Chưa mở";
            summary.Text = $"Chờ soạn: {waiting} • Mời nhận: {ready} • Đang gọi: {called} • Cửa sổ P4: {winState}";
        }

        openButton.Click += (_, _) =>
        {
            if (pharmacyWindow == null || pharmacyWindow.IsDisposed)
            {
                pharmacyWindow = new PharmacyRoomForm(host);
                pharmacyWindow.FormClosed += (_, _) => UpdateSummary();
                pharmacyWindow.Show(this);
            }
            else
            {
                pharmacyWindow.WindowState = FormWindowState.Normal;
                pharmacyWindow.BringToFront();
                pharmacyWindow.Focus();
            }
            UpdateSummary();
        };

        grid.DataSourceChanged += (_, _) => UpdateSummary();
        layout.Controls.Add(info, 0, 0);
        layout.Controls.Add(openButton, 1, 0);
        page.Controls.Add(layout);
        UpdateSummary();
        return page;
    }
}

public sealed class PharmacyRoomForm : Form
{
    readonly IPharmacyRoomClient client;
    readonly PendingRequestTracker requestTracker = new();
    readonly System.Windows.Forms.Timer refreshTimer = new() { Interval = 2500 };

    readonly DataGridView queueGrid = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        AllowUserToAddRows = false,
        RowHeadersVisible = false
    };
    readonly CheckBox includeDispensedCheckBox = new()
    {
        Text = "Hiển thị bệnh nhân đã phát thuốc (lịch sử)",
        AutoSize = true
    };
    readonly CheckBox includeAllActiveCheckBox = new()
    {
        Text = "Hiển thị tất cả lượt khám đang hoạt động (kiểm thử D7 chưa có toa)",
        AutoSize = true
    };
    readonly Button refreshButton = new() { Text = "Làm mới", AutoSize = true };
    readonly Button readyButton = new() { Text = "Đánh dấu sẵn sàng (Mời nhận thuốc)", AutoSize = true };
    readonly Button callButton = new() { Text = "Gọi số", AutoSize = true };
    readonly Button dispenseButton = new() { Text = "Xác nhận đã phát thuốc", AutoSize = true };
    readonly Label statusBanner = new()
    {
        Dock = DockStyle.Bottom,
        AutoSize = true,
        MinimumSize = new Size(0, 34),
        Padding = new Padding(10, 8, 10, 8)
    };

    PharmacyRowView[] currentRows = [];
    bool busy;

    public PharmacyRoomForm(string host, IPharmacyRoomClient? clientOverride = null)
    {
        client = clientOverride ?? new TcpPharmacyRoomClient(host);

        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"Phòng 4 • Quầy thuốc ({host})";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(960, 620);
        Size = new Size(1060, 660);

        BuildLayout();
        WireEvents();
        ClinicalUiHelpers.SetBanner(
            statusBanner,
            "Sẵn sàng • Mặc định ẩn bệnh nhân đã phát thuốc. Bật tùy chọn 'tất cả lượt khám' để kiểm thử từ chối D7.",
            ClinicalBannerKind.Info);
    }

    void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(10)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var filtersBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        filtersBar.Controls.AddRange([refreshButton, includeDispensedCheckBox, includeAllActiveCheckBox]);

        var actionsBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        actionsBar.Controls.AddRange([readyButton, callButton, dispenseButton]);

        var gridGroup = new GroupBox
        {
            Text = "Danh sách Quầy thuốc (FIFO: Chờ soạn thuốc → Mời đến lấy thuốc → Đang gọi nhận thuốc → Đã phát thuốc)",
            Dock = DockStyle.Fill,
            Padding = new Padding(8)
        };
        gridGroup.Controls.Add(queueGrid);

        root.Controls.Add(filtersBar, 0, 0);
        root.Controls.Add(actionsBar, 0, 1);
        root.Controls.Add(gridGroup, 0, 2);

        Controls.Add(root);
        Controls.Add(statusBanner);
    }

    void WireEvents()
    {
        Shown += async (_, _) =>
        {
            refreshTimer.Start();
            await RefreshQueueAsync();
        };
        refreshTimer.Tick += async (_, _) =>
        {
            if (!busy) await RefreshQueueAsync();
        };
        refreshButton.Click += async (_, _) => await RefreshQueueAsync();
        includeDispensedCheckBox.CheckedChanged += async (_, _) => await RefreshQueueAsync();
        includeAllActiveCheckBox.CheckedChanged += async (_, _) => await RefreshQueueAsync();
        readyButton.Click += async (_, _) => await RunRowActionAsync("ready", "Mời đến lấy thuốc", client.MarkReadyAsync);
        callButton.Click += async (_, _) => await RunRowActionAsync("call", "Đang gọi nhận thuốc", client.CallPatientAsync);
        dispenseButton.Click += async (_, _) => await RunRowActionAsync("dispense", "Đã phát thuốc", client.DispenseAsync);
        FormClosed += (_, _) =>
        {
            refreshTimer.Stop();
            refreshTimer.Dispose();
        };
    }

    void SetBusy(bool value)
    {
        busy = value;
        refreshButton.Enabled = !value;
        readyButton.Enabled = !value;
        callButton.Enabled = !value;
        dispenseButton.Enabled = !value;
        includeDispensedCheckBox.Enabled = !value;
        includeAllActiveCheckBox.Enabled = !value;
    }

    PharmacyRowView? GetSelectedRow()
    {
        if (queueGrid.CurrentRow?.DataBoundItem is PharmacyRowView row)
            return row;
        return null;
    }

    async Task RefreshQueueAsync()
    {
        if (IsDisposed) return;
        long? prevSelectedTicket = GetSelectedRow()?.SốPhiếu;
        var res = await client.GetQueueAsync(
            includeDispensedCheckBox.Checked,
            includeAllActiveCheckBox.Checked);
        if (IsDisposed) return;

        if (!res.Success || res.Data == null)
        {
            ClinicalUiHelpers.SetBanner(
                statusBanner,
                res.Error ?? "Không thể tải danh sách quầy thuốc.",
                ClinicalBannerKind.Warning);
            return;
        }

        currentRows = res.Data;
        queueGrid.DataSource = currentRows;

        if (prevSelectedTicket.HasValue)
        {
            foreach (DataGridViewRow gridRow in queueGrid.Rows)
            {
                if (gridRow.DataBoundItem is PharmacyRowView item && item.SốPhiếu == prevSelectedTicket.Value)
                {
                    gridRow.Selected = true;
                    break;
                }
            }
        }
    }

    async Task RunRowActionAsync(
        string actionKey,
        string successStateLabel,
        Func<Guid, long, CancellationToken, Task<ClinicalClientActionResult<string>>> action)
    {
        if (busy) return;
        var selected = GetSelectedRow();
        if (selected == null)
        {
            ClinicalUiHelpers.SetBanner(
                statusBanner,
                "Vui lòng chọn một lượt khám trong danh sách trước khi thực hiện thao tác.",
                ClinicalBannerKind.Error);
            return;
        }

        SetBusy(true);
        try
        {
            string opKey = $"pharmacy:{actionKey}:{selected.SốPhiếu}";
            var reqId = requestTracker.GetOrCreate(opKey);
            var res = await action(reqId, selected.SốPhiếu, CancellationToken.None);
            if (IsDisposed) return;

            if (res.Success)
            {
                requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    res.Data ?? $"Lượt #{selected.SốPhiếu} ({selected.HọTên}) đã chuyển sang '{successStateLabel}'.",
                    ClinicalBannerKind.Success);
                await RefreshQueueAsync();
            }
            else
            {
                // Stop retrying definitive Vietnamese business rejections; keep request ID on transient disconnects.
                if (res.IsBusinessRejection) requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    res.Error ?? "Không thể cập nhật trạng thái quầy thuốc.",
                    res.IsBusinessRejection ? ClinicalBannerKind.Error : ClinicalBannerKind.Warning);
            }
        }
        finally
        {
            if (!IsDisposed) SetBusy(false);
        }
    }
}
