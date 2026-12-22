using System.Net.Sockets;
using System.Security.Cryptography;

namespace Clinic;

internal enum ClinicalBannerKind
{
    Info,
    Success,
    Warning,
    Error
}

public sealed record ClinicalClientActionResult<T>(
    bool Success,
    T? Data,
    string? Error,
    bool IsBusinessRejection = false);

public sealed record UploadedAttachmentInfo(
    string AttachmentId,
    string OriginalFileName,
    long ByteSize,
    string Sha256);

internal sealed record RoomQueueRowView(
    long SốPhiếu,
    string HọTên,
    string LoạiLượt,
    string TrạngThái,
    string MãTrạngThái);

internal sealed class PendingRequestTracker
{
    readonly Dictionary<string, Guid> pendingIds = new(StringComparer.Ordinal);

    public Guid GetOrCreate(string operationKey)
    {
        if (!pendingIds.TryGetValue(operationKey, out var id))
        {
            id = Guid.NewGuid();
            pendingIds[operationKey] = id;
        }
        return id;
    }

    public void Clear(string operationKey) => pendingIds.Remove(operationKey);
}

internal static class ClinicalUiHelpers
{
    public const long MaxImageBytes = 20L * 1024 * 1024; // 20 MiB

    public static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static async Task<Bitmap> LoadBitmapUnlockedAsync(string filePath, CancellationToken ct = default)
    {
        byte[] bytes = await File.ReadAllBytesAsync(filePath, ct);
        return await Task.Run(() =>
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var decoded = Image.FromStream(ms);
            return new Bitmap(decoded);
        }, ct);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    public static void SetBanner(Label banner, string message, ClinicalBannerKind kind)
    {
        banner.Text = message;
        (banner.BackColor, banner.ForeColor) = kind switch
        {
            ClinicalBannerKind.Success => (Color.FromArgb(223, 246, 221), Color.FromArgb(16, 124, 16)),
            ClinicalBannerKind.Warning => (Color.FromArgb(255, 244, 206), Color.FromArgb(138, 100, 0)),
            ClinicalBannerKind.Error => (Color.FromArgb(253, 231, 233), Color.FromArgb(168, 0, 0)),
            _ => (Color.FromArgb(232, 240, 254), Color.FromArgb(24, 72, 136))
        };
    }

    public static string GetStateVietnamese(string? state) => state switch
    {
        VisitStatus.Waiting1 => "Chờ khám P1",
        VisitStatus.Consulting1 => "Đang khám P1",
        VisitStatus.Waiting2 => "Chờ đo thính lực (P2)",
        VisitStatus.InService2 => "Đang đo thính lực (P2)",
        VisitStatus.Waiting3 => "Chờ nội soi (P3)",
        VisitStatus.InService3 => "Đang nội soi (P3)",
        VisitStatus.WaitingPharmacy => "Chờ soạn thuốc",
        VisitStatus.PharmacyReady => "Mời đến lấy thuốc",
        VisitStatus.PharmacyCalled => "Đang gọi nhận thuốc",
        VisitStatus.Discharged => "Đã phát thuốc",
        _ => string.IsNullOrWhiteSpace(state) ? "Không rõ" : state
    };

    public static void ReplacePictureBoxImage(PictureBox pictureBox, Image? nextImage)
    {
        var previous = pictureBox.Image;
        pictureBox.Image = nextImage;
        previous?.Dispose();
    }

    public static Ticket[] ExtractTickets(object? dataSource) =>
        dataSource as Ticket[] ?? (dataSource as IEnumerable<Ticket>)?.ToArray() ?? [];
}

