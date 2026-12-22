using System.Net.Sockets;

namespace Clinic;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new Dashboard(args.FirstOrDefault() ?? "127.0.0.1"));
    }
}

partial class Dashboard : Form
{
    readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        AllowUserToAddRows = false
    };
    readonly Label status = new() { Dock = DockStyle.Bottom, Height = 34 };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };

    // Reusable TCP client + cancellation source for clean shutdown.
    readonly NetworkClient client;
    readonly CancellationTokenSource formCts = new();

    // Serializes control commands and periodic snapshots so they never race.
    readonly SemaphoreSlim gate = new(1, 1);

    readonly string host;

    public Dashboard(string host)
    {
        this.host = host;
        client = new NetworkClient(host);
        Text = $"Phòng khám TMH • {host}";
        Size = new(910, 560);

        var tabs = new TabControl { Dock = DockStyle.Top, Height = 170 };
        tabs.TabPages.AddRange([Reception(), Consultation(), Hearing(), Endoscopy(), Pharmacy()]);
        Controls.AddRange([grid, tabs, status]);

        timer.Tick += async (_, _) => await RefreshQueue();
        Shown += async (_, _) => { timer.Start(); await RefreshQueue(); };
        FormClosed += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            formCts.Cancel();
        };
    }

    // Reception and polling use the same critical section through UI publication.
    async Task<Reply> Exchange(Request request)
    {
        await gate.WaitAsync(formCts.Token);
        try
        {
            var reply = await client.SendOnceAsync(request, formCts.Token);
            if (!IsDisposed)
            {
                if (grid.DataSource is not Ticket[] previous || !previous.SequenceEqual(reply.Queue))
                    grid.DataSource = reply.Queue;
                status.Text = $"Đã kết nối • {reply.Queue.Length} lượt";
            }
            return reply;
        }
        finally { gate.Release(); }
    }

    async Task RefreshQueue()
    {
        if (IsDisposed || gate.CurrentCount == 0) return;
        try { await Exchange(new(Guid.NewGuid(), Actions.Snapshot)); }
        catch (Exception ex)
        {
            if (!IsDisposed) status.Text = $"Đang nối lại • {ex.Message}";
        }
    }
}
