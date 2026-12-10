# LabelDesk

Ứng dụng gán nhãn ảnh chuyên nghiệp trên Windows viết bằng **WPF .NET 8**, tích hợp suy luận **ONNX Runtime** (mặc định input **NHWC** và tự nhận diện **NCHW**) cùng **OpenCvSharp4**.

## Tính năng chính

### 1. Quản lý ảnh & Lưu nhãn theo Mode (không dùng file project `.labeldesk.json`)
- Mở ảnh đơn/nhiều ảnh, mở cả thư mục (`jpg`, `jpeg`, `png`, `bmp`, `webp`, `tif`, `tiff`), hoặc **kéo thả (Drag & Drop)** trực tiếp ảnh/thư mục vào cửa sổ ứng dụng.
- **Không dùng file project `.labeldesk.json`**: mỗi ảnh lưu 1 file nhãn trực tiếp cạnh ảnh theo **Mode xuất** đang chọn. Khi mở ảnh hoặc thư mục, ứng dụng tự động nạp lại file nhãn cạnh ảnh (nếu có).
- **Mode xuất (`Labelme | YOLO TXT | COCO`) + 1 nút Xuất duy nhất**:
  - **Labelme JSON**: lưu `<tên ảnh>.json` chuẩn Labelme v5 cạnh từng ảnh (giữ đủ shape thật: `rectangle`, `polygon`, `linestrip`, `point`, cờ `obb`, `reviewed`, `completed`). Khi mở lại ảnh tự nạp đầy đủ nhãn.
  - **YOLO TXT**: lưu `<tên ảnh>.txt` cạnh từng ảnh (Box: `class_id cx cy w h`, OBB: `class_id x1 y1 x2 y2 x3 y3 x4 y4`, Polygon/Đường/Điểm: quy đổi bbox bao) kèm `classes.txt` cạnh ảnh để nạp lại đúng tên lớp khi mở thư mục. Khi bấm **Xuất**, tạo đầy đủ thư mục `labels/`, `classes.txt`, `data.yaml` và `README.txt`.
  - **COCO JSON**: vì định dạng COCO chuẩn là file tổng hợp theo tập ảnh (không phù hợp tách file lẻ từng ảnh), ở mode COCO tính năng Tự lưu & `Ctrl+S` sẽ ghi/cập nhật file `annotations_coco.json` ngay trong thư mục ảnh, và tự nạp lại nhãn cho từng ảnh theo `file_name` khi mở lại thư mục.
  - Hỗ trợ tùy chọn **Chỉ xuất nhãn đã duyệt** khi bấm **Xuất**.
- **Tự lưu khi chuyển ảnh**: khi bật **Tự lưu**, mọi thao tác sửa nhãn và mọi đường chuyển ảnh (**Next / Prev** bằng nút hoặc phím tắt, nhảy ảnh chưa nhãn, click danh sách ảnh, mở ảnh/thư mục mới, đóng app) đều tự động lưu file nhãn ảnh cũ trước khi rời đi. Khi tắt **Tự lưu**, app không tự ghi file (dùng `Ctrl+S` hoặc nút **Lưu nhãn** để lưu thủ công).
- **Giữ nhãn ảnh trước**: tự sao chép nhanh nhãn từ ảnh trước khi chuyển sang ảnh chưa có nhãn.
- **Xóa file nhãn** (đặt cạnh **Giữ nhãn ảnh trước**): hỏi xác nhận rõ ràng trước khi xóa file nhãn cạnh ảnh theo mode đang chọn và xóa toàn bộ nhãn trên màn hình. **Không xóa file ảnh gốc**; lưu ý **Undo không khôi phục file đã xóa trên ổ đĩa**.