public interface IHearingRoomClient
{
    Task<ClinicalClientActionResult<Ticket[]>> GetQueueAsync(CancellationToken ct = default);
    Task<ClinicalClientActionResult<Ticket>> CallNextAsync(Guid requestId, CancellationToken ct = default);
    Task<ClinicalClientActionResult<UploadedAttachmentInfo>> UploadAudiogramAsync(
        long visitNumber,
        string filePath,
        string sha256Hex,
        IProgress<int>? progress = null,
        CancellationToken ct = default);
    Task<ClinicalClientActionResult<string>> CompleteAudiogramAsync(
        Guid requestId,
        long visitNumber,
        UploadedAttachmentInfo attachment,
        string summary,
        CancellationToken ct = default);
}

internal sealed class TcpHearingRoomClient(string host)
    : TestRoomTransport(host, "P2", VisitStatus.Waiting2, VisitStatus.InService2), IHearingRoomClient
{
    public Task<ClinicalClientActionResult<UploadedAttachmentInfo>> UploadAudiogramAsync(
        long visitNumber, string filePath, string sha256Hex, IProgress<int>? progress = null,
        CancellationToken ct = default) => Upload(visitNumber, filePath, sha256Hex, progress, ct);

    public Task<ClinicalClientActionResult<string>> CompleteAudiogramAsync(Guid requestId, long visitNumber,
        UploadedAttachmentInfo attachment, string summary, CancellationToken ct = default) =>
        Change(new(requestId, Actions.CompleteHearing, VisitNumber: visitNumber,
            Notes: summary, FileId: attachment.AttachmentId), ct);
}

partial class Dashboard
{
    HearingRoomForm? hearingWindow;

