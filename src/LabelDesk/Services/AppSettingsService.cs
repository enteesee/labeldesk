using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using LabelDesk.Models;

namespace LabelDesk.Services;

public sealed class AppSettings
{
    public ExportMode ExportMode { get; set; } = ExportMode.Labelme;
    public bool IsLightTheme { get; set; }
    public bool AutoSave { get; set; } = true;
    public bool KeepPreviousLabels { get; set; }
    public bool SnapToEdges { get; set; } = true;
    public bool ShowLabels { get; set; } = true;
    public bool LockActiveClass { get; set; }
    public bool ReviewedOnlyExport { get; set; }
    public double BrushSize { get; set; } = 24.0;
    public string? LastFolderPath { get; set; }
    public List<string> RecentClasses { get; set; } = new();
    public Dictionary<string, string> Shortcuts { get; set; } = new();
}

public static class AppSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LabelDesk");

    public static string SettingsFilePath =>
        Path.Combine(SettingsDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
                return new AppSettings();

            string json = File.ReadAllText(SettingsFilePath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded == null)
                return new AppSettings();

            loaded.RecentClasses ??= new List<string>();
            loaded.Shortcuts ??= new Dictionary<string, string>();
            loaded.BrushSize = Math.Clamp(loaded.BrushSize, 2.0, 200.0);
            return loaded;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // Swallow non-fatal settings persistence errors (e.g. read-only profile)
        }
    }
}
