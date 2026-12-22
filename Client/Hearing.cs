namespace Clinic;

partial class Dashboard
{
    TabPage Hearing() => new("P2 • Thính lực")
    {
        Controls = { new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Text = "Chưa triển khai • Lưu thính lực đồ và chuyển về P1" } }
    };
}
