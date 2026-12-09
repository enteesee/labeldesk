using System;
using System.Collections.Generic;
using System.Windows.Media;

namespace LabelDesk.Services;

public static class PaletteService
{
    private static readonly string[] DefaultHexColors =
    {
        "#1FB6FF", // Cyan Accent
        "#3DDC97", // Emerald
        "#FF9F43", // Amber
        "#F26D75", // Coral Red
        "#A66CFF", // Violet
        "#FFD166", // Yellow
        "#2EC4B6", // Teal
        "#FF6B9D", // Pink
        "#63D471", // Lime
        "#5C9EAD", // Steel Blue
        "#F77F00", // Tangerine
        "#B5838D", // Mauve
        "#4CC9F0", // Sky
        "#E07A5F", // Terracotta
        "#81B29A", // Sage
        "#F4A261"  // Sand
    };

    private static readonly Dictionary<int, string> ClassColorMap = new();
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    public static string GetDefaultHex(int classId)
    {
        int idx = Math.Abs(classId) % DefaultHexColors.Length;
        return DefaultHexColors[idx];
    }

    public static void SetClassColor(int classId, string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;
        ClassColorMap[classId] = hex;
    }

    public static void SyncClasses(IEnumerable<Models.LabelClass> classes)
    {
        ClassColorMap.Clear();
        foreach (var cls in classes)
        {
            if (string.IsNullOrWhiteSpace(cls.ColorHex))
                cls.ColorHex = GetDefaultHex(cls.Id);
            ClassColorMap[cls.Id] = cls.ColorHex;
        }
    }

    public static Color GetColorForClass(int classId)
    {
        string hex = ClassColorMap.TryGetValue(classId, out var custom) ? custom : GetDefaultHex(classId);
        return ParseColor(hex);
    }

    public static SolidColorBrush GetBrushForClass(int classId)
    {
        string hex = ClassColorMap.TryGetValue(classId, out var custom) ? custom : GetDefaultHex(classId);
        return GetBrushFromHex(hex);
    }

    public static SolidColorBrush GetBrushFromHex(string hex)
    {
        if (BrushCache.TryGetValue(hex, out var cached))
            return cached;

        var color = ParseColor(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        BrushCache[hex] = brush;
        return brush;
    }

    public static Color ParseColor(string hex)
    {
        try
        {
            if (!hex.StartsWith('#'))
                hex = "#" + hex;
            var obj = ColorConverter.ConvertFromString(hex);
            if (obj is Color c) return c;
        }
        catch
        {
            // Fallback to default cyan
        }
        return Color.FromRgb(0x1F, 0xB6, 0xFF);
    }

    public static IReadOnlyList<string> PresetColors => DefaultHexColors;
}
