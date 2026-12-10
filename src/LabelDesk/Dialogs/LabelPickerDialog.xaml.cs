using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LabelDesk.Models;
using LabelDesk.Services;

namespace LabelDesk.Dialogs;

public partial class LabelPickerDialog : Window
{
    private readonly List<LabelClass> _allClasses;
    private readonly List<string> _recentNames;
    private bool _syncingText;

    public string SelectedClassName { get; private set; } = string.Empty;
    public bool LockClassSelected => LockClassInput.IsChecked == true;

    public LabelPickerDialog(
        IReadOnlyList<LabelClass> classes,
        IReadOnlyList<string> recentClassNames,
        string? suggestedClassName,
        int objectCount = 1,
        bool initialLockChecked = false)
    {
        InitializeComponent();

        _allClasses = classes.OrderBy(c => c.Id).ToList();
        _recentNames = recentClassNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();

        Title = objectCount > 1
            ? $"Chọn nhãn cho {objectCount} đối tượng"
            : "Chọn nhãn đối tượng";
        HeaderPromptText.Text = objectCount > 1
            ? $"GÁN NHÃN CHO {objectCount} POLYGON VỪA TẠO (GÕ TÌM HOẶC TẠO MỚI)"
            : "CHỌN HOẶC NHẬP TÊN LỚP NHÃN (GÕ TÌM HOẶC TẠO MỚI)";

        LockClassInput.IsChecked = initialLockChecked;

        BuildRecentChips();
        RefreshFilteredList(string.Empty, preselectName: suggestedClassName);

        if (!string.IsNullOrWhiteSpace(suggestedClassName))
        {
            _syncingText = true;
            SearchInput.Text = suggestedClassName;
            _syncingText = false;
            UpdateCreateHint(suggestedClassName);
        }

        Loaded += (_, _) =>
        {
            SearchInput.Focus();
            SearchInput.SelectAll();
        };
    }

    private void BuildRecentChips()
    {
        RecentChipsPanel.Children.Clear();
        if (_recentNames.Count == 0)
        {
            RecentPanel.Visibility = Visibility.Collapsed;
            return;
        }

        RecentPanel.Visibility = Visibility.Visible;
        foreach (string name in _recentNames)
        {
            var matched = _allClasses.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
            var btn = new Button
            {
                Style = (Style)FindResource("ToolbarButton"),
                MinHeight = 24,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 0, 6, 4),
                Tag = name
            };

            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (matched != null)
            {
                sp.Children.Add(new Border
                {
                    Width = 8,
                    Height = 8,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = PaletteService.GetBrushFromHex(matched.ColorHex)
                });
            }
            sp.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            });

            btn.Content = sp;
            btn.Click += (_, _) =>
            {
                SelectedClassName = name;
                DialogResult = true;
                Close();
            };
            RecentChipsPanel.Children.Add(btn);
        }
    }

    private void RefreshFilteredList(string filter, string? preselectName = null)
    {
        string q = filter.Trim();
        List<LabelClass> filtered;
        if (string.IsNullOrEmpty(q))
        {
            // Order recent classes first, then remaining by ID
            var recentOrder = _recentNames
                .Select((n, idx) => (n, idx))
                .ToDictionary(x => x.n, x => x.idx, StringComparer.OrdinalIgnoreCase);

            filtered = _allClasses
                .OrderBy(c => recentOrder.TryGetValue(c.Name, out int r) ? r : int.MaxValue)
                .ThenBy(c => c.Id)
                .ToList();
        }
        else
        {
            filtered = _allClasses
                .Where(c => c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            c.Id.ToString().Equals(q, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                .ThenBy(c => c.Id)
                .ToList();
        }

        ClassList.ItemsSource = filtered;

        if (!string.IsNullOrWhiteSpace(preselectName))
        {
            var found = filtered.FirstOrDefault(c => string.Equals(c.Name, preselectName, StringComparison.OrdinalIgnoreCase));
            if (found != null)
                ClassList.SelectedItem = found;
        }
        else if (filtered.Count > 0 && !string.IsNullOrEmpty(q))
        {
            var exact = filtered.FirstOrDefault(c => string.Equals(c.Name, q, StringComparison.OrdinalIgnoreCase));
            ClassList.SelectedItem = exact ?? filtered[0];
        }
        else if (filtered.Count > 0 && ClassList.SelectedItem == null)
        {
            ClassList.SelectedIndex = 0;
        }
    }

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingText) return;
        string text = SearchInput.Text;
        RefreshFilteredList(text);
        UpdateCreateHint(text);
    }

    private void UpdateCreateHint(string text)
    {
        string trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            CreateHintText.Visibility = Visibility.Collapsed;
            return;
        }

        bool exists = _allClasses.Any(c => string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (!exists)
        {
            CreateHintText.Text = $"+ Nhấn Enter để tạo và gán lớp mới: \"{trimmed}\"";
            CreateHintText.Visibility = Visibility.Visible;
        }
        else
        {
            CreateHintText.Visibility = Visibility.Collapsed;
        }
    }

    private void ClassList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClassList.SelectedItem is LabelClass cls && !SearchInput.IsKeyboardFocused)
        {
            _syncingText = true;
            SearchInput.Text = cls.Name;
            _syncingText = false;
            UpdateCreateHint(cls.Name);
        }
    }

    private void ClassList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ClassList.SelectedItem is LabelClass cls)
        {
            SelectedClassName = cls.Name;
            DialogResult = true;
            Close();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Down && ClassList.Items.Count > 0)
        {
            int next = Math.Min(ClassList.Items.Count - 1, ClassList.SelectedIndex + 1);
            ClassList.SelectedIndex = next;
            ClassList.ScrollIntoView(ClassList.SelectedItem);
            if (ClassList.SelectedItem is LabelClass cls)
            {
                _syncingText = true;
                SearchInput.Text = cls.Name;
                SearchInput.CaretIndex = cls.Name.Length;
                _syncingText = false;
                UpdateCreateHint(cls.Name);
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up && ClassList.Items.Count > 0)
        {
            int prev = Math.Max(0, ClassList.SelectedIndex - 1);
            ClassList.SelectedIndex = prev;
            ClassList.ScrollIntoView(ClassList.SelectedItem);
            if (ClassList.SelectedItem is LabelClass cls)
            {
                _syncingText = true;
                SearchInput.Text = cls.Name;
                SearchInput.CaretIndex = cls.Name.Length;
                _syncingText = false;
                UpdateCreateHint(cls.Name);
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            Confirm();
            e.Handled = true;
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Confirm();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Confirm()
    {
        string typed = SearchInput.Text.Trim();
        if (!string.IsNullOrWhiteSpace(typed))
        {
            SelectedClassName = typed;
            DialogResult = true;
            Close();
            return;
        }

        if (ClassList.SelectedItem is LabelClass cls)
        {
            SelectedClassName = cls.Name;
            DialogResult = true;
            Close();
            return;
        }

        MessageBox.Show(
            "Vui lòng chọn một lớp có sẵn hoặc nhập tên lớp mới (hoặc nhấn Esc để hủy đối tượng vừa vẽ).",
            "Chưa chọn nhãn",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        SearchInput.Focus();
    }
}
