namespace Clinic;

partial class Dashboard
{
    TabPage Reception()
    {
        var page = new TabPage("Nhận bệnh");
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new(12) };
        var name = new TextBox { PlaceholderText = "Họ tên", Width = 230 };
        var appointment = new CheckBox { Text = "Có hẹn", AutoSize = true };
        var submit = new Button { Text = "Đăng ký", AutoSize = true };
        var result = new Label { AutoSize = true };
        Request? pending = null;
        submit.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) return;
            pending ??= new(Guid.NewGuid(), "Register", name.Text, appointment.Checked);
            name.Enabled = appointment.Enabled = submit.Enabled = false;
            var reply = await Send(pending);
            if (IsDisposed) return;
            submit.Enabled = true;
            if (reply?.Number is long number)
            {
                result.Text = $"Số vừa cấp • {number}";
                name.Clear();
                pending = null;
                name.Enabled = appointment.Enabled = true;
                submit.Text = "Đăng ký";
            }
            else submit.Text = "Gửi lại";
        };
        bar.Controls.AddRange([name, appointment, submit, result]);
        page.Controls.Add(bar);
        return page;
    }
}