### 2. Canvas tương tác & Tối ưu mở ảnh siêu lớn (> 50.000 px)
- **Tối ưu tốc độ mở ảnh & Hỗ trợ ảnh rất lớn (> 50.000 px)**:
  - **Đọc kích thước gốc không giải mã pixel (Header-only)**: đọc `OriginalWidth` / `OriginalHeight` và hướng xoay EXIF trực tiếp từ header ảnh bằng WIC `BitmapDecoder (DelayCreation)` kèm bộ đọc nhị phân thuần C# (PNG, JPEG, BMP, WebP) nên mở thư mục hàng nghìn ảnh hay nạp nhãn YOLO rất nhanh, không tốn RAM.
  - **Giải mã thu nhỏ cho hiển thị (Streaming Downscale)**: ưu tiên dùng **WPF/WIC `BitmapImage`** với `DecodePixelWidth` / `DecodePixelHeight` (đọc stream từ `FileStream`, tự xử lý EXIF orientation), thu nhỏ bản hiển thị về giới hạn tối đa `4.096 px` cạnh dài (hoặc tối đa `8.192 px` với ảnh dải dài/panorama có tỉ lệ khung ≥ 3:1) và trần tổng điểm ảnh `~8,4 MP` (~25–33 MB RAM/ảnh), không phải cấp phát buffer gốc hàng gigapixel. Tự động dự phòng sang **OpenCvSharp** (hỗ trợ `ImreadModes.ReducedColor2/4/8` cho JPEG và resize `Area`) khi Windows thiếu codec WIC (ví dụ `.webp`).
  - **Tải bất đồng bộ không treo UI**: mọi ảnh chưa có trong cache được giải mã trên luồng nền, hiển thị hộp trạng thái **Đang tải ảnh...** trên canvas và vẫn cho phép bấm chuyển **Next / Prev** hoặc chọn ảnh khác ngay (tự hủy tác vụ cũ, chống ghi đè lệch thứ tự).
  - **Cache LRU giới hạn bộ nhớ + Prefetch nền Next / Prev**: cache tối đa **192 MB** (tối đa **7 ảnh** bản hiển thị, tự kiểm tra kích thước/thời gian sửa file trên đĩa để tránh cache cũ), tự động giải mã sẵn ảnh kề **Next / Prev** ở nền để chuyển ảnh gần như tức thì (0 nháy). Nếu người dùng chuyển sang ảnh đang được prefetch dở, tác vụ chính tự dùng chung kết quả đang giải mã thay vì đọc lại từ đầu.
  - **Giữ nguyên tuyệt đối tọa độ ảnh gốc**: toàn bộ tọa độ nhãn (`Box`, `OBB`, `Polygon`, `Polyline`, `Point`, `ROI`), tính toán `Fit / Zoom / 1:1`, thanh cuộn, Snap cạnh, thanh HUD (`W / H / X / Y`), và lưu/xuất nhãn (`Labelme / YOLO / COCO`) đều dùng **`OriginalWidth` / `OriginalHeight`**. Ảnh hiển thị trên canvas chỉ là bản thu nhỏ kéo giãn đúng khung kích thước gốc. Mặt nạ tạm của **Brush / Pen / Eraser** tự giới hạn độ phân giải bộ nhớ an toàn và quy đổi đỉnh Polygon trả về đúng hệ tọa độ gốc.
  - **Báo lỗi rõ ràng, không crash**: ảnh bị thiếu, rỗng (0 byte), hỏng dữ liệu hoặc định dạng không đọc được sẽ hiển thị thông báo nguyên nhân rõ ràng ngay trên canvas (kèm nút **Thử tải lại**), không làm treo hay sập ứng dụng và vẫn chuyển **Next / Prev** bình thường.
  - **Zoom tối thiểu động**: tự tính theo kích thước ảnh/viewport (xuống tới `0,001%`), mở ảnh là **Fit vừa khung** ngay, hiển thị chính xác % zoom (ví dụ `0.85%`, `1.2%`, `100%`).
  - **Giới hạn đã biết**:
    - Bản hiển thị khi phóng to sâu trên ảnh siêu lớn (> 50.000 px) có độ nét tương ứng bản thu nhỏ (~8,4 MP, cạnh tối đa 4.096–8.192 px) chứ chưa dùng tile pyramid động theo vùng zoom; tuy nhiên tọa độ vẽ/chỉnh nhãn vẫn chính xác ở mức sub-pixel theo kích thước ảnh gốc.
    - Một số định dạng nén không hỗ trợ đọc theo dòng (ví dụ PNG xen kẽ Adam7 siêu lớn hoặc TIFF nén đặc biệt vượt giới hạn WIC) và chức năng suy luận **ONNX Predict** (vẫn đọc ảnh gốc đầy đủ qua OpenCV để giữ nguyên độ chính xác suy luận) vẫn chịu giới hạn RAM / `CV_IO_MAX_IMAGE_PIXELS` của hệ thống khi ảnh quá lớn; nếu vượt giới hạn sẽ báo lỗi rõ ràng mà không sập ứng dụng.
