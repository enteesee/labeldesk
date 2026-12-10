# LabelDesk UI Polish + Polygon Close Hover — Spec (10/12/2026)

## Mục tiêu
UI đẹp hơn, đẳng cấp thương mại như Linear/Screen Studio. Giữ nguyên mọi tính năng
(gồm Brush/Pen/Eraser vừa thêm). Chỉ sửa UI/XAML/style + tương tác hover đóng polygon.
KHÔNG đụng logic predict/ONNX, export, model.

## Phạm vi file được sửa
- src/LabelDesk/MainWindow.xaml
- src/LabelDesk/Themes/Controls.xaml, DarkPalette.xaml, LightPalette.xaml
- src/LabelDesk/Dialogs/*.xaml (chỉ style/layout)
- src/LabelDesk/Controls/ImageSurface.cs (CHỈ phần hover điểm đầu polygon + cursor + vẽ draft)
- README.md (ghi chú ngắn nếu cần)
Cấm sửa: Services/*, Models/*, MainWindow.xaml.cs trừ khi bắt buộc cho hover
(ưu tiên không), *.csproj.

## Yêu cầu UI
1. Cả theme sáng/tối: màu nhất quán qua DynamicResource palette, không hardcode màu
   lệch theme. Accent tiết chế, nền panel phân tầng rõ, viền mềm (LineSoft).
2. Typography: Segoe UI Variable/Segoe UI, cỡ chữ theo thang rõ (tiêu đề panel
   11px semibold uppercase tracking nhẹ nếu hợp, body 12-13, phụ 11 muted).
3. Spacing nhất quán bội số 4 (4/8/12/16), panel gọn, bo góc 6-10 cho card/nút,
   nút cao 28-32, tool rail nút vuông ~36-40 icon rõ 18-20px.
4. Trạng thái hover/pressed/active(selected tool)/disabled/focus rõ ràng mọi nút,
   toggle, list item, combo, slider, scrollbar mảnh hiện đại.
5. Icon vector rõ nét, đồng bộ độ dày nét; tool đang chọn nổi bật bằng accent bg.
6. Cửa sổ nhỏ không vỡ layout: panel phải cuộn được / co hợp lý, MinWidth/MinHeight
   hợp lý, không chồng chữ, text dài ellipsis + tooltip giữ nguyên.
7. Giữ nguyên x:Name, binding, event handler, tooltip, phím tắt — đổi tên là vỡ code.
8. Dialogs đồng bộ style với cửa sổ chính.

## Polygon close hover (ImageSurface.cs)
Khi đang vẽ Polygon (CanvasTool.Polygon) và đã có >= 3 điểm draft:
- Di chuột về gần điểm đầu (bán kính hit ~12px màn hình, không phụ thuộc zoom —
  quy đổi theo scale hiện tại): điểm đầu sáng/to hơn rõ rệt (vòng highlight
  accent + lõi trắng, to hơn điểm thường ~1.8x), con trỏ đổi thành Hand.
- Bấm chuột trái trong vùng gần điểm đầu: đóng polygon (FinishPolygonOrLine),
  KHÔNG thêm điểm trùng.
- Ra khỏi vùng: điểm đầu về bình thường, con trỏ về mặc định của tool.
- Vẽ preview đoạn nối từ điểm cuối về điểm đầu khi hover (nét đứt accent) nếu dễ.
- Không phá: Enter/right-click/double-click kết thúc, Esc hủy, Line tool giữ nguyên
  (hover đóng chỉ cho Polygon).

## Nghiệm thu
- dotnet build -c Release (EnableWindowsTargeting nếu cần): 0 warning, 0 error.
- Không đổi hành vi tính năng nào khác.
