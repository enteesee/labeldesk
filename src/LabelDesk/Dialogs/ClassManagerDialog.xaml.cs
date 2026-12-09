using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LabelDesk.Models;
using LabelDesk.Services;

namespace LabelDesk.Dialogs;

public partial class ClassManagerDialog : Window
{
    private readonly ObservableCollection<LabelClass> _classes;
    private readonly Func<int> _allocateNextId;
    private readonly Action<int, string> _onRenamed;
    private readonly Action<int> _onDeleted;

    public ClassManagerDialog(
        ObservableCollection<LabelClass> classes,
        Func<int> allocateNextId,
        Action<int, string> onRenamed,
        Action<int> onDeleted)
    {
        InitializeComponent();
        _classes = classes;
        _allocateNextId = allocateNextId;
        _onRenamed = onRenamed;
        _onDeleted = onDeleted;

        ClassList.ItemsSource = _classes;
        ColorSwatches.ItemsSource = PaletteService.PresetColors;
        if (_classes.Count > 0)
            ClassList.SelectedIndex = 0;

        UpdateButtons();
    }

    private void ClassList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClassList.SelectedItem is LabelClass cls)
            ClassNameInput.Text = cls.Name;
        UpdateButtons();
    }

    private void ClassNameInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Add_Click(sender, e);
            e.Handled = true;
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        string name = ClassNameInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            InfoText.Text = "Nhập tên lớp trước khi thêm.";
            return;
        }

        if (_classes.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            InfoText.Text = $"Lớp \"{name}\" đã tồn tại.";
            return;
        }

        int id = _allocateNextId();
        var cls = new LabelClass
        {
            Id = id,
            Name = name,
            ColorHex = PaletteService.GetDefaultHex(id)
        };
        _classes.Add(cls);
        PaletteService.SetClassColor(cls.Id, cls.ColorHex);
        ClassList.SelectedItem = cls;
        InfoText.Text = $"Đã tạo lớp \"{cls.Name}\" (ID {cls.Id}).";
        UpdateButtons();
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (ClassList.SelectedItem is not LabelClass cls) return;
        string name = ClassNameInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            InfoText.Text = "Tên lớp không được để trống.";
            return;
        }

        if (_classes.Any(c => c.Id != cls.Id && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            InfoText.Text = $"Tên lớp \"{name}\" đã bị trùng.";
            return;
        }

        cls.Name = name;
        _onRenamed(cls.Id, name);
        InfoText.Text = $"Đã đổi tên lớp ID {cls.Id} thành \"{name}\".";
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (ClassList.SelectedItem is not LabelClass cls) return;
        if (_classes.Count <= 1)
        {
            InfoText.Text = "Cần giữ lại ít nhất 1 lớp nhãn.";
            return;
        }

        var confirm = MessageBox.Show(
            $"Xóa lớp \"{cls.Name}\" (ID {cls.Id})?\nCác nhãn đã gán lớp này sẽ giữ nguyên tên hiện tại hoặc có thể đổi nhãn lại.",
            "Xác nhận xóa lớp",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        int id = cls.Id;
        _classes.Remove(cls);
        _onDeleted(id);
        if (_classes.Count > 0)
            ClassList.SelectedIndex = 0;
        InfoText.Text = $"Đã xóa lớp ID {id}.";
        UpdateButtons();
    }

    private void PickColor_Click(object sender, RoutedEventArgs e)
    {
        if (ClassList.SelectedItem is not LabelClass cls) return;
        if (sender is Button btn && btn.Tag is string hex)
        {
            cls.ColorHex = hex;
            PaletteService.SetClassColor(cls.Id, hex);
            InfoText.Text = $"Đã đổi màu lớp \"{cls.Name}\" sang {hex}.";
        }
    }

    private void UpdateButtons()
    {
        bool hasSel = ClassList.SelectedItem is LabelClass;
        RenameClassButton.IsEnabled = hasSel;
        DeleteClassButton.IsEnabled = hasSel && _classes.Count > 1;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