- Phóng to/thu nhỏ mượt theo con trỏ chuột, Pan bằng chuột giữa / giữ `Space` + kéo / công cụ Pan, **Vừa ảnh (Fit)**, **1:1**, **Zoom tới nhãn**.
- Thanh HUD hiển thị tọa độ pixel (`W / H / X / Y`) và kích thước đối tượng đang vẽ, kèm đường gióng (crosshair).
- **Vẽ & chỉnh sửa đa dạng hình học**:
  - **Box** (hình chữ nhật)
  - **Box xoay (OBB)** với tay cầm xoay trực tiếp (giữ `Shift` xoay bước 15°) và nhập góc chính xác
  - **Polygon**:
    - *Khi vẽ*: di chuột vào điểm đầu (khi đã có ≥ 3 đỉnh) để sáng vòng đóng + bấm chuột trái để khép kín, hoặc nhấn `Enter` / chuột phải / double-click để kết thúc, `Backspace` xóa đỉnh cuối, `Esc` hủy.
    - *Khi sửa Polygon đã gán nhãn (công cụ Chọn `V`)*:
      - **Hover cạnh** hiện highlight + điểm `+` xem trước; **bấm chuột trái vào cạnh** để chèn đỉnh mới ngay tại vị trí bấm (có thể giữ kéo luôn).
      - **Hover & kéo đỉnh** để điều chỉnh vị trí (cursor đổi phù hợp).
      - **Xóa đỉnh**: bấm **chuột phải vào đỉnh**, hoặc **bấm chọn đỉnh rồi nhấn `Delete`** (giữ tối thiểu 3 điểm cho Polygon, 2 điểm cho Polyline).
      - Toàn bộ thao tác thêm / xóa / kéo đỉnh đều hỗ trợ **Undo (`Ctrl+Z`) / Redo (`Ctrl+Y`)**.
  - **Cọ vẽ (Brush — `B`)**: tô vùng bằng cọ tròn (phủ bán trong suốt theo màu lớp), tích lũy nhiều nét tô để có thể chuyển sang Tẩy (`E`) chỉnh trước khi chốt; nhấn `Enter`, double-click, bấm **Chốt polygon**, hoặc chuyển công cụ khác để trích **đường viền ngoài** thành nhãn **Polygon** chuẩn (`Esc` hủy).
  - **Bút vẽ tự do (Pen — `N`)**: kéo vẽ viền tự do theo chuột, thả chuột tự khép kín và trích xuất thành nhãn **Polygon**.
  - **Tẩy (Eraser — `E`)**: tẩy vùng cọ đang vẽ hoặc kéo trực tiếp qua nhãn **Polygon** có sẵn để tẩy cắt (chỉ tác dụng lên Polygon). Đổi cỡ Cọ/Tẩy (`2–200 px`) bằng thanh trượt hoặc `[` / `]`.
  - **Đường (Polyline)** và **Điểm (Point)**.
- **Chọn nhãn ngay sau khi vẽ (không tự gán mặc định `"object"`)**:
  - Mọi công cụ vẽ (Box, OBB, Polygon, Brush, Pen, Polyline, Point) sau khi vẽ xong đều mở hộp thoại **Chọn nhãn đối tượng**: gõ để lọc tìm nhanh, chọn từ danh sách hoặc chip **Gần đây**, gõ tên mới để tạo lớp mới, nhấn **`Enter`** xác nhận, nhấn **`Esc` để hủy bỏ đối tượng vừa vẽ** (không thêm vào ảnh).
  - Khi Brush/Pen chốt ra nhiều Polygon cùng lúc, chỉ hỏi chọn nhãn **1 lần cho cả loạt**.
  - Lớp vừa chọn trở thành lớp hoạt động (Active Class) và được gợi ý ở lần vẽ tiếp theo.
