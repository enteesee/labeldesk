using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;

namespace LabelDesk.Services;

public enum ShortcutAction
{
    // Tools
    ToolSelect,
    ToolPan,
    ToolRect,
    ToolObb,
    ToolPolygon,
    ToolBrush,
    ToolPen,
    ToolEraser,
    ToolLine,
    ToolPoint,
    ToolRegion,
    BrushSmaller,
    BrushLarger,

    // Label & edit actions
    SaveLabels,
    Undo,
    Redo,
    Copy,
    Paste,
    Duplicate,
    SelectAll,
    Delete,
    Rename,
    ToggleReview,
    ToggleHideSelected,
    ToggleLockClass,

    // Navigation & view
    PrevImage,
    NextImage,
    NextUnlabeledImage,
    MarkDone,
    FitView,
    ActualPixels,
    ZoomToLabel,
    OpenShortcuts
}

public readonly record struct ShortcutBinding(Key Key, ModifierKeys Modifiers)
{
    public bool IsNone => Key == Key.None;

    public bool Matches(Key key, ModifierKeys modifiers)
    {
        if (IsNone) return false;
        var normMods = NormalizeModifiers(modifiers);
        var normKey = NormalizeKey(key);
        if (normMods != Modifiers) return false;
        if (normKey == Key) return true;
        // Allow NumPad0 to match D0 when no modifiers
        if (Key == Key.D0 && normKey == Key.NumPad0) return true;
        return false;
    }

    public string ToDisplayString()
    {
        if (IsNone) return "—";
        var parts = new List<string>(4);
        if ((Modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((Modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((Modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
        parts.Add(FormatKeyName(Key));
        return string.Join(" + ", parts);
    }

    public string ToStorageString()
    {
        if (IsNone) return string.Empty;
        var parts = new List<string>(4);
        if ((Modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((Modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((Modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
        parts.Add(Key.ToString());
        return string.Join("+", parts);
    }

    public static bool TryParse(string? raw, out ShortcutBinding binding)
    {
        binding = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var parts = raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        ModifierKeys mods = ModifierKeys.None;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string p = parts[i];
            if (p.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || p.Equals("Control", StringComparison.OrdinalIgnoreCase))
                mods |= ModifierKeys.Control;
            else if (p.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                mods |= ModifierKeys.Alt;
            else if (p.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                mods |= ModifierKeys.Shift;
            else
                return false;
        }

        string keyToken = parts[^1];
        if (keyToken == "[") keyToken = nameof(Key.OemOpenBrackets);
        else if (keyToken == "]") keyToken = nameof(Key.OemCloseBrackets);
        else if (keyToken.Length == 1 && char.IsDigit(keyToken[0])) keyToken = "D" + keyToken;

        if (!Enum.TryParse<Key>(keyToken, ignoreCase: true, out Key key) || !IsValidShortcutKey(key))
            return false;

        binding = new ShortcutBinding(NormalizeKey(key), NormalizeModifiers(mods));
        return true;
    }

    public static ModifierKeys NormalizeModifiers(ModifierKeys mods)
        => mods & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift);

    public static Key NormalizeKey(Key key)
        => key == Key.NumPad0 ? Key.D0 : key;

    public static bool IsValidShortcutKey(Key key)
    {
        return key is not (
            Key.None or
            Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin or
            Key.System or Key.DeadCharProcessed or
            Key.Escape or Key.Enter or Key.Return or Key.Space or Key.Tab or Key.Back);
    }

    public static string FormatKeyName(Key key) => key switch
    {
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.OemTilde => "`",
        Key.OemPipe => "\\",
        Key.D0 => "0",
        Key.D1 => "1",
        Key.D2 => "2",
        Key.D3 => "3",
        Key.D4 => "4",
        Key.D5 => "5",
        Key.D6 => "6",
        Key.D7 => "7",
        Key.D8 => "8",
        Key.D9 => "9",
        Key.Left => "←",
        Key.Right => "→",
        Key.Up => "↑",
        Key.Down => "↓",
        Key.Delete => "Delete",
        _ => key.ToString()
    };
}

public sealed record ShortcutDescriptor(
    ShortcutAction Action,
    string Group,
    string Label,
    ShortcutBinding DefaultBinding);

public static class ShortcutService
{
    public static readonly IReadOnlyList<ShortcutDescriptor> Descriptors = new List<ShortcutDescriptor>
    {
        // Tools
        new(ShortcutAction.ToolSelect, "CÔNG CỤ VẼ & CHỈNH SỬA", "Chọn / di chuyển / sửa hình", new(Key.V, ModifierKeys.None)),
        new(ShortcutAction.ToolPan, "CÔNG CỤ VẼ & CHỈNH SỬA", "Di chuyển ảnh (Pan)", new(Key.H, ModifierKeys.None)),
        new(ShortcutAction.ToolRect, "CÔNG CỤ VẼ & CHỈNH SỬA", "Vẽ Box (hình chữ nhật)", new(Key.W, ModifierKeys.None)),
        new(ShortcutAction.ToolObb, "CÔNG CỤ VẼ & CHỈNH SỬA", "Vẽ Box xoay (OBB)", new(Key.R, ModifierKeys.None)),
        new(ShortcutAction.ToolPolygon, "CÔNG CỤ VẼ & CHỈNH SỬA", "Vẽ Polygon", new(Key.P, ModifierKeys.None)),
        new(ShortcutAction.ToolBrush, "CÔNG CỤ VẼ & CHỈNH SỬA", "Cọ vẽ vùng -> Polygon (Brush)", new(Key.B, ModifierKeys.None)),
        new(ShortcutAction.ToolPen, "CÔNG CỤ VẼ & CHỈNH SỬA", "Bút vẽ tự do -> Polygon (Pen)", new(Key.N, ModifierKeys.None)),
        new(ShortcutAction.ToolEraser, "CÔNG CỤ VẼ & CHỈNH SỬA", "Tẩy vùng cọ / tẩy cắt Polygon (Eraser)", new(Key.E, ModifierKeys.None)),
        new(ShortcutAction.BrushSmaller, "CÔNG CỤ VẼ & CHỈNH SỬA", "Giảm kích thước Cọ & Tẩy", new(Key.OemOpenBrackets, ModifierKeys.None)),
        new(ShortcutAction.BrushLarger, "CÔNG CỤ VẼ & CHỈNH SỬA", "Tăng kích thước Cọ & Tẩy", new(Key.OemCloseBrackets, ModifierKeys.None)),
        new(ShortcutAction.ToolLine, "CÔNG CỤ VẼ & CHỈNH SỬA", "Vẽ Đường (Polyline)", new(Key.L, ModifierKeys.None)),
        new(ShortcutAction.ToolPoint, "CÔNG CỤ VẼ & CHỈNH SỬA", "Đánh dấu Điểm (Point)", new(Key.K, ModifierKeys.None)),
        new(ShortcutAction.ToolRegion, "CÔNG CỤ VẼ & CHỈNH SỬA", "Vẽ Vùng Predict (ROI)", new(Key.G, ModifierKeys.None)),

        // Label & Edit
        new(ShortcutAction.SaveLabels, "THAO TÁC NHÃN & CHỈNH SỬA", "Lưu file nhãn ảnh hiện tại (theo mode)", new(Key.S, ModifierKeys.Control)),
        new(ShortcutAction.Undo, "THAO TÁC NHÃN & CHỈNH SỬA", "Hoàn tác (Undo)", new(Key.Z, ModifierKeys.Control)),
        new(ShortcutAction.Redo, "THAO TÁC NHÃN & CHỈNH SỬA", "Làm lại (Redo)", new(Key.Y, ModifierKeys.Control)),
        new(ShortcutAction.Copy, "THAO TÁC NHÃN & CHỈNH SỬA", "Sao chép nhãn đang chọn (Copy)", new(Key.C, ModifierKeys.Control)),
        new(ShortcutAction.Paste, "THAO TÁC NHÃN & CHỈNH SỬA", "Dán nhãn đã sao chép (Paste)", new(Key.V, ModifierKeys.Control)),
        new(ShortcutAction.Duplicate, "THAO TÁC NHÃN & CHỈNH SỬA", "Nhân bản nhãn đang chọn", new(Key.D, ModifierKeys.Control)),
        new(ShortcutAction.SelectAll, "THAO TÁC NHÃN & CHỈNH SỬA", "Chọn tất cả nhãn của ảnh hiện tại (danh sách / canvas)", new(Key.A, ModifierKeys.Control)),
        new(ShortcutAction.Delete, "THAO TÁC NHÃN & CHỈNH SỬA", "Xóa đỉnh đang chọn hoặc xóa 1 / nhiều nhãn (hỏi xác nhận khi xóa nhiều)", new(Key.Delete, ModifierKeys.None)),
        new(ShortcutAction.Rename, "THAO TÁC NHÃN & CHỈNH SỬA", "Đổi nhãn / chỉnh góc OBB", new(Key.F2, ModifierKeys.None)),
        new(ShortcutAction.ToggleReview, "THAO TÁC NHÃN & CHỈNH SỬA", "Duyệt / bỏ duyệt nhãn đang chọn", new(Key.M, ModifierKeys.None)),
        new(ShortcutAction.ToggleHideSelected, "THAO TÁC NHÃN & CHỈNH SỬA", "Ẩn / hiện nhãn đang chọn", new(Key.H, ModifierKeys.Control)),
        new(ShortcutAction.ToggleLockClass, "THAO TÁC NHÃN & CHỈNH SỬA", "Bật / tắt Khóa lớp khi vẽ nhanh", new(Key.Q, ModifierKeys.None)),

        // Navigation & View
        new(ShortcutAction.PrevImage, "ĐIỀU HƯỚNG ẢNH & HIỂN THỊ", "Ảnh trước trong thư mục", new(Key.A, ModifierKeys.None)),
        new(ShortcutAction.NextImage, "ĐIỀU HƯỚNG ẢNH & HIỂN THỊ", "Ảnh tiếp theo trong thư mục", new(Key.D, ModifierKeys.None)),
        new(ShortcutAction.NextUnlabeledImage, "ĐIỀU HƯỚNG ẢNH & HIỂN THỊ", "Nhảy tới ảnh chưa gán nhãn tiếp theo", new(Key.U, ModifierKeys.None)),
        new(ShortcutAction.MarkDone, "ĐIỀU HƯỚNG ẢNH & HIỂN THỊ", "Đánh dấu xong / bỏ đánh dấu xong ảnh", new(Key.C, ModifierKeys.None)),
        new(ShortcutAction.FitView, "ĐIỀU HƯỚNG ẢNH & HIỂN THỊ", "Vừa khung ảnh (Fit)", new(Key.F, ModifierKeys.None)),
        new(ShortcutAction.ActualPixels, "ĐIỀU HƯỚNG ẢNH & HIỂN THỊ", "Xem tỉ lệ 1:1 (Actual pixels)", new(Key.D0, ModifierKeys.None)),
        new(ShortcutAction.ZoomToLabel, "ĐIỀU HƯỚNG ẢNH & HIỂN THỊ", "Zoom tới nhãn đang chọn", new(Key.Z, ModifierKeys.None)),
        new(ShortcutAction.OpenShortcuts, "ĐIỀU HƯỚNG ẢNH & HIỂN THỊ", "Mở cài đặt & bảng phím tắt", new(Key.F1, ModifierKeys.None)),
    };

    private static readonly Dictionary<ShortcutAction, ShortcutDescriptor> DescriptorMap =
        Descriptors.ToDictionary(d => d.Action);

    public static Dictionary<ShortcutAction, ShortcutBinding> CreateDefaults()
        => Descriptors.ToDictionary(d => d.Action, d => d.DefaultBinding);

    public static Dictionary<ShortcutAction, ShortcutBinding> LoadFromStorage(Dictionary<string, string>? stored)
    {
        var result = CreateDefaults();
        if (stored == null || stored.Count == 0)
            return result;

        var candidate = new Dictionary<ShortcutAction, ShortcutBinding>(result);
        foreach (var kv in stored)
        {
            if (Enum.TryParse<ShortcutAction>(kv.Key, ignoreCase: true, out var action) &&
                ShortcutBinding.TryParse(kv.Value, out var binding))
            {
                candidate[action] = binding;
            }
        }

        // Guard against any manually edited duplicate in settings.json: keep defaults on conflict
        var seen = new HashSet<ShortcutBinding>();
        foreach (var desc in Descriptors)
        {
            var b = candidate[desc.Action];
            if (!seen.Add(b))
                return CreateDefaults();
        }

        return candidate;
    }

    public static Dictionary<string, string> ToStorage(IReadOnlyDictionary<ShortcutAction, ShortcutBinding> map)
    {
        var dict = new Dictionary<string, string>(map.Count);
        foreach (var desc in Descriptors)
        {
            if (map.TryGetValue(desc.Action, out var b))
                dict[desc.Action.ToString()] = b.ToStorageString();
        }
        return dict;
    }

    public static ShortcutDescriptor GetDescriptor(ShortcutAction action) => DescriptorMap[action];

    public static bool TryMatch(
        IReadOnlyDictionary<ShortcutAction, ShortcutBinding> map,
        Key key,
        ModifierKeys modifiers,
        out ShortcutAction action)
    {
        foreach (var kv in map)
        {
            if (kv.Value.Matches(key, modifiers))
            {
                action = kv.Key;
                return true;
            }
        }
        action = default;
        return false;
    }

    public static string GetDisplayText(IReadOnlyDictionary<ShortcutAction, ShortcutBinding> map, ShortcutAction action)
    {
        return map.TryGetValue(action, out var b)
            ? b.ToDisplayString()
            : DescriptorMap[action].DefaultBinding.ToDisplayString();
    }
}
