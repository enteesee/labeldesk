using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LabelDesk.Models;

namespace LabelDesk.Dialogs;

public partial class RenameLabelDialog : Window
{
    public string SelectedClassName { get; private set; } = string.Empty;
    public double? EditedAngleDeg { get; private set; }

    public RenameLabelDialog(IReadOnlyList<LabelClass> classes, string currentName, double? obbAngleDeg = null)
    {
        InitializeComponent();
        ClassList.ItemsSource = classes;
        NameInput.Text = currentName;

        var match = classes.FirstOrDefault(c => string.Equals(c.Name, currentName, StringComparison.OrdinalIgnoreCase));
        if (match != null)
            ClassList.SelectedItem = match;

        if (obbAngleDeg.HasValue)
        {
            AnglePanel.Visibility = Visibility.Visible;
            AngleInput.Text = obbAngleDeg.Value.ToString("0.##", CultureInfo.InvariantCulture);
        }

        Loaded += (_, _) =>
        {
            NameInput.Focus();
            NameInput.SelectAll();
        };
    }

    private void ClassList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ClassList.SelectedItem is LabelClass cls)
            NameInput.Text = cls.Name;
    }

    private void ClassList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ClassList.SelectedItem is LabelClass)
            Confirm();
    }

    private void NameInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Confirm();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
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
        string name = NameInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show("Tên nhãn không được để trống.", "Thông báo", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (AnglePanel.Visibility == Visibility.Visible)
        {
            if (double.TryParse(AngleInput.Text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double ang))
                EditedAngleDeg = ang;
        }

        SelectedClassName = name;
        DialogResult = true;
        Close();
    }
}