- **Chọn nhiều nhãn & Xóa hàng loạt (Danh sách bên phải ↔ Canvas)**:
  - Trên danh sách nhãn bên phải, hỗ trợ **`Ctrl + click`** để chọn/bỏ chọn từng nhãn riêng lẻ, **`Shift + click`** để chọn dải liên tiếp (**`Ctrl + Shift + click`** để cộng dồn nhiều dải), và kéo chuột qua các dòng để chọn dải nhanh; trên canvas cũng hỗ trợ **`Ctrl + click`** để chọn thêm/bỏ chọn từng đối tượng.
  - Nhấn **`Ctrl + A`** khi đang focus danh sách nhãn hoặc canvas để chọn tất cả nhãn của ảnh hiện tại (tự động bỏ qua khi con trỏ nằm trong ô nhập text, không gây xung đột).
  - Toàn bộ nhãn đang chọn được **đồng bộ highlight nổi bật trên canvas** (viền sáng + nét đứt chọn nhiều) và đồng bộ trạng thái trên danh sách nhãn.
  - Nhấn **`Delete`** (hoặc nút **Xóa đã chọn**) để xóa cùng lúc nhiều nhãn đang chọn: khi xóa từ 2 nhãn trở lên sẽ hiện **hộp thoại xác nhận** kèm thống kê nhãn sắp xóa; hỗ trợ **Undo (`Ctrl+Z`) / Redo (`Ctrl+Y`)**, tự động cập nhật danh sách nhãn, số lượng và **tự lưu theo cài đặt Tự lưu hiện có**.
- **Copy / Paste đối tượng (`Ctrl+C` / `Ctrl+V`)**:
  - Sao chép 1 hoặc nhiều nhãn đang chọn và dán sang vị trí lệch nhẹ trong cùng ảnh hoặc **dán sang ảnh khác trong cùng thư mục**; đối tượng dán được chọn ngay để kéo/sửa và hỗ trợ Undo/Redo.
  - Tự động bỏ qua khi con trỏ đang nằm trong ô nhập văn bản (không xung đột copy/paste text).

### 3. Tính năng Pro tăng tốc độ gán nhãn (học hỏi từ LabelImg / Labelme / CVAT / Roboflow / X-AnyLabeling)
- **Khóa lớp (Lock Class — phím `Q` hoặc checkbox cạnh thanh Lớp / trong hộp chọn nhãn)** + **Chip lớp dùng gần đây**: học từ Roboflow & X-AnyLabeling — khi cần gán liên tiếp nhiều đối tượng cùng 1 lớp, bật Khóa lớp để vẽ liên tục không cần xác nhận hộp thoại lặp đi lặp lại; tắt khóa bất cứ lúc nào để quay lại chế độ hỏi từng đối tượng.
- **Ẩn/hiện từng nhãn riêng lẻ (`◉ / ◌` trên từng dòng nhãn + `Ctrl+H` + nút *Hiện tất cả*)**: học từ CVAT & Labelme — giúp ẩn tạm các nhãn dày đặc đang che khuất vùng cần vẽ/chỉnh bên dưới mà không ảnh hưởng dữ liệu xuất (nhãn ẩn không bị chọn nhầm hay tẩy nhầm).
- **Lọc danh sách ảnh & Nhảy nhanh tới ảnh chưa gán nhãn (`U`)**: học từ CVAT & Roboflow — lọc ngay *Tất cả / Chưa gán nhãn / Đã gán nhãn / Chưa xong / Đã xong* và bấm **`Chưa nhãn ›` (`U`)** để nhảy thẳng tới ảnh tiếp theo còn trống nhãn.
- **Kiểm tra chất lượng nhãn (QA Validator)**: học từ Roboflow Health Check — tự động phát hiện và cảnh báo **nhãn trùng IoU ≥ 80%**, **Box/Polygon quá nhỏ (< 6×6 px hoặc < 25 px²)** và **Polygon tự cắt (self-intersecting)** ngay trên canvas, danh sách nhãn và hộp thoại **Thống kê**.
- **Kéo thả ảnh / thư mục (Drag & Drop)**: học từ Labelme / X-AnyLabeling — mở nhanh tập ảnh mà không cần duyệt nhiều hộp thoại.
- **Ghi nhớ cấu hình phiên làm việc & Cài đặt lại phím tắt bền vững**: tự lưu Mode xuất, giao diện Sáng/Tối, Tự lưu, Giữ nhãn ảnh trước, Khóa lớp, Snap cạnh, Hiện nhãn, Cỡ cọ, Lớp dùng gần nhất, Thư mục gần nhất và toàn bộ Phím tắt tùy chỉnh.

