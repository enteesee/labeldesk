# LabelDesk — Yêu cầu bổ sung 08:03–08:04 10/12/2026

Gộp cùng đợt UI polish (docs/UI-POLISH-SPEC.md). Antigravity code, Muse nghiệm thu.
KHÔNG đụng logic predict/ONNX.

## 1. Fit ảnh rất lớn
- Mở ảnh lớn (user nói >50000px) không fit về khung được, mặc định kẹt zoom 5%.
  Nguyên nhân đã thấy: ImageSurface.FitToView clamp zoom tối thiểu 0.05
  (và ZoomByFactor cũng clamp 0.05).
- Sửa: hạ zoom tối thiểu đủ nhỏ cho ảnh khổng lồ (vd 0.001 hoặc tính động theo
  kích thước ảnh/viewport), mở ảnh là fit vừa khung ngay. Zoom tay cũng xuống
  được dưới 5% khi cần. Hiển thị % zoom đúng (vd 1,2% / 0,8%, không làm tròn về 5%).

## 2. Export là MODE xuất
- Labelme / YOLO TXT / COCO chỉ là mode xuất: chọn 1 mode, xuất theo mode đó.
- UI thể hiện rõ là mode: nhóm chọn mode (radio/segmented "Mode xuất: Labelme |
  YOLO TXT | COCO") + 1 nút "Xuất" duy nhất xuất theo mode đang chọn.
  Bỏ 3 nút xuất riêng lẻ hiện tại (giữ reviewed-only nếu đang có).
- Mode đang chọn cũng là định dạng file nhãn cạnh ảnh cho tự lưu (mục 4):
  Labelme -> <tên ảnh>.json, YOLO -> <tên ảnh>.txt (+ classes.txt/data.yaml
  khi xuất cả thư mục), COCO -> ghi theo cơ chế COCO hiện có cho từng ảnh nếu
  khả thi; nếu COCO không hợp file-từng-ảnh thì ghi rõ trong README và tự lưu
  theo mode COCO xuất file annotations cạnh thư mục ảnh.

## 3. Tự lưu khi Next/Prev
- Bật Tự lưu: chuyển ảnh bằng Next/Prev (nút + phím tắt) là nhãn của ảnh vừa
  rời đã được lưu file, không cần bấm lưu tay. Kiểm tra mọi đường chuyển ảnh
  (click danh sách ảnh, mở thư mục/ảnh khác) đều lưu trước khi rời ảnh cũ.
- Tắt Tự lưu thì không tự ghi.

## 4. Bỏ file project labeldesk.json
- Không dùng file project (.labeldesk.json / sidecar project) nữa: bỏ nút
  Mở project/Lưu project, bỏ sidecar .labeldesk.json cạnh ảnh.
- Mỗi ảnh một file nhãn theo mode xuất đang chọn (mục 2), ghi cạnh ảnh.
  Mở ảnh/thư mục: tự nạp file nhãn cạnh ảnh theo mode đang chọn nếu có
  (Labelme .json / YOLO .txt đọc lại được nhãn; COCO đọc nếu khả thi).
- Classes: giữ danh sách lớp trong app; YOLO đọc classes.txt cạnh ảnh nếu có.
- Dọn code ProjectStorageService phần project/sidecar không còn dùng, không để
  dead code gây warning. Ctrl+S = lưu file nhãn ảnh hiện tại theo mode.

## 5. Xóa file nhãn
- Nút "Xóa file nhãn" đặt cạnh nút/checkbox "Giữ nhãn ảnh trước".
- Bấm: hỏi xác nhận; đồng ý thì xóa file nhãn của ảnh hiện tại (theo mode đang
  chọn; nếu có cả .json/.txt cạnh ảnh thì xóa file của mode hiện tại và báo rõ)
  + xóa nhãn đang hiện trên ảnh. Không xóa file ảnh. Undo không khôi phục file
  đã xóa (ghi tooltip rõ).

## Nghiệm thu
- dotnet build -c Release -p:EnableWindowsTargeting=true: 0 warning, 0 error.
- Giữ nguyên Brush/Pen/Eraser, polygon hover, UI polish đợt này.

## 6. Polygon đã label: thêm/xóa/kéo điểm (08:05)
- Chọn polygon xong: bấm vào cạnh -> thêm điểm tại vị trí bấm trên cạnh đó.
- Xóa điểm: chuột phải vào điểm hoặc chọn điểm rồi Delete (polygon tối thiểu 3 điểm).
- Kéo điểm sửa vị trí. Undo/redo hoạt động cho thêm/xóa/kéo điểm.
- Hover cạnh/điểm có highlight + cursor phù hợp; cập nhật ShortcutsDialog/README cách thao tác.

## 7. Vẽ xong object phải hỏi nhãn/class (08:05)
- Mọi tool vẽ (box/OBB/polygon/brush/pen/line/point): vẽ xong mỗi object hiện hộp
  chọn nhãn/class: gõ tìm, chọn từ danh sách, tạo class mới được, Enter xác nhận,
  Esc hủy object vừa vẽ (hoặc giữ chưa gán nếu hợp lý — chọn 1 cách và ghi README).
- KHÔNG tự gán mặc định "object" nữa. Class vừa chọn thành active class cho lần sau
  nhưng vẫn hỏi mỗi object (trừ khi user tick "dùng luôn nhãn này" nếu làm thêm).
- Brush/pen chốt ra nhiều polygon cùng lúc: hỏi 1 lần cho cả loạt.

## 8. Copy/paste object Ctrl+C / Ctrl+V (08:05)
- Ctrl+C copy object đang chọn; Ctrl+V dán object mới lệch nhẹ vị trí, cùng nhãn,
  chọn ngay object mới, kéo/sửa được, undo được. Dán sang ảnh khác cùng thư mục được.
- Không xung đột copy text trong ô nhập liệu (chỉ áp dụng khi focus canvas/danh sách).

## 9. Cài đặt lại phím tắt + lưu (08:05)
- Màn hình cài đặt phím tắt: đổi phím cho từng thao tác/tool, kiểm tra trùng phím
  (báo lỗi, không lưu trùng), nút khôi phục mặc định.
- Lưu bền (vd %AppData%/LabelDesk/settings.json) để mở app sau vẫn giữ.
  Báo rõ file lưu ở đâu trong README.

## 10. Tính năng pro học từ tool label thị trường (08:07)
Nghiên cứu nhanh LabelImg/Labelme/CVAT/Roboflow/X-AnyLabeling, chọn tính năng
đáng giá làm thật trong đợt này, ưu tiên tốc độ gán nhãn. Gợi ý (tự quyết danh
sách hợp lý, ghi README đã thêm gì + vì sao):
- Gợi ý nhãn gần nhất / khóa class (lock class: vẽ tiếp không hỏi lại).
- Ẩn/hiện từng nhãn, nhân bản object (duplicate).
- Lọc/sắp xếp ảnh chưa nhãn / đã nhãn / đã duyệt, nhảy tới ảnh chưa nhãn tiếp theo.
- Thống kê nhanh, kiểm tra nhãn lỗi/trùng (IoU trùng, box quá nhỏ, polygon tự cắt).
- Zoom theo chuột mượt, kéo thả thư mục/ảnh vào app.
- Nhớ thư mục/mode/theme/phím tắt gần nhất (settings ở %AppData%/LabelDesk/).
Không làm tính năng nửa vời gây vỡ build; thà ít mà chạy thật.

## 11. Logo chương trình (08:07)
- Tạo logo LabelDesk đẹp chuyên nghiệp: icon app .ico nhiều cỡ (16/32/48/64/128/256)
  gắn vào csproj (ApplicationIcon), logo hiển thị trong app (header/about).
- Tự vẽ bằng SVG/vector rồi render PNG/ICO bằng công cụ sẵn có (ImageMagick/Pillow),
  không dùng ảnh bản quyền. Ghi rõ file logo ở đâu.
