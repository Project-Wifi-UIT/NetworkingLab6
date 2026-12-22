namespace Clinic;

partial class Dashboard
{
    TabPage Consultation() => new("P1 • Khám")
    {
        Controls = { new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Text = "Chưa triển khai • Gọi số, xem hồ sơ, chỉ định, kê toa" } }
    };
}