### 4. Suy luận AI bằng ONNX Runtime
- Import model `.onnx`, tự đọc shape input (mặc định **NHWC**, tự nhận diện **NCHW**).
- Tự đọc danh sách lớp từ file `.txt` / `.names` / `classes.txt` cạnh model hoặc metadata `names` trong ONNX.
- Tùy chỉnh ngưỡng **Confidence**, **IoU NMS**, **Predict vùng chọn (ROI)**, **Chia ô (Tile)** + gộp NMS toàn ảnh, và **Batch Predict toàn thư mục** có thanh tiến độ & nút hủy.

---

## Vị trí lưu Cấu hình & Logo chương trình

- **File cài đặt bền vững (phím tắt, mode xuất, theme, tùy chọn phiên làm việc)**:
  - `%AppData%\LabelDesk\settings.json` (ví dụ: `C:\Users\<TenNguoiDung>\AppData\Roaming\LabelDesk\settings.json`).
  - Có thể xem đường dẫn trực tiếp trong hộp thoại **Phím tắt (`F1`)** hoặc bấm vào logo **LabelDesk** ở góc trên-trái để mở **Giới thiệu**.
- **Bộ file Logo LabelDesk** (tự thiết kế vector SVG & render bằng Python Pillow, không dùng ảnh bản quyền):
  - Vector gốc: `src/LabelDesk/Assets/logo.svg`
  - Icon ứng dụng đa kích cỡ (`16, 32, 48, 64, 128, 256 px`, gắn vào `<ApplicationIcon>` trong `LabelDesk.csproj` và `Window.Icon`): `src/LabelDesk/Assets/LabelDesk.ico`
  - Logo PNG độ phân giải cao dùng trên Header, EmptyState và hộp thoại Giới thiệu: `src/LabelDesk/Assets/logo-256.png`

---

## Yêu cầu & Cách build trên Windows

### 1. Yêu cầu môi trường
- Windows 10/11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) hoặc **Visual Studio 2022** (chọn workload *.NET desktop development*).

### 2. Build bằng dòng lệnh (.NET CLI)
```powershell
dotnet restore LabelDesk.sln
dotnet build LabelDesk.sln -c Release
dotnet run --project src/LabelDesk/LabelDesk.csproj -c Release
```
(Trên Linux/macOS để kiểm tra biên dịch chéo cho mục tiêu Windows: `dotnet build -c Release -p:EnableWindowsTargeting=true`.)

Đóng gói bản tự chạy (self-contained `win-x64`):
```powershell
dotnet publish src/LabelDesk/LabelDesk.csproj -c Release -r win-x64 --self-contained true -o publish/LabelDesk-win-x64
```

---

## Định dạng Model ONNX hỗ trợ

- **Input Tensor**: `float32`, ảnh RGB chuẩn hóa `/ 255.0`, letterbox giữ tỉ lệ (padding `114, 114, 114`). Mặc định **NHWC** `[1, H, W, 3]`, tự nhận diện **NCHW** `[1, 3, H, W]`.
- **Output Tensor**: `[1, N, 4+nc]` / `[1, 4+nc, N]` (YOLOv8/YOLO11), `[1, N, 5+nc]` / `[1, 5+nc, N]` (YOLOv5), `[1, N, 6]` (đã tích hợp NMS).
- **Danh sách tên lớp**: đọc từ `<ten_model>.txt`, `<ten_model>.names`, `classes.txt`, `labels.txt` cạnh model hoặc metadata `names` trong ONNX.

