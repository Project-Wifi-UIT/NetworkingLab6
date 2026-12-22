namespace Clinic;

// TODO(integration): Wire IEndoscopyRoomClient to F1 chunked upload endpoint & F1/F3 clinical actions once merged.
public interface IEndoscopyRoomClient
{
    Task<ClinicalClientActionResult<Ticket[]>> GetQueueAsync(CancellationToken ct = default);
    Task<ClinicalClientActionResult<Ticket>> CallNextAsync(Guid requestId, CancellationToken ct = default);
    Task<ClinicalClientActionResult<UploadedAttachmentInfo>> UploadEndoscopyImageAsync(
        long visitNumber,
        string filePath,
        string sha256Hex,
        IProgress<int>? progress = null,
        CancellationToken ct = default);
    Task<ClinicalClientActionResult<string>> CompleteEndoscopyAsync(
        Guid requestId,
        long visitNumber,
        UploadedAttachmentInfo attachment,
        string description,
        CancellationToken ct = default);
}

internal sealed class TcpEndoscopyRoomClient(string host) : IEndoscopyRoomClient
{
    public async Task<ClinicalClientActionResult<Ticket[]>> GetQueueAsync(CancellationToken ct = default)
    {
        var res = await ClinicalWireHelper.SendRawAsync(host, new Request(Guid.NewGuid(), "Snapshot"), ct);
        if (!res.Success || res.Data == null)
            return new(false, null, res.Error ?? "Không thể tải danh sách Phòng 3.", res.IsBusinessRejection);

        var filtered = res.Data.Queue
            .Where(t => t.State is "Waiting3" or "In3")
            .OrderBy(t => t.State == "In3" ? 0 : 1)
            .ThenBy(t => t.Number)
            .ToArray();
        return new(true, filtered, null);
    }

    public Task<ClinicalClientActionResult<Ticket>> CallNextAsync(Guid requestId, CancellationToken ct = default) =>
        Task.FromResult(new ClinicalClientActionResult<Ticket>(
            false,
            null,
            "Chưa kết nối API gọi số Phòng 3 (đang chờ F1/F3 tích hợp action CallNextEndoscopy, mã yêu cầu: " + requestId.ToString("D") + ").",
            IsBusinessRejection: true));

    public Task<ClinicalClientActionResult<UploadedAttachmentInfo>> UploadEndoscopyImageAsync(
        long visitNumber,
        string filePath,
        string sha256Hex,
        IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report(0);
        return Task.FromResult(new ClinicalClientActionResult<UploadedAttachmentInfo>(
            false,
            null,
            "Chưa kết nối bộ truyền tệp phân đoạn của F1 (đang chờ F1 tích hợp endpoint upload ảnh nội soi ≥ 2 MB).",
            IsBusinessRejection: true));
    }

    public Task<ClinicalClientActionResult<string>> CompleteEndoscopyAsync(
        Guid requestId,
        long visitNumber,
        UploadedAttachmentInfo attachment,
        string description,
        CancellationToken ct = default) =>
        Task.FromResult(new ClinicalClientActionResult<string>(
            false,
            null,
            "Chưa kết nối API lưu kết quả nội soi của F1/F3 (đang chờ tích hợp CompleteEndoscopy, mã yêu cầu: " + requestId.ToString("D") + ").",
            IsBusinessRejection: true));
}

partial class Dashboard
{
    EndoscopyRoomForm? endoscopyWindow;

