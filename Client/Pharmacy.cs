namespace Clinic;

partial class Dashboard
{
    TabPage Pharmacy() => new("P4 • Quầy thuốc")
    {
        Controls = { new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Text = "Chưa triển khai • Mời nhận thuốc và xác nhận đã phát" } }
    };
}