---

## Bảng phím tắt mặc định (có thể tùy chỉnh trong hộp thoại `F1`)

Tất cả phím tắt bên dưới có thể đổi lại trong hộp thoại **Phím tắt (`F1`)** (có kiểm tra chống trùng phím và nút **Khôi phục mặc định**):

| Phím mặc định | Chức năng |
|---|---|
| `V` | Chọn / di chuyển / sửa đối tượng |
| `H` (hoặc `Space + kéo`) | Di chuyển (Pan) ảnh |
| `W` | Vẽ Box (hình chữ nhật) |
| `R` | Vẽ Box xoay (OBB) |
| `P` | Vẽ Polygon (`Enter` / bấm điểm đầu / double-click kết thúc, `Esc` hủy) |
| `B` | Cọ vẽ vùng -> Polygon (`Enter` / double-click / **Chốt polygon**, `Esc` hủy) |
| `N` | Bút vẽ tự do -> Polygon (kéo viền kín, thả chuột tự tạo Polygon) |
| `E` | Tẩy vùng cọ đang vẽ hoặc tẩy cắt trực tiếp nhãn Polygon có sẵn |
| `[` / `]` | Giảm / tăng kích thước Cọ & Tẩy (`2–200 px`) |
| `L` | Vẽ Đường (Polyline) |
| `K` | Đánh dấu Điểm (Point) |
| `G` | Vẽ Vùng Predict (ROI) |
| `Ctrl + S` | Lưu file nhãn ảnh hiện tại theo mode xuất đang chọn |
| `Ctrl + Z` / `Ctrl + Y` | Hoàn tác (Undo) / Làm lại (Redo) |
| `Ctrl + C` / `Ctrl + V` | Sao chép / Dán nhãn (hỗ trợ dán sang ảnh khác trong thư mục) |
| `Ctrl + D` | Nhân bản nhãn đang chọn |
| `Ctrl + A` | Chọn tất cả nhãn của ảnh hiện tại (khi focus danh sách/canvas, không xung đột ô nhập text) |
| `Ctrl + H` | Ẩn / hiện nhãn đang chọn |
| `Q` | Bật / tắt **Khóa lớp** để vẽ nhanh không hỏi lại |
| `Delete` | Xóa đỉnh Polygon đang chọn (khi đang focus canvas và chọn đỉnh) hoặc xóa 1 / nhiều nhãn đang chọn (có hộp xác nhận khi xóa nhiều, Undo/Redo được) |
| `F2` | Đổi nhãn / chỉnh góc OBB |
| `M` | Duyệt / bỏ duyệt nhãn đang chọn |
| `A` / `←` và `D` / `→` | Ảnh trước / Ảnh tiếp theo |
| `U` | Nhảy nhanh tới ảnh chưa gán nhãn tiếp theo |
| `C` | Đánh dấu xong / bỏ đánh dấu xong ảnh hiện tại |
| `F` / `0` / `Z` | Vừa ảnh (Fit) / Tỉ lệ 1:1 / Zoom tới nhãn |
| `F1` | Mở hộp thoại **Cài đặt & bảng phím tắt** |
| `1` – `9` | Chọn nhanh lớp nhãn 1 đến 9 (cố định) |
| `Ctrl + click` | Chọn / bỏ chọn thêm từng nhãn riêng lẻ trên danh sách nhãn hoặc canvas (cố định) |
| `Shift + click` / kéo dòng | Chọn dải nhiều nhãn liên tiếp trên danh sách nhãn (`Ctrl + Shift + click` cộng dồn dải) (cố định) |
| `Bấm vào cạnh Polygon` | Chèn đỉnh mới trên cạnh của Polygon đang chọn (cố định) |
| `Chuột phải đỉnh / Chọn đỉnh + Delete` | Xóa đỉnh của Polygon đang chọn (tối thiểu 3 điểm) |
| `Backspace` | Xóa đỉnh cuối khi đang vẽ Polygon / Đường (cố định) |
| `Shift + kéo góc / xoay` | Khóa tỉ lệ khi resize / xoay bước 15° cho OBB (cố định) |