    TabPage Hearing()
    {
        var page = new TabPage("P2 • Thính lực");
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
            Text = "Phòng 2 • Đo thính lực (FIFO)",
            Font = new Font(Font, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        };
        var summary = new Label
        {
            Text = "Đang chờ: 0 • Đang đo: 0 • Chưa mở màn hình phòng",
            AutoSize = true,
            Margin = new Padding(0)
        };
        info.Controls.AddRange([title, summary]);

        var openButton = new Button
        {
            Text = "Mở màn hình Phòng 2",
            AutoSize = true,
            Anchor = AnchorStyles.Right,
            Padding = new Padding(10, 6, 10, 6)
        };

        void UpdateSummary()
        {
            if (IsDisposed) return;
            var tickets = ClinicalUiHelpers.ExtractTickets(grid.DataSource);
            int waiting = tickets.Count(t => t.State == VisitStatus.Waiting2);
            int inProg = tickets.Count(t => t.State == VisitStatus.InService2);
            string winState = hearingWindow is { IsDisposed: false } ? "Đang mở" : "Chưa mở";
            summary.Text = $"Đang chờ: {waiting} • Đang đo: {inProg} • Cửa sổ P2: {winState}";
        }

        openButton.Click += (_, _) =>
        {
            if (hearingWindow == null || hearingWindow.IsDisposed)
            {
                hearingWindow = new HearingRoomForm(host);
                hearingWindow.FormClosed += (_, _) => UpdateSummary();
                hearingWindow.Show(this);
            }
            else
            {
                hearingWindow.WindowState = FormWindowState.Normal;
                hearingWindow.BringToFront();
                hearingWindow.Focus();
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

public sealed class HearingRoomForm : Form
{
    readonly IHearingRoomClient client;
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
    readonly Label fileInfoLabel = new() { AutoSize = true, Text = "Chưa chọn tệp thính lực đồ." };
    readonly Label hashLabel = new() { AutoSize = true, Text = "SHA-256: —" };
    readonly Label timestampLabel = new() { AutoSize = true, Text = "Lần lưu gần nhất: —" };
    readonly Label statusBanner = new()
    {
        Dock = DockStyle.Bottom,
        AutoSize = true,
        MinimumSize = new Size(0, 34),
        Padding = new Padding(10, 8, 10, 8)
    };
    readonly PictureBox previewBox = new()
    {
        Dock = DockStyle.Fill,
        SizeMode = PictureBoxSizeMode.Zoom,
        BorderStyle = BorderStyle.FixedSingle,
        MinimumSize = new Size(200, 140)
    };
    readonly TextBox summaryTextBox = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ScrollBars = ScrollBars.Vertical,
        MinimumSize = new Size(200, 64),
        PlaceholderText = "Ghi chú / tóm tắt thính lực đồ (tùy chọn)..."
    };
    readonly Button refreshButton = new() { Text = "Làm mới", AutoSize = true };
    readonly Button callNextButton = new() { Text = "Gọi số tiếp theo", AutoSize = true };
    readonly Button pickFileButton = new() { Text = "Chọn ảnh thính lực đồ...", AutoSize = true };
    readonly Button saveButton = new() { Text = "Lưu thính lực đồ && Chuyển về P1", AutoSize = true };

    Ticket[] currentQueue = [];
    string? selectedFilePath;
    string? selectedFileSha256;
    long selectedFileSize;
    bool busy;
    int refreshVersion;

    public HearingRoomForm(string host, IHearingRoomClient? clientOverride = null)
    {
        client = clientOverride ?? new TcpHearingRoomClient(host);

        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"Phòng 2 • Đo thính lực ({host})";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(880, 600);
        Size = new Size(980, 660);

        BuildLayout();
        WireEvents();
        ClinicalUiHelpers.SetBanner(
            statusBanner,
            "Sẵn sàng • Gọi bệnh nhân, chọn ảnh và lưu kết quả.",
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
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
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
            Text = "Hàng đợi Phòng 2 (FIFO • Waiting2 / InService2)",
            Dock = DockStyle.Fill,
            Padding = new Padding(8)
        };
        leftGroup.Controls.Add(queueGrid);
        root.Controls.Add(leftGroup, 0, 1);

        var rightGroup = new GroupBox
        {
            Text = "Kết quả thính lực đồ",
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
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var fileBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        fileBar.Controls.AddRange([pickFileButton, fileInfoLabel]);

        var hashPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true
        };
        hashPanel.Controls.AddRange([hashLabel, timestampLabel]);

        var notesBox = new GroupBox { Text = "Tóm tắt / Ghi chú (tùy chọn)", Dock = DockStyle.Fill, Padding = new Padding(4) };
        notesBox.Controls.Add(summaryTextBox);

        var actionBar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        actionBar.Controls.Add(saveButton);

        rightLayout.Controls.Add(fileBar, 0, 0);
        rightLayout.Controls.Add(hashPanel, 0, 1);
        rightLayout.Controls.Add(previewBox, 0, 2);
        rightLayout.Controls.Add(notesBox, 0, 3);
        rightLayout.Controls.Add(actionBar, 0, 4);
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
        saveButton.Click += async (_, _) => await SaveAudiogramAsync();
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
        if (value) refreshVersion++;
        refreshButton.Enabled = !value;
        callNextButton.Enabled = !value;
        pickFileButton.Enabled = !value;
        saveButton.Enabled = !value;
        summaryTextBox.Enabled = !value;
    }

    async Task RefreshQueueAsync()
    {
        if (IsDisposed) return;
        int version = ++refreshVersion;
        var res = await client.GetQueueAsync();
        if (IsDisposed || version != refreshVersion) return;
        if (!res.Success || res.Data == null)
        {
            ClinicalUiHelpers.SetBanner(statusBanner, res.Error ?? "Không thể tải hàng đợi P2.", ClinicalBannerKind.Warning);
            return;
        }

        if (currentQueue.FirstOrDefault(t => t.State == VisitStatus.InService2)?.Number !=
            res.Data.FirstOrDefault(t => t.State == VisitStatus.InService2)?.Number)
        {
            selectedFilePath = selectedFileSha256 = null;
            selectedFileSize = 0;
            summaryTextBox.Clear();
            fileInfoLabel.Text = "Chưa chọn ảnh";
            hashLabel.Text = "SHA-256: —";
            ClinicalUiHelpers.ReplacePictureBoxImage(previewBox, null);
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

        var active = currentQueue.FirstOrDefault(t => t.State == VisitStatus.InService2);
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
            const string opKey = "hearing-call-next";
            var reqId = requestTracker.GetOrCreate(opKey);
            var res = await client.CallNextAsync(reqId);
            if (IsDisposed) return;

            if (res.Success && res.Data != null)
            {
                requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    $"Đã gọi số #{res.Data.Number} ({res.Data.Name}) vào Phòng 2.",
                    ClinicalBannerKind.Success);
                await RefreshQueueAsync();
            }
            else
            {
                if (res.IsBusinessRejection) requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    res.Error ?? "Không thể gọi số tiếp theo tại Phòng 2.",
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
        if (!currentQueue.Any(t => t.State == VisitStatus.InService2))
        {
            ClinicalUiHelpers.SetBanner(statusBanner, "Hãy gọi bệnh nhân trước khi chọn ảnh.", ClinicalBannerKind.Warning);
            return;
        }
        using var dialog = new OpenFileDialog
        {
            Title = "Chọn ảnh thính lực đồ",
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

            ClinicalUiHelpers.SetBanner(statusBanner, "Đang tính mã băm SHA-256 và tải xem trước...", ClinicalBannerKind.Info);
            string sha = await ClinicalUiHelpers.ComputeSha256HexAsync(info.FullName);
            var preview = await ClinicalUiHelpers.LoadBitmapUnlockedAsync(info.FullName);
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
                    ? "Đã chọn ảnh thính lực đồ (không khóa tệp trên ổ đĩa)."
                    : "Đã chọn tệp và tính SHA-256 (không thể hiển thị xem trước định dạng này).",
                ClinicalBannerKind.Success);
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
                ClinicalUiHelpers.SetBanner(statusBanner, $"Không thể đọc tệp: {ex.Message}", ClinicalBannerKind.Error);
        }
        finally
        {
            if (!IsDisposed) SetBusy(false);
        }
    }

    async Task SaveAudiogramAsync()
    {
        if (busy) return;
        var active = currentQueue.FirstOrDefault(t => t.State == VisitStatus.InService2);
        if (active == null)
        {
            ClinicalUiHelpers.SetBanner(
                statusBanner,
                "Chưa có bệnh nhân đang đo tại Phòng 2 (InService2). Vui lòng bấm 'Gọi số tiếp theo' trước.",
                ClinicalBannerKind.Error);
            return;
        }
        if (string.IsNullOrWhiteSpace(selectedFilePath) || string.IsNullOrWhiteSpace(selectedFileSha256))
        {
            ClinicalUiHelpers.SetBanner(
                statusBanner,
                "Vui lòng chọn tệp ảnh thính lực đồ trước khi lưu.",
                ClinicalBannerKind.Error);
            return;
        }

        SetBusy(true);
        try
        {
            string opKey = $"hearing-complete:{active.Number}:{selectedFileSha256}:{summaryTextBox.Text.Trim()}";
            var reqId = requestTracker.GetOrCreate(opKey);

            ClinicalUiHelpers.SetBanner(
                statusBanner,
                $"Đang tải lên tệp ({ClinicalUiHelpers.FormatBytes(selectedFileSize)}) cho lượt #{active.Number}...",
                ClinicalBannerKind.Info);

            var uploadRes = await client.UploadAudiogramAsync(active.Number, selectedFilePath, selectedFileSha256);
            if (IsDisposed) return;
            if (!uploadRes.Success || uploadRes.Data == null)
            {
                if (uploadRes.IsBusinessRejection) requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    uploadRes.Error ?? "Tải lên ảnh thính lực đồ thất bại.",
                    uploadRes.IsBusinessRejection ? ClinicalBannerKind.Error : ClinicalBannerKind.Warning);
                return;
            }

            var completeRes = await client.CompleteAudiogramAsync(
                reqId, active.Number, uploadRes.Data, summaryTextBox.Text.Trim());
            if (IsDisposed) return;

            if (completeRes.Success)
            {
                requestTracker.Clear(opKey);
                string savedAt = DateTime.Now.ToString("g");
                timestampLabel.Text = $"Lần lưu gần nhất: {savedAt}";
                selectedFilePath = null;
                selectedFileSha256 = null;
                selectedFileSize = 0;
                fileInfoLabel.Text = "Chưa chọn tệp thính lực đồ.";
                hashLabel.Text = "SHA-256: —";
                summaryTextBox.Clear();
                ClinicalUiHelpers.ReplacePictureBoxImage(previewBox, null);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    $"Đã lưu thính lực đồ và chuyển lượt #{active.Number} về Phòng 1 (một lần duy nhất).",
                    ClinicalBannerKind.Success);
                await RefreshQueueAsync();
            }
            else
            {
                if (completeRes.IsBusinessRejection) requestTracker.Clear(opKey);
                ClinicalUiHelpers.SetBanner(
                    statusBanner,
                    completeRes.Error ?? "Không thể lưu kết quả thính lực đồ.",
                    completeRes.IsBusinessRejection ? ClinicalBannerKind.Error : ClinicalBannerKind.Warning);
            }
        }
        finally
        {
            if (!IsDisposed) SetBusy(false);
        }
    }
}

internal class ClinicalTransport(string host)
{
    readonly NetworkClient client = new(host);
    readonly Dictionary<(long, string), UploadedAttachmentInfo> uploads = [];