    TabPage Endoscopy()
    {
        var page = new TabPage("P3 • Nội soi");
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
            Text = "Phòng 3 • Nội soi tai mũi họng (FIFO)",
            Font = new Font(Font, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        };
        var summary = new Label
        {
            Text = "Đang chờ: 0 • Đang nội soi: 0 • Cửa sổ P3: Chưa mở",
            AutoSize = true,
            Margin = new Padding(0)
        };
        info.Controls.AddRange([title, summary]);

        var openButton = new Button
        {
            Text = "Mở màn hình Phòng 3",
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Padding = new Padding(10, 6, 10, 6)
        };

        void UpdateSummary()
        {
            if (IsDisposed) return;
            var tickets = ClinicalUiHelpers.ExtractTickets(grid.DataSource);
            int waiting = tickets.Count(t => t.State == "Waiting3");
            int inProg = tickets.Count(t => t.State == "In3");
            string winState = endoscopyWindow is { IsDisposed: false } ? "Đang mở" : "Chưa mở";
            summary.Text = $"Đang chờ: {waiting} • Đang nội soi: {inProg} • Cửa sổ P3: {winState}";
        }

        openButton.Click += (_, _) =>
        {
            if (endoscopyWindow == null || endoscopyWindow.IsDisposed)
            {
                endoscopyWindow = new EndoscopyRoomForm(host);
                endoscopyWindow.FormClosed += (_, _) => UpdateSummary();
                endoscopyWindow.Show(this);
            }
            else
            {
                endoscopyWindow.WindowState = FormWindowState.Normal;
                endoscopyWindow.BringToFront();
                endoscopyWindow.Focus();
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

public sealed class EndoscopyRoomForm : Form
{
    readonly IEndoscopyRoomClient client;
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
    readonly Label currentPatientLabel = new() { AutoSize = true, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold) };
    readonly Label fileInfoLabel = new() { AutoSize = true, Text = "Chưa chọn ảnh nội soi (hỗ trợ tệp ≥ 2 MB)." };
    readonly Label hashLabel = new() { AutoSize = true, Text = "SHA-256: —" };
    readonly Label timestampLabel = new() { AutoSize = true, Text = "Lần lưu gần nhất: —" };
    readonly ProgressBar uploadProgress = new()
    {
        Dock = DockStyle.Fill,
        Minimum = 0,
        Maximum = 100,
        Value = 0,
        Height = 16
    };
    readonly PictureBox previewBox = new()
    {
        Dock = DockStyle.Fill,
        SizeMode = PictureBoxSizeMode.Zoom,
        BorderStyle = BorderStyle.FixedSingle,
        MinimumSize = new Size(220, 150)
    };
    readonly TextBox descriptionTextBox = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ScrollBars = ScrollBars.Vertical,
        MinimumSize = new Size(220, 80),
        PlaceholderText = "Nhập mô tả kết quả nội soi (bắt buộc)..."
    };
    readonly Label statusBanner = new()
    {
        Dock = DockStyle.Bottom,
        AutoSize = true,
        MinimumSize = new Size(0, 34),
        Padding = new Padding(10, 8, 10, 8)
    };
    readonly Button refreshButton = new() { Text = "Làm mới", AutoSize = true };
    readonly Button callNextButton = new() { Text = "Gọi số tiếp theo", AutoSize = true };
    readonly Button pickFileButton = new() { Text = "Chọn ảnh nội soi...", AutoSize = true };
    readonly Button saveButton = new() { Text = "Lưu kết quả nội soi && Chuyển về P1", AutoSize = true };

    Ticket[] currentQueue = [];
    string? selectedFilePath;
    string? selectedFileSha256;
    long selectedFileSize;
    bool busy;

    public EndoscopyRoomForm(string host, IEndoscopyRoomClient? clientOverride = null)
    {
        client = clientOverride ?? new TcpEndoscopyRoomClient(host);

        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"Phòng 3 • Nội soi ({host})";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(920, 640);
        Size = new Size(1040, 700);

        BuildLayout();
        WireEvents();
        ClinicalUiHelpers.SetBanner(
            statusBanner,
            "Sẵn sàng • Lưu ý: Truyền ảnh phân đoạn ≥ 2 MB và lưu kết quả sẽ kích hoạt khi F1/F3 tích hợp.",
            ClinicalBannerKind.Info);
    }

    void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            Padding = new Padding(10)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var toolbar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        currentPatientLabel.Text = "Đang thực hiện: Chưa có bệnh nhân";
        currentPatientLabel.Margin = new Padding(12, 6, 0, 0);
        toolbar.Controls.AddRange([refreshButton, callNextButton, currentPatientLabel]);
        root.SetColumnSpan(toolbar, 2);
        root.Controls.Add(toolbar, 0, 0);

        var leftGroup = new GroupBox
        {
            Text = "Hàng đợi Phòng 3 (FIFO • Waiting3 / In3)",
            Dock = DockStyle.Fill,
            Padding = new Padding(8)
        };
        leftGroup.Controls.Add(queueGrid);
        root.Controls.Add(leftGroup, 0, 1);

        var rightGroup = new GroupBox
        {
            Text = "Ảnh nội soi & mô tả kết quả",
            Dock = DockStyle.Fill,
            Padding = new Padding(8)
        };
        var rightLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6
        };
        rightLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 56));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 44));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var fileBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        fileBar.Controls.AddRange([pickFileButton, fileInfoLabel]);

        var metaPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true
        };
        metaPanel.Controls.AddRange([hashLabel, timestampLabel]);

        var descGroup = new GroupBox
        {
            Text = "Mô tả kết quả nội soi (bắt buộc)",
            Dock = DockStyle.Fill,
            Padding = new Padding(4)
        };
        descGroup.Controls.Add(descriptionTextBox);

        var actionBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        actionBar.Controls.Add(saveButton);

        rightLayout.Controls.Add(fileBar, 0, 0);
        rightLayout.Controls.Add(metaPanel, 0, 1);
        rightLayout.Controls.Add(uploadProgress, 0, 2);
        rightLayout.Controls.Add(previewBox, 0, 3);
        rightLayout.Controls.Add(descGroup, 0, 4);
        rightLayout.Controls.Add(actionBar, 0, 5);
        rightGroup.Controls.Add(rightLayout);
        root.Controls.Add(rightGroup, 1, 1);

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
        callNextButton.Click += async (_, _) => await CallNextAsync();
        pickFileButton.Click += async (_, _) => await PickFileAsync();
        saveButton.Click += async (_, _) => await SaveEndoscopyAsync();
        FormClosed += (_, _) =>
        {
            refreshTimer.Stop();
            refreshTimer.Dispose();
            ClinicalUiHelpers.ReplacePictureBoxImage(previewBox, null);
        };
    }

    void SetBusy(bool value)
    {
        busy = value;
        refreshButton.Enabled = !value;
        callNextButton.Enabled = !value;
        pickFileButton.Enabled = !value;
        saveButton.Enabled = !value;
    }

    async Task RefreshQueueAsync()
    {
        if (IsDisposed) return;
        var res = await client.GetQueueAsync();
        if (IsDisposed) return;
        if (!res.Success || res.Data == null)
        {
            ClinicalUiHelpers.SetBanner(statusBanner, res.Error ?? "Không thể tải hàng đợi P3.", ClinicalBannerKind.Warning);
            return;
        }

        currentQueue = res.Data;
        var rows = currentQueue
            .Select(t => new RoomQueueRowView(
                t.Number,
                t.Name,
                t.Appointment ? "Có hẹn" : "Vãng lai",
                ClinicalUiHelpers.GetStateVietnamese(t.State),
                t.State))
            .ToArray();
        queueGrid.DataSource = rows;

        var active = currentQueue.FirstOrDefault(t => t.State == "In3");
        currentPatientLabel.Text = active != null
            ? $"Đang thực hiện: #{active.Number} • {active.Name}"
            : "Đang thực hiện: Chưa có bệnh nhân";
    }

    async Task CallNextAsync()
    {
        if (busy) return;
        SetBusy(true);
        try
        {
            const string opKey = "endoscopy-call-next";
            var reqId = requestTracker.GetOrCreate(opKey);
            var res = await client.CallNextAsync(reqId);
            if (IsDisposed) return;

            if (res.Success && res.Data != null)
            {
                requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    $"Đã gọi số #{res.Data.Number} ({res.Data.Name}) vào Phòng 3.",
                    ClinicalBannerKind.Success);
                await RefreshQueueAsync();
            }
            else
            {
                if (res.IsBusinessRejection) requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    res.Error ?? "Không thể gọi số tiếp theo tại Phòng 3.",
                    res.IsBusinessRejection ? ClinicalBannerKind.Error : ClinicalBannerKind.Warning);
            }
        }
        finally
        {
            if (!IsDisposed) SetBusy(false);
        }
    }

    async Task PickFileAsync()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Chọn ảnh nội soi (hỗ trợ ≥ 2 MB)",
            Filter = "Hình ảnh (*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff)|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|Tất cả tệp (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        SetBusy(true);
        try
        {
            var info = new FileInfo(dialog.FileName);
            if (!info.Exists || info.Length == 0)
            {
                ClinicalUiHelpers.SetBanner(statusBanner, "Tệp đã chọn không tồn tại hoặc rỗng (0 byte).", ClinicalBannerKind.Error);
                return;
            }
            if (info.Length > ClinicalUiHelpers.MaxImageBytes)
            {
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    $"Tệp vượt quá giới hạn {ClinicalUiHelpers.MaxImageBytes / (1024 * 1024)} MB.",
                    ClinicalBannerKind.Error);
                return;
            }

            uploadProgress.Value = 0;
            ClinicalUiHelpers.SetBanner(
                statusBanner,
                $"Đang băm SHA-256 và đọc xem trước ({ClinicalUiHelpers.FormatBytes(info.Length)})...",
                ClinicalBannerKind.Info);

            string sha = await ClinicalUiHelpers.ComputeSha256HexAsync(info.FullName);
            Bitmap? preview = null;
            try
            {
                preview = await ClinicalUiHelpers.LoadBitmapUnlockedAsync(info.FullName);
            }
            catch
            {
                // Allow non-previewable image formats as long as file hash succeeded.
            }

            if (IsDisposed)
            {
                preview?.Dispose();
                return;
            }

            selectedFilePath = info.FullName;
            selectedFileSize = info.Length;
            selectedFileSha256 = sha;
            fileInfoLabel.Text = $"{info.Name} ({ClinicalUiHelpers.FormatBytes(info.Length)})";
            hashLabel.Text = $"SHA-256: {sha}";
            ClinicalUiHelpers.ReplacePictureBoxImage(previewBox, preview);
            ClinicalUiHelpers.SetBanner(
                statusBanner,
                preview != null
                    ? $"Đã sẵn sàng tải lên ảnh nội soi ({ClinicalUiHelpers.FormatBytes(info.Length)})."
                    : $"Đã tính SHA-256 cho ảnh nội soi ({ClinicalUiHelpers.FormatBytes(info.Length)}).",
                ClinicalBannerKind.Success);
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                ClinicalUiHelpers.SetBanner(statusBanner, $"Không thể đọc tệp ảnh: {ex.Message}", ClinicalBannerKind.Error);
        }
        finally
        {
            if (!IsDisposed) SetBusy(false);
        }
    }

    async Task SaveEndoscopyAsync()
    {
        if (busy) return;
        var active = currentQueue.FirstOrDefault(t => t.State == "In3");
        if (active == null)
        {
            ClinicalUiHelpers.SetBanner(
                statusBanner,
                "Chưa có bệnh nhân đang nội soi tại Phòng 3 (In3). Vui lòng bấm 'Gọi số tiếp theo' trước.",
                ClinicalBannerKind.Error);
            return;
        }
        if (string.IsNullOrWhiteSpace(selectedFilePath) || string.IsNullOrWhiteSpace(selectedFileSha256))
        {
            ClinicalUiHelpers.SetBanner(
                statusBanner,
                "Thiếu ảnh nội soi: Vui lòng chọn tệp hình ảnh trước khi lưu.",
                ClinicalBannerKind.Error);
            return;
        }
        string description = descriptionTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(description))
        {
            ClinicalUiHelpers.SetBanner(
                statusBanner,
                "Thiếu mô tả nội soi: Vui lòng nhập mô tả kết quả trước khi lưu.",
                ClinicalBannerKind.Error);
            descriptionTextBox.Focus();
            return;
        }

        SetBusy(true);
        try
        {
            string opKey = $"endoscopy-complete:{active.Number}:{selectedFileSha256}:{description}";
            var reqId = requestTracker.GetOrCreate(opKey);
            var progress = new Progress<int>(p =>
            {
                if (!IsDisposed) uploadProgress.Value = Math.Clamp(p, 0, 100);
            });

            ClinicalUiHelpers.SetBanner(
                statusBanner,
                $"Đang tải ảnh nội soi ({ClinicalUiHelpers.FormatBytes(selectedFileSize)}) cho lượt #{active.Number}...",
                ClinicalBannerKind.Info);

            var uploadRes = await client.UploadEndoscopyImageAsync(
                active.Number, selectedFilePath, selectedFileSha256, progress);
            if (IsDisposed) return;

            if (!uploadRes.Success || uploadRes.Data == null)
            {
                if (uploadRes.IsBusinessRejection) requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    uploadRes.Error ?? "Tải lên ảnh nội soi thất bại.",
                    uploadRes.IsBusinessRejection ? ClinicalBannerKind.Error : ClinicalBannerKind.Warning);
                return;
            }

            uploadProgress.Value = 100;
            var completeRes = await client.CompleteEndoscopyAsync(
                reqId, active.Number, uploadRes.Data, description);
            if (IsDisposed) return;

            if (completeRes.Success)
            {
                requestTracker.Clear(opKey);
                string savedAt = completeRes.Data ?? DateTimeOffset.UtcNow.ToString("O");
                timestampLabel.Text = $"Lần lưu gần nhất: {savedAt}";
                selectedFilePath = null;
                selectedFileSha256 = null;
                selectedFileSize = 0;
                uploadProgress.Value = 0;
                fileInfoLabel.Text = "Chưa chọn ảnh nội soi (hỗ trợ tệp ≥ 2 MB).";
                hashLabel.Text = "SHA-256: —";
                descriptionTextBox.Clear();
                ClinicalUiHelpers.ReplacePictureBoxImage(previewBox, null);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    $"Đã lưu kết quả nội soi và chuyển lượt #{active.Number} về Phòng 1 (một lần duy nhất).",
                    ClinicalBannerKind.Success);
                await RefreshQueueAsync();
            }
            else
            {
                if (completeRes.IsBusinessRejection) requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    completeRes.Error ?? "Không thể lưu kết quả nội soi.",
                    completeRes.IsBusinessRejection ? ClinicalBannerKind.Error : ClinicalBannerKind.Warning);
            }
        }
        finally
        {
            if (!IsDisposed) SetBusy(false);
        }
    }
}
