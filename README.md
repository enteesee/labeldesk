# LabelDesk

Ứng dụng gán nhãn ảnh chuyên nghiệp trên Windows viết bằng **WPF .NET 8**, tích hợp suy luận **ONNX Runtime** (mặc định input **NHWC** và tự nhận diện **NCHW**) cùng **OpenCvSharp4**.

## Tính năng chính

- **Quản lý ảnh & Project**:
  - Mở ảnh đơn/nhiều ảnh hoặc cả thư mục (`jpg`, `jpeg`, `png`, `bmp`, `webp`, `tif`, `tiff`).
  - Lọc nhãn theo **Tất cả / Chưa duyệt / Đã duyệt**, đánh dấu xong ảnh, điều hướng ảnh trước/sau.
  - Tự lưu (`.labeldesk.json` cạnh từng ảnh), lưu/mở file Project JSON đầy đủ (ảnh, lớp nhãn, annotation, cấu hình predict, thông số hiển thị, trạng thái duyệt).
  - **Giữ nhãn ảnh trước** (sao chép nhanh nhãn từ ảnh trước khi sang ảnh chưa có nhãn).
- **Canvas tương tác mượt**:
  - Phóng to/thu nhỏ bằng con lăn chuột theo vị trí con trỏ, Pan bằng chuột giữa / giữ `Space` + kéo / công cụ Pan, **Vừa ảnh (Fit)**, **1:1**, **Zoom tới nhãn**.
  - Thanh HUD hiển thị tọa độ pixel (`W / H / X / Y`) và kích thước hộp đang vẽ, kèm đường gióng (crosshair).
  - **Vẽ & chỉnh sửa đa dạng hình học**:
    - **Box** (hình chữ nhật)
    - **Box xoay (OBB)** với tay cầm xoay trực tiếp (giữ `Shift` xoay theo bước 15°) và nhập góc chính xác
    - **Polygon** (nhấn `Enter` hoặc double-click để kết thúc, `Backspace` xóa đỉnh cuối, `Esc` hủy; double-click cạnh để chèn đỉnh, chuột phải đỉnh để xóa)
    - **Cọ vẽ (Brush — `B`)**: tô vùng bằng cọ tròn (hiển thị lớp phủ bán trong suốt theo màu lớp), tích lũy nhiều nét tô trên mask tạm để có thể chuyển sang Tẩy (`E`) chỉnh sửa trước khi chốt; nhấn `Enter`, double-click, bấm **Chốt polygon**, hoặc chuyển sang công cụ khác để trích xuất **đường viền ngoài (outer contour)** thành nhãn **Polygon** chuẩn (`Esc` để hủy vùng tô). Không lưu raster mask; bỏ qua lỗ rỗng bên trong (chỉ lấy đường viền ngoài).
    - **Bút vẽ tự do (Pen — `N`)**: kéo vẽ đường viền tự do theo chuột; khi thả chuột tự động khép kín và trích xuất đường viền thành nhãn **Polygon** (hỗ trợ cả nét vẽ tự cắt nhau qua cùng pipeline trích contour).
    - **Tẩy (Eraser — `E`)**: tẩy phần vùng tô cọ đang vẽ dở; nếu không có vùng cọ đang vẽ, kéo trực tiếp qua nhãn **Polygon** có sẵn để tẩy cắt (tự động cập nhật đỉnh, tách thành nhiều Polygon nếu bị cắt đôi, hoặc xóa nếu bị tẩy hết — an toàn, chỉ tác dụng lên Polygon). Điều chỉnh kích thước Cọ/Tẩy (`2–200 px` ảnh) bằng thanh trượt hoặc phím `[` / `]`.
    - **Đường (Polyline)** và **Điểm (Point)**
  - Kéo di chuyển, kéo 8 handle đổi kích thước, giữ `Shift` khóa tỉ lệ khi resize, **Snap vào cạnh ảnh**, **Nhân bản nhãn (`Ctrl+D`)**, chọn tất cả/bỏ chọn, **Undo / Redo** đầy đủ.
  - **Cảnh báo nhãn trùng IoU cao** (tự đánh dấu các cặp nhãn có IoU ≥ 80%).
