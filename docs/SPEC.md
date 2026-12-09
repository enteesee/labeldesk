# LabelDesk — Spec (Muse guide, Antigravity code)

App gán nhãn ảnh Windows: WPF .NET 8 (net8.0-windows), mở/build bằng Visual Studio 2022.
ONNX Runtime (Microsoft.ML.OnnxRuntime) predict, input NHWC float32 [1,H,W,3] RGB /255.
OpenCvSharp4 (OpenCvSharp4 + OpenCvSharp4.runtime.win) xử lý ảnh/letterbox/NMS phụ trợ.

UI gốc: docs/MainWindow-ui-goc.xaml (2338 dòng, theme tối graphite + accent #1FB6FF,
palette sáng LightPalette, tool rail, panel thư mục/nhãn/model/xuất). Giữ phong cách này,
làm đẹp hơn, bỏ tính năng chưa ok, thêm tính năng cần. Mọi nút trong UI phải chạy thật,
không nút chết. Handler names trong UI gốc: ActualPixels, AutoSave, Cancel, ClearSelection,
Delete, EditLabel, Export, Fit, ImportModel, MarkDone, NextImage, OpenFolder, OpenImage,
OpenProject, PredictSettings, Predict, PrevImage, Redo, Region, Rename, ResetTone, Review,
Save, SelectAll, Shortcuts, ShowLabels, Theme, Tile, ToneToggle, Tool, Undo, ZoomLabel,
Filter_Changed, FolderImages_SelectionChanged, Rows_SelectionChanged, Tone_Changed,
ViewportScroll_Changed. Có thể đổi tên handler nếu sửa XAML tương ứng.

Tính năng bắt buộc:
- Mở ảnh / thư mục ảnh (jpg/png/bmp/webp/tif), danh sách ảnh, lọc Tất cả/Chưa duyệt/Đã duyệt,
  đánh dấu xong/duyệt, ảnh trước/sau, phím tắt (A/D hoặc ←/→, Ctrl+S/Z/Y, Delete, 1-9 chọn class, W box...), hộp thoại phím tắt.
- Canvas: zoom con lăn + pan (chuột giữa / Space kéo / tool di chuyển), Fit, 1:1, zoom tới nhãn,
  hiển thị tọa độ pixel + W/H/X/Y, crosshair.
- Vẽ/sửa: Box, Box xoay (OBB, góc), Polygon (Enter kết thúc, Esc hủy), Đường (polyline), Điểm.
  Chọn đối tượng, kéo di chuyển, kéo handle resize, xóa, đổi nhãn, chọn tất cả/bỏ chọn,
  undo/redo đầy đủ, giữ nhãn ảnh trước (keep previous).
- Class: tạo/đổi tên/xóa class, màu riêng từng class, ID ổn định.
- Lưu project JSON (ảnh, class, annotation, trạng thái duyệt), tự lưu (autosave cạnh ảnh
  dạng .labeldesk.json hoặc project file), mở project khôi phục đủ.
- Xuất: YOLO TXT (box; OBB 8 tọa độ; polygon/đường/điểm xuất bbox bao + ghi chú README),
  Labelme JSON (shape thật), COCO JSON. Tùy chọn chỉ xuất nhãn đã duyệt.
- Model ONNX: Import model .onnx, đọc input shape (NHWC; nếu NCHW thì tự nhận diện theo shape
  và hỗ trợ cả hai, mặc định NHWC), classes từ file .txt cạnh model hoặc metadata names nếu có,
  ngưỡng confidence + IoU NMS chỉnh được (PredictSettings), predict ảnh hiện tại,
  predict vùng chọn (Region: kéo vùng rồi predict trong vùng, map tọa độ về ảnh gốc),
  chia ô (Tile: cắt tile overlap, predict từng ô, gộp NMS toàn ảnh), batch predict cả thư mục
  có progress + hủy. Output YOLO phổ biến: [1,N,4+nc] hoặc [1,4+nc,N] (tự nhận diện), cxcywh chuẩn hóa
  hoặc pixel theo input size. Kết quả predict thành annotation sửa được, đánh dấu nguồn predict.
- Chỉnh hiển thị ảnh: độ sáng/tương phản/gamma (áp dụng khi xem, không sửa file gốc), reset.
- Theme sáng/tối chuyển đổi thật.
- Tính năng pro thêm: thống kê project (số ảnh/nhãn theo class, % đã duyệt), nhân bản nhãn
  (Ctrl+D), khóa tỉ lệ khi resize bằng Shift, snap vào cạnh ảnh, cảnh báo nhãn trùng IoU cao,
  xuất kèm classes.txt + data.yaml cho YOLO.

Cấu trúc: LabelDesk.sln, src/LabelDesk/LabelDesk.csproj (UseWPF, net8.0-windows, nullable enable),
code chia file hợp lý (Models/, Services/, ViewModels hoặc code-behind có tổ chức),
.github/workflows/windows-build.yml: windows-latest, setup-dotnet 8, build Release,
publish self-contained win-x64 single-file? (self-contained folder zip), upload artifact;
khi push tag v* thì tạo Release đính zip. README tiếng Việt: cách build Visual Studio,
cách dùng, định dạng model ONNX NHWC, phím tắt. .gitignore chuẩn .NET, không commit bin/obj.

Chất lượng: không placeholder/TODO chết, xử lý lỗi bằng thông báo rõ ràng, async cho predict/batch
không treo UI, dispose ONNX session/Mat đúng cách. Code phải biên dịch được bằng
`dotnet build -c Release` trên Windows (CI kiểm chứng). Tránh API chỉ có trên bản .NET khác.
XAML: mọi DynamicResource key dùng phải tồn tại ở cả hai palette; mọi handler phải tồn tại.
