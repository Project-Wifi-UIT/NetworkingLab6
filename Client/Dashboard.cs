using System.Net.Sockets;

namespace Clinic;

partial class Dashboard : Form
{
    readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, AllowUserToAddRows = false };
    readonly Label status = new() { Dock = DockStyle.Bottom, Height = 34 };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };
    readonly string host;
    bool busy;

    public Dashboard(string host)
    {
        this.host = host;
        Text = $"Phòng khám TMH • {host}";
        Size = new(910, 560);
        var tabs = new TabControl { Dock = DockStyle.Top, Height = 130 };
        tabs.TabPages.AddRange([Reception(), Consultation(), Hearing(), Endoscopy(), Pharmacy()]);
        Controls.AddRange([grid, tabs, status]);
        timer.Tick += async (_, _) => await RefreshQueue();
        Shown += async (_, _) => { timer.Start(); await RefreshQueue(); };
        FormClosed += (_, _) => timer.Dispose();
    }

    async Task RefreshQueue()
    {
        if (!busy) await Send(new(Guid.NewGuid(), "Snapshot"));
    }

    async Task<Reply?> Send(Request request)
    {
        busy = true;
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, 5050).WaitAsync(TimeSpan.FromSeconds(4));
            var stream = client.GetStream();
            await Frame.Write(stream, request);
            var reply = await Frame.Read<Reply>(stream).WaitAsync(TimeSpan.FromSeconds(8));
            if (IsDisposed) return null;
            if (reply.Error != null) { status.Text = reply.Error; return null; }
            grid.DataSource = reply.Queue;
            status.Text = $"Đã kết nối • {reply.Queue.Length} lượt";
            return reply;
        }
        catch (Exception ex)
        {
            if (!IsDisposed) status.Text = $"Mất kết nối • {ex.Message}";
            return null;
        }
        finally { busy = false; }
    }
}