- **Quản lý Class**:
  - Tạo, đổi tên, xóa lớp nhãn, màu sắc riêng cho từng lớp, **ID lớp ổn định** theo project.
- **Suy luận AI bằng ONNX Runtime**:
  - Import model `.onnx`, tự đọc shape input (mặc định **NHWC**, tự nhận diện **NCHW**).
  - Tự đọc danh sách lớp từ file `.txt` / `.names` / `classes.txt` cạnh model hoặc metadata `names` trong ONNX.
  - Tùy chỉnh ngưỡng **Confidence**, **IoU NMS**, chế độ giữ/thay nhãn AI cũ.
  - **Predict ảnh hiện tại**, **Predict vùng chọn (ROI)** (kéo vùng trên ảnh rồi tự map tọa độ về ảnh gốc), **Chia ô (Tile)** với kích thước & chồng lấn tùy chỉnh + gộp NMS toàn ảnh, và **Batch Predict toàn thư mục** có thanh tiến độ & nút hủy (chạy bất đồng bộ, không treo UI).
  - Kết quả suy luận chuyển thành annotation sửa được, có badge nguồn `AI` và điểm tin cậy.
- **Chỉnh hiển thị ảnh & Giao diện**:
  - Chỉnh **Độ sáng**, **Tương phản**, **Gamma** theo thời gian thực khi xem (không làm thay đổi file ảnh gốc).
  - Chuyển đổi giao diện **Tối (Graphite)** / **Sáng (Light)** tức thì.
  - **Thống kê Project**: tổng số ảnh, % hoàn thành, tổng nhãn, % đã duyệt, tỉ lệ thủ công/AI, cảnh báo trùng IoU và phân bố theo từng lớp.
- **Xuất dữ liệu đa định dạng** (hỗ trợ tùy chọn *Chỉ xuất nhãn đã duyệt*):
  - **YOLO TXT**:
    - Box thường: `class_id cx cy w h` (chuẩn hóa `0..1`)
    - OBB: `class_id x1 y1 x2 y2 x3 y3 x4 y4` (4 đỉnh chuẩn hóa `0..1`)
    - Polygon / Đường / Điểm: tự quy đổi sang bounding box bao (`class_id cx cy w h`) kèm file `README.txt` ghi chú.
    - Tự động tạo kèm `classes.txt` và `data.yaml`.
  - **Labelme JSON**: xuất chuẩn Labelme v5 giữ nguyên hình thật (`rectangle`, `polygon`, `linestrip`, `point`).
  - **COCO JSON**: xuất file `annotations_coco.json` chuẩn COCO (`images`, `annotations`, `categories`, `bbox`, `segmentation`, `area`).

---

## Yêu cầu & Cách build trên Windows

### 1. Yêu cầu môi trường
- Windows 10/11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) hoặc **Visual Studio 2022** (chọn workload *.NET desktop development*).

### 2. Build bằng Visual Studio 2022
1. Mở file `LabelDesk.sln` bằng Visual Studio 2022.
2. Đợi NuGet tự động khôi phục các gói `Microsoft.ML.OnnxRuntime`, `OpenCvSharp4`, `OpenCvSharp4.runtime.win`.
3. Chọn cấu hình **Release** và nhấn **Build Solution (`Ctrl+Shift+B`)** hoặc **Start (`F5`)**.

### 3. Build & Publish bằng dòng lệnh (.NET CLI)
```powershell
dotnet restore LabelDesk.sln
dotnet build LabelDesk.sln -c Release
dotnet run --project src/LabelDesk/LabelDesk.csproj -c Release
```

Đóng gói bản tự chạy (self-contained `win-x64`, không cần máy đích cài sẵn .NET):
```powershell
dotnet publish src/LabelDesk/LabelDesk.csproj -c Release -r win-x64 --self-contained true -o publish/LabelDesk-win-x64
```

