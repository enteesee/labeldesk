using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using LabelDesk.Services;

namespace LabelDesk;

public sealed class ObjectBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int classId)
            return PaletteService.GetBrushForClass(classId);

        if (value is string s)
        {
            if (s.StartsWith('#'))
                return PaletteService.GetBrushFromHex(s);
            if (int.TryParse(s, out int parsed))
                return PaletteService.GetBrushForClass(parsed);
            return PaletteService.GetBrushForClass(Math.Abs(s.GetHashCode()));
        }

        return PaletteService.GetBrushForClass(0);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}

public sealed class NonEmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is string s && !string.IsNullOrWhiteSpace(s)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Binding.DoNothing;
}