    protected async Task<ClinicalClientActionResult<T>> Send<T>(Request request, Func<Reply, T> select, CancellationToken ct)
    {
        try
        {
            var reply = await client.SendWithRetryAsync(request, ct: ct);
            if (reply.Error != null) return new(false, default, reply.Error, true);
            return new(true, select(reply), null);
        }
        catch (Exception ex) { return new(false, default, ex.Message); }
    }

    protected Task<ClinicalClientActionResult<string>> Change(Request request, CancellationToken ct) =>
        Send(request, _ => "Đã lưu", ct);

    protected async Task<ClinicalClientActionResult<UploadedAttachmentInfo>> Upload(
        long ticket, string path, string hash, IProgress<int>? progress, CancellationToken ct)
    {
        // A retry after a lost completion reply must use the original file ID.
        if (uploads.TryGetValue((ticket, hash), out var saved)) return new(true, saved, null);
        try
        {
            var file = await client.UploadFileAsync(path,
                new Progress<double>(value => progress?.Report((int)(value * 100))), ct);
            if (!string.Equals(file.Sha256, hash, StringComparison.OrdinalIgnoreCase))
                return new(false, null, "Tệp đã thay đổi. Vui lòng chọn lại.", true);
            var attachment = new UploadedAttachmentInfo(file.FileId, file.FileName, file.Size, file.Sha256);
            uploads[(ticket, hash)] = attachment;
            return new(true, attachment, null);
        }
        catch (Exception ex) { return new(false, null, ex.Message); }
    }
}

internal abstract class TestRoomTransport(string host, string room, string waiting, string serving)
    : ClinicalTransport(host)
{
    public Task<ClinicalClientActionResult<Ticket[]>> GetQueueAsync(CancellationToken ct = default) =>
        Send(new(Guid.NewGuid(), Actions.Snapshot), reply => reply.Queue
            .Where(t => t.State == waiting || t.State == serving)
            .OrderByDescending(t => t.State == serving).ToArray(), ct);

    public Task<ClinicalClientActionResult<Ticket>> CallNextAsync(Guid requestId, CancellationToken ct = default) =>
        Send(new(requestId, Actions.CallRoom, Room: room),
            reply => reply.Queue.Single(t => t.Number == reply.Number), ct);
}