---

## Định dạng Model ONNX hỗ trợ

- **Input Tensor**:
  - Kiểu dữ liệu: `float32`, ảnh RGB chuẩn hóa `/ 255.0`, tiền xử lý letterbox giữ tỉ lệ (padding màu `114, 114, 114`).
  - **Mặc định NHWC**: `[1, H, W, 3]`.
  - Tự động nhận diện **NCHW** `[1, 3, H, W]` nếu shape đầu vào có `dims[1] == 3` và `dims[3] != 3`.
  - Ô **INPUT** trên thanh Model hỗ trợ `Auto` (lấy kích thước cố định của model hoặc `640` nếu input động) hoặc nhập số tùy chỉnh (ví dụ `640`, `1024`).
- **Output Tensor** (tự nhận diện):
  - `[1, N, 4+nc]` hoặc `[1, 4+nc, N]` (YOLOv8 / YOLO11, `cx, cy, w, h` + class scores).
  - `[1, N, 5+nc]` hoặc `[1, 5+nc, N]` (YOLOv5 có objectness).
  - `[1, N, 6]` (model đã tích hợp NMS: `x1, y1, x2, y2, score, class_id`).
  - Tự phát hiện tọa độ chuẩn hóa (`0..1`) hay theo pixel của kích thước input.
- **Danh sách tên lớp (Classes)**:
  - Ưu tiên đọc file `<ten_model>.txt`, `<ten_model>.names`, `classes.txt` hoặc `labels.txt` nằm cùng thư mục với file `.onnx` (mỗi dòng 1 tên lớp).
  - Nếu không có file text, tự đọc trường `names` trong ONNX `CustomMetadataMap` (hỗ trợ cả dạng Python dict `{0: 'person', ...}` và JSON).

---

## Bảng phím tắt

| Phím tắt | Chức năng |
|---|---|
| `V` | Chọn / di chuyển / sửa đối tượng |
| `H` hoặc `Space + kéo` | Di chuyển (Pan) ảnh |
| `W` | Vẽ Box (hình chữ nhật) |
| `R` | Vẽ Box xoay (OBB) |
| `P` | Vẽ Polygon (`Enter` / double-click kết thúc, `Esc` hủy) |
| `B` | Cọ vẽ vùng -> Polygon (`Enter` / double-click / nút **Chốt polygon** để chốt, `Esc` hủy) |
| `N` | Bút vẽ tự do -> Polygon (kéo viền kín, thả chuột tự tạo Polygon) |
| `E` | Tẩy vùng cọ đang vẽ hoặc tẩy cắt trực tiếp nhãn Polygon có sẵn |
| `[` / `]` | Giảm / tăng kích thước Cọ & Tẩy (`2–200 px`) |
| `L` | Vẽ Đường (Polyline) |
| `K` | Đánh dấu Điểm (Point) |
| `G` | Vẽ Vùng Predict (ROI) |
| `Backspace` | Xóa đỉnh cuối khi đang vẽ Polygon / Đường |
| `Shift + kéo góc` | Khóa tỉ lệ khi resize / xoay bước 15° cho OBB |
| `1` – `9` | Chọn nhanh lớp nhãn 1 đến 9 |
| `A` / `←` và `D` / `→` | Ảnh trước / Ảnh tiếp theo |
| `Ctrl + S` | Lưu project |
| `Ctrl + Z` / `Ctrl + Y` | Hoàn tác (Undo) / Làm lại (Redo) |
| `Ctrl + A` | Chọn tất cả nhãn trong ảnh |
| `Ctrl + D` | Nhân bản nhãn đang chọn |
| `Delete` | Xóa nhãn đang chọn |
| `F2` | Đổi nhãn / chỉnh góc OBB |
| `M` | Duyệt / bỏ duyệt nhãn đang chọn |
| `F` / `0` / `Z` | Vừa ảnh (Fit) / 1:1 / Zoom tới nhãn |
| `F1` | Mở hộp thoại bảng phím tắt |
