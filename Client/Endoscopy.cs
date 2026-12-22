namespace Clinic;

partial class Dashboard
{
    TabPage Endoscopy() => new("P3 • Nội soi")
    {
        Controls = { new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Text = "Chưa triển khai • Lưu ảnh, mô tả và chuyển về P1" } }
    };
}
