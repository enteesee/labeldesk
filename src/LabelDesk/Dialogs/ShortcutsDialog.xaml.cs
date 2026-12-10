using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LabelDesk.Services;

namespace LabelDesk.Dialogs;

public sealed record FixedShortcutEntry(string Keys, string Description);

public sealed class EditableShortcutRow : INotifyPropertyChanged
{
    private ShortcutBinding _binding;
    private bool _isCapturing;

    public ShortcutAction Action { get; }
    public string Description { get; }

    public ShortcutBinding Binding
    {
        get => _binding;
        set
        {
            if (!_binding.Equals(value))
            {
                _binding = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayKey));
            }
        }
    }

    public bool IsCapturing
    {
        get => _isCapturing;
        set
        {
            if (_isCapturing != value)
            {
                _isCapturing = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayKey));
            }
        }
    }

    public string DisplayKey => IsCapturing ? "Nhấn phím mới..." : Binding.ToDisplayString();

    public EditableShortcutRow(ShortcutAction action, string description, ShortcutBinding binding)
    {
        Action = action;
        Description = description;
        _binding = binding;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? prop = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public sealed record EditableShortcutGroup(string GroupTitle, List<EditableShortcutRow> Entries);

public partial class ShortcutsDialog : Window
{
    private readonly List<EditableShortcutRow> _rows = new();
    private EditableShortcutRow? _capturingRow;

    public Dictionary<ShortcutAction, ShortcutBinding>? ResultShortcuts { get; private set; }

    public ShortcutsDialog(IReadOnlyDictionary<ShortcutAction, ShortcutBinding> currentShortcuts)
    {
        InitializeComponent();

        SettingsPathText.Text = AppSettingsService.SettingsFilePath;

        var grouped = new List<EditableShortcutGroup>();
        foreach (var g in ShortcutService.Descriptors.GroupBy(d => d.Group))
        {
            var entries = new List<EditableShortcutRow>();
            foreach (var d in g)
            {
                var binding = currentShortcuts.TryGetValue(d.Action, out var b) ? b : d.DefaultBinding;
                var row = new EditableShortcutRow(d.Action, d.Label, binding);
                _rows.Add(row);
                entries.Add(row);
            }
            grouped.Add(new EditableShortcutGroup(g.Key, entries));
        }

        GroupsList.ItemsSource = grouped;

        FixedTipsList.ItemsSource = new List<FixedShortcutEntry>
        {
            new("1 – 9", "Chọn nhanh lớp nhãn 1 đến 9"),
            new("Ctrl + click (danh sách / canvas)", "Chọn hoặc bỏ chọn thêm từng nhãn riêng lẻ, đồng bộ highlight trên canvas"),
            new("Shift + click / Kéo trên danh sách", "Chọn dải nhiều nhãn liên tiếp (Ctrl + Shift + click để cộng dồn dải)"),
            new("Space + kéo / Chuột giữa", "Di chuyển (Pan) ảnh"),
            new("Con lăn chuột", "Phóng to / thu nhỏ tại vị trí con trỏ (hỗ trợ ảnh rất lớn < 1%)"),
            new("← / →", "Ảnh trước / Ảnh tiếp theo (phím phụ ngoài phím tùy chỉnh)"),
            new("Enter / Double-click", "Kết thúc vẽ Polygon / Đường hoặc Chốt vùng tô Cọ -> Polygon"),
            new("Esc", "Hủy nét vẽ đang dở / hủy vùng tô Cọ / bỏ chọn"),
            new("Backspace", "Xóa đỉnh cuối khi đang vẽ Polygon / Đường"),
            new("Shift + kéo góc / xoay", "Khóa tỉ lệ khi resize hoặc xoay bước 15° cho OBB"),
            new("Bấm vào cạnh Polygon", "Thêm đỉnh mới tại vị trí bấm trên cạnh của Polygon đang chọn (kéo luôn để chỉnh)"),
            new("Kéo đỉnh Polygon", "Di chuyển vị trí đỉnh của Polygon / Đường đang chọn (Undo/Redo được)"),
            new("Chuột phải đỉnh / Chọn đỉnh + Delete", "Xóa đỉnh của Polygon đang chọn (tối thiểu 3 điểm)"),
            new("Kéo thả vào cửa sổ", "Mở nhanh ảnh hoặc thư mục ảnh bằng Drag & Drop")
        };
    }

    private void CaptureKey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not ShortcutAction action) return;
        var row = _rows.FirstOrDefault(r => r.Action == action);
        if (row == null) return;

        if (_capturingRow != null)
            _capturingRow.IsCapturing = false;

        _capturingRow = row;
        _capturingRow.IsCapturing = true;
        HideConflict();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingRow == null)
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
                e.Handled = true;
            }
            return;
        }

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _capturingRow.IsCapturing = false;
            _capturingRow = null;
            e.Handled = true;
            return;
        }

        // Ignore lone modifier key presses while user holds Ctrl/Alt/Shift
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            e.Handled = true;
            return;
        }

        if (!ShortcutBinding.IsValidShortcutKey(key))
        {
            ShowConflict($"Phím \"{key}\" là phím hệ thống/cố định (Enter, Esc, Space, Tab, Backspace) nên không thể gán.");
            e.Handled = true;
            return;
        }

        var mods = ShortcutBinding.NormalizeModifiers(Keyboard.Modifiers);
        var candidate = new ShortcutBinding(ShortcutBinding.NormalizeKey(key), mods);

        // Check duplicate against all other actions
        var dup = _rows.FirstOrDefault(r => r != _capturingRow && r.Binding.Equals(candidate));
        if (dup != null)
        {
            ShowConflict($"Phím \"{candidate.ToDisplayString()}\" bị trùng với \"{dup.Description}\". Vui lòng chọn phím khác!");
            e.Handled = true;
            return;
        }

        _capturingRow.Binding = candidate;
        _capturingRow.IsCapturing = false;
        _capturingRow = null;
        HideConflict();
        e.Handled = true;
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingRow != null)
        {
            _capturingRow.IsCapturing = false;
            _capturingRow = null;
        }

        var defaults = ShortcutService.CreateDefaults();
        foreach (var row in _rows)
            row.Binding = defaults[row.Action];

        HideConflict();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingRow != null)
        {
            _capturingRow.IsCapturing = false;
            _capturingRow = null;
        }

        // Final defensive duplicate check before saving
        var seen = new Dictionary<ShortcutBinding, EditableShortcutRow>();
        foreach (var row in _rows)
        {
            if (seen.TryGetValue(row.Binding, out var existing))
            {
                ShowConflict($"Không thể lưu: phím \"{row.Binding.ToDisplayString()}\" đang bị trùng giữa \"{existing.Description}\" và \"{row.Description}\".");
                return;
            }
            seen[row.Binding] = row;
        }

        ResultShortcuts = _rows.ToDictionary(r => r.Action, r => r.Binding);
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ShowConflict(string message)
    {
        ConflictText.Text = message;
        ConflictBanner.Visibility = Visibility.Visible;
    }

    private void HideConflict()
    {
        ConflictBanner.Visibility = Visibility.Collapsed;
        ConflictText.Text = string.Empty;
    }
}
