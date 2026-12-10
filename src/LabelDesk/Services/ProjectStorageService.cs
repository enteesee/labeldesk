using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LabelDesk.Services;

public static class ProjectStorageService
{
    public static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".tif", ".tiff"
    };

    public static bool IsSupportedImage(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && SupportedImageExtensions.Contains(ext);
    }

    public static List<string> ScanImageFolder(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            return new List<string>();

        return Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
            .Where(IsSupportedImage)
            .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
