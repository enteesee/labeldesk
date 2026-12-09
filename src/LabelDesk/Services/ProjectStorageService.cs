using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using LabelDesk.Models;

namespace LabelDesk.Services;

public static class ProjectStorageService
{
    public static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".tif", ".tiff"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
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

    public static string GetSidecarPath(string imagePath)
    {
        string dir = Path.GetDirectoryName(imagePath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(imagePath);
        return Path.Combine(dir, stem + ".labeldesk.json");
    }

    public static void SaveSidecar(ImageEntry entry, IEnumerable<LabelClass> classes)
    {
        if (string.IsNullOrWhiteSpace(entry.FilePath)) return;

        string sidecarPath = GetSidecarPath(entry.FilePath);
        var data = new ImageSidecarData
        {
            Version = 1,
            ImageFileName = Path.GetFileName(entry.FilePath),
            Width = entry.Width,
            Height = entry.Height,
            Completed = entry.Completed,
            Classes = classes.Select(c => c.Clone()).ToList(),
            Annotations = entry.Annotations.Select(a => a.Clone()).ToList()
        };

        string json = JsonSerializer.Serialize(data, JsonOptions);
        File.WriteAllText(sidecarPath, json);
    }

    public static ImageSidecarData? LoadSidecar(string imagePath)
    {
        string sidecarPath = GetSidecarPath(imagePath);
        if (!File.Exists(sidecarPath)) return null;

        try
        {
            string json = File.ReadAllText(sidecarPath);
            return JsonSerializer.Deserialize<ImageSidecarData>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveProject(string projectPath, ProjectData data)
    {
        string? dir = Path.GetDirectoryName(projectPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(data, JsonOptions);
        File.WriteAllText(projectPath, json);
    }

    public static ProjectData LoadProject(string projectPath)
    {
        if (!File.Exists(projectPath))
            throw new FileNotFoundException($"Không tìm thấy file project: {projectPath}", projectPath);

        string json = File.ReadAllText(projectPath);
        var data = JsonSerializer.Deserialize<ProjectData>(json, JsonOptions);
        if (data == null)
            throw new InvalidDataException("File project JSON không hợp lệ hoặc trống.");

        return data;
    }
}
