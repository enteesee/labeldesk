using System.Collections.Generic;
using System.Windows;

namespace LabelDesk.Dialogs;

public sealed record ShortcutEntry(string Keys, string Description);
public sealed record ShortcutGroup(string GroupTitle, List<ShortcutEntry> Entries);

public partial class ShortcutsDialog : Window
{
    public ShortcutsDialog()
    {
        InitializeComponent();

        GroupsList.ItemsSource = new List<ShortcutGroup>
        {
            new("CÔNG CỤ VẼ & CHỈNH SỬA", new List<ShortcutEntry>
            {
                new("V", "Chọn / di chuyển / sửa hình"),
                new("H  hoặc  Space + kéo", "Di chuyển (Pan) ảnh"),
                new("W", "Vẽ Box (hình chữ nhật)"),
                new("R", "Vẽ Box xoay (OBB)"),
                new("P", "Vẽ Polygon (Enter / double-click kết thúc, Esc hủy)"),
                new("B", "Cọ vẽ vùng -> Polygon (tích lũy nhiều nét; Enter / double-click chốt, Esc hủy)"),
                new("N", "Bút vẽ tự do -> Polygon (kéo viền kín, thả chuột tự tạo Polygon)"),
                new("E", "Tẩy vùng cọ đang vẽ hoặc tẩy cắt trực tiếp nhãn Polygon có sẵn"),
                new("[  /  ]", "Giảm / tăng kích thước Cọ & Tẩy (2–200 px ảnh)"),
                new("L", "Vẽ Đường (Polyline)"),
                new("K", "Đánh dấu Điểm (Point)"),
                new("G", "Vẽ Vùng Predict (ROI)"),
                new("Backspace", "Xóa đỉnh cuối khi đang vẽ Polygon / Đường"),
                new("Shift + kéo góc", "Khóa tỉ lệ khi resize / xoay bước 15° cho OBB"),
                new("Double-click cạnh", "Chèn thêm đỉnh mới vào Polygon / Đường"),
                new("Chuột phải lên đỉnh", "Xóa đỉnh của Polygon / Đường đang chọn")
            }),
            new("THAO TÁC NHÃN & LỚP", new List<ShortcutEntry>
            {
                new("1 – 9", "Chọn nhanh lớp nhãn (Class) 1 đến 9"),
                new("Ctrl + D", "Nhân bản nhãn đang chọn"),
                new("Ctrl + A", "Chọn tất cả nhãn trong ảnh"),
                new("Delete", "Xóa các nhãn đang chọn"),
                new("F2", "Đổi nhãn / chỉnh góc OBB cho đối tượng đang chọn"),
                new("Ctrl + Z / Ctrl + Y", "Hoàn tác (Undo) / Làm lại (Redo)"),
                new("M", "Đánh dấu đã duyệt / bỏ duyệt nhãn đang chọn")
            }),
            new("ĐIỀU HƯỚNG ẢNH & HIỂN THỊ", new List<ShortcutEntry>
            {
                new("A / ←", "Ảnh trước trong thư mục"),
                new("D / →", "Ảnh tiếp theo trong thư mục"),
                new("Ctrl + S", "Lưu project / sidecar hiện tại"),
                new("Con lăn chuột", "Phóng to / thu nhỏ tại vị trí con trỏ"),
                new("F", "Vừa khung ảnh (Fit)"),
                new("0", "Xem tỉ lệ 1:1 (Actual pixels)"),
                new("Z", "Zoom tới nhãn đang chọn"),
                new("F1", "Mở bảng phím tắt này")
            })
        };
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
