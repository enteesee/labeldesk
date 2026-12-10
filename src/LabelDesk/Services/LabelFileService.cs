using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using LabelDesk.Models;

namespace LabelDesk.Services;

public sealed class LabelDeleteResult
{
    public bool FileExisted { get; set; }
    public string TargetPath { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Manages per-image label files next to images according to the active ExportMode
/// (Labelme: &lt;image&gt;.json, YOLO: &lt;image&gt;.txt + classes.txt, COCO: annotations_coco.json in image folder).
/// </summary>
public static class LabelFileService
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly JsonSerializerOptions WriteJsonOptions = new() { WriteIndented = true };

    public const string CocoSidecarFileName = "annotations_coco.json";

    public static string GetModeDisplayName(ExportMode mode) => mode switch
    {
        ExportMode.Labelme => "Labelme JSON",
        ExportMode.Yolo => "YOLO TXT",
        ExportMode.Coco => "COCO JSON",
        _ => mode.ToString()
    };

    public static string GetLabelFilePath(string imagePath, ExportMode mode)
    {
        string dir = Path.GetDirectoryName(imagePath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(imagePath);
        return mode switch
        {
            ExportMode.Labelme => Path.Combine(dir, stem + ".json"),
            ExportMode.Yolo => Path.Combine(dir, stem + ".txt"),
            ExportMode.Coco => Path.Combine(dir, CocoSidecarFileName),
            _ => Path.Combine(dir, stem + ".json")
        };
    }

    public static List<string> FindOtherModeLabelFiles(string imagePath, ExportMode currentMode)
    {
        var others = new List<string>();
        foreach (ExportMode m in new[] { ExportMode.Labelme, ExportMode.Yolo })
        {
            if (m == currentMode) continue;
            string p = GetLabelFilePath(imagePath, m);
            if (File.Exists(p))
                others.Add(Path.GetFileName(p));
        }
        return others;
    }

    public static string SaveImageLabels(
        ImageEntry entry,
        IReadOnlyList<ImageEntry> allImages,
        IReadOnlyList<LabelClass> classes,
        ExportMode mode)
    {
        if (string.IsNullOrWhiteSpace(entry.FilePath))
            return string.Empty;

        EnsureDimensions(entry);

        switch (mode)
        {
            case ExportMode.Labelme:
                return SaveLabelmeSingle(entry);

            case ExportMode.Yolo:
                return SaveYoloSingle(entry, classes);

            case ExportMode.Coco:
            {
                string dir = Path.GetDirectoryName(entry.FilePath) ?? string.Empty;
                string cocoPath = Path.Combine(dir, CocoSidecarFileName);
                var sameDirImages = allImages
                    .Where(i => string.Equals(Path.GetDirectoryName(i.FilePath), dir, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (sameDirImages.Count == 0)
                    sameDirImages.Add(entry);
                ExportService.ExportCoco(cocoPath, sameDirImages, classes, reviewedOnly: false);
                return cocoPath;
            }

            default:
                return SaveLabelmeSingle(entry);
        }
    }

    public static LabelDeleteResult DeleteImageLabelFile(
        ImageEntry entry,
        IReadOnlyList<ImageEntry> allImages,
        IReadOnlyList<LabelClass> classes,
        ExportMode mode)
    {
        string targetPath = GetLabelFilePath(entry.FilePath, mode);
        var result = new LabelDeleteResult { TargetPath = targetPath };

        if (mode == ExportMode.Coco)
        {
            result.FileExisted = File.Exists(targetPath);
            if (result.FileExisted)
            {
                string dir = Path.GetDirectoryName(entry.FilePath) ?? string.Empty;
                var remaining = allImages
                    .Where(i => i != entry &&
                                string.Equals(Path.GetDirectoryName(i.FilePath), dir, StringComparison.OrdinalIgnoreCase) &&
                                i.Annotations.Count > 0)
                    .ToList();

                if (remaining.Count == 0)
                {
                    File.Delete(targetPath);
                    result.Message = $"Đã xóa {Path.GetFileName(targetPath)} và toàn bộ nhãn của {entry.FileName}.";
                }
                else
                {
                    ExportService.ExportCoco(targetPath, remaining, classes, reviewedOnly: false);
                    result.Message = $"Đã xóa nhãn của {entry.FileName} khỏi {Path.GetFileName(targetPath)}.";
                }
            }
            else
            {
                result.Message = $"Đã xóa nhãn trên ảnh {entry.FileName} (chưa có file {Path.GetFileName(targetPath)} trên ổ đĩa).";
            }
            return result;
        }

        if (File.Exists(targetPath))
        {
            File.Delete(targetPath);
            result.FileExisted = true;
            result.Message = $"Đã xóa file nhãn {Path.GetFileName(targetPath)} và toàn bộ nhãn trên ảnh.";
        }
        else
        {
            result.FileExisted = false;
            result.Message = $"Đã xóa nhãn trên ảnh (chưa có file {Path.GetFileName(targetPath)} trên ổ đĩa).";
        }

        return result;
    }

    public static bool LoadImageLabels(
        ImageEntry entry,
        ExportMode mode,
        Func<string, int?, LabelClass> ensureClass,
        IReadOnlyList<LabelClass> existingClasses,
        Dictionary<string, JsonDocument?>? cocoCache = null)
    {
        if (string.IsNullOrWhiteSpace(entry.FilePath))
            return false;

        return mode switch
        {
            ExportMode.Labelme => LoadLabelmeSingle(entry, ensureClass),
            ExportMode.Yolo => LoadYoloSingle(entry, ensureClass, existingClasses),
            ExportMode.Coco => LoadCocoForImage(entry, ensureClass, cocoCache),
            _ => false
        };
    }

    // =========================================================================
    // LABELME PER-IMAGE SAVE / LOAD
    // =========================================================================

    private static string SaveLabelmeSingle(ImageEntry img)
    {
        string jsonPath = GetLabelFilePath(img.FilePath, ExportMode.Labelme);
        var shapes = new List<object>();

        foreach (var ann in img.Annotations)
        {
            string shapeType;
            List<double[]> pts;
            string desc = ann.Source == AnnotationSource.Predicted && ann.Score.HasValue
                ? $"predicted:{ann.Score.Value.ToString("0.000", Inv)}"
                : "";
            var flags = new Dictionary<string, bool> { ["reviewed"] = ann.Reviewed };

            switch (ann.Kind)
            {
                case AnnotationKind.Rect:
                    shapeType = "rectangle";
                    pts = new List<double[]>
                    {
                        new[] { Math.Round(ann.X, 2), Math.Round(ann.Y, 2) },
                        new[] { Math.Round(ann.X + ann.Width, 2), Math.Round(ann.Y + ann.Height, 2) }
                    };
                    break;

                case AnnotationKind.Obb:
                    shapeType = "polygon";
                    flags["obb"] = true;
                    pts = ann.GetObbCorners()
                        .Select(p => new[] { Math.Round(p.X, 2), Math.Round(p.Y, 2) })
                        .ToList();
                    break;

                case AnnotationKind.Polygon:
                    shapeType = "polygon";
                    pts = ann.Points
                        .Select(p => new[] { Math.Round(p.X, 2), Math.Round(p.Y, 2) })
                        .ToList();
                    break;

                case AnnotationKind.Polyline:
                    shapeType = "linestrip";
                    pts = ann.Points
                        .Select(p => new[] { Math.Round(p.X, 2), Math.Round(p.Y, 2) })
                        .ToList();
                    break;

                case AnnotationKind.Point:
                    shapeType = "point";
                    pts = ann.Points.Take(1)
                        .Select(p => new[] { Math.Round(p.X, 2), Math.Round(p.Y, 2) })
                        .ToList();
                    break;

                default:
                    continue;
            }

            if (pts.Count == 0) continue;

            shapes.Add(new
            {
                label = ann.DisplayName,
                points = pts,
                group_id = (int?)null,
                description = desc,
                shape_type = shapeType,
                flags
            });
        }

        var doc = new
        {
            version = "5.4.1",
            flags = new Dictionary<string, bool> { ["completed"] = img.Completed },
            shapes,
            imagePath = Path.GetFileName(img.FilePath),
            imageData = (string?)null,
            imageHeight = img.Height,
            imageWidth = img.Width
        };

        File.WriteAllText(jsonPath, JsonSerializer.Serialize(doc, WriteJsonOptions), new UTF8Encoding(false));
        return jsonPath;
    }

    private static bool LoadLabelmeSingle(ImageEntry entry, Func<string, int?, LabelClass> ensureClass)
    {
        string jsonPath = GetLabelFilePath(entry.FilePath, ExportMode.Labelme);
        if (!File.Exists(jsonPath))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("shapes", out var shapesEl) || shapesEl.ValueKind != JsonValueKind.Array)
                return false;

            if (root.TryGetProperty("imageWidth", out var wEl) && wEl.TryGetInt32(out int iw) && iw > 0)
                entry.Width = iw;
            if (root.TryGetProperty("imageHeight", out var hEl) && hEl.TryGetInt32(out int ih) && ih > 0)
                entry.Height = ih;

            if (root.TryGetProperty("flags", out var docFlags) &&
                docFlags.ValueKind == JsonValueKind.Object &&
                docFlags.TryGetProperty("completed", out var compEl) &&
                compEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                entry.Completed = compEl.GetBoolean();
            }

            var loaded = new List<AnnotationItem>();
            foreach (var shape in shapesEl.EnumerateArray())
            {
                string label = shape.TryGetProperty("label", out var lblEl) ? (lblEl.GetString() ?? "").Trim() : "";
                if (string.IsNullOrWhiteSpace(label)) continue;

                if (!shape.TryGetProperty("points", out var ptsEl) || ptsEl.ValueKind != JsonValueKind.Array)
                    continue;

                var pts = new List<ImagePoint>();
                foreach (var ptEl in ptsEl.EnumerateArray())
                {
                    if (ptEl.ValueKind == JsonValueKind.Array && ptEl.GetArrayLength() >= 2)
                    {
                        double x = ptEl[0].GetDouble();
                        double y = ptEl[1].GetDouble();
                        pts.Add(new ImagePoint(x, y));
                    }
                }
                if (pts.Count == 0) continue;

                string shapeType = shape.TryGetProperty("shape_type", out var stEl)
                    ? (stEl.GetString() ?? "polygon").ToLowerInvariant()
                    : "polygon";

                bool reviewed = false;
                bool isObbFlag = false;
                if (shape.TryGetProperty("flags", out var sFlags) && sFlags.ValueKind == JsonValueKind.Object)
                {
                    if (sFlags.TryGetProperty("reviewed", out var revEl) && revEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        reviewed = revEl.GetBoolean();
                    if (sFlags.TryGetProperty("obb", out var obbEl) && obbEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        isObbFlag = obbEl.GetBoolean();
                }

                AnnotationSource source = AnnotationSource.Manual;
                float? score = null;
                if (shape.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String)
                {
                    string desc = descEl.GetString() ?? "";
                    if (desc.StartsWith("predicted:", StringComparison.OrdinalIgnoreCase) &&
                        float.TryParse(desc.Substring("predicted:".Length), NumberStyles.Float, Inv, out float sc))
                    {
                        source = AnnotationSource.Predicted;
                        score = sc;
                    }
                }

                var cls = ensureClass(label, null);

                switch (shapeType)
                {
                    case "rectangle" when pts.Count >= 2:
                    {
                        double x1 = Math.Min(pts[0].X, pts[1].X);
                        double y1 = Math.Min(pts[0].Y, pts[1].Y);
                        double x2 = Math.Max(pts[0].X, pts[1].X);
                        double y2 = Math.Max(pts[0].Y, pts[1].Y);
                        loaded.Add(new AnnotationItem
                        {
                            ClassId = cls.Id,
                            ClassName = cls.Name,
                            Kind = AnnotationKind.Rect,
                            Source = source,
                            Score = score,
                            Reviewed = reviewed,
                            X = x1,
                            Y = y1,
                            Width = Math.Max(1, x2 - x1),
                            Height = Math.Max(1, y2 - y1)
                        });
                        break;
                    }

                    case "polygon" when isObbFlag && pts.Count == 4:
                    {
                        var obb = BuildObbFromFourCorners(pts, cls, source, score, reviewed);
                        loaded.Add(obb);
                        break;
                    }

                    case "polygon" when pts.Count >= 3:
                        loaded.Add(new AnnotationItem
                        {
                            ClassId = cls.Id,
                            ClassName = cls.Name,
                            Kind = AnnotationKind.Polygon,
                            Source = source,
                            Score = score,
                            Reviewed = reviewed,
                            Points = pts
                        });
                        break;

                    case "linestrip" when pts.Count >= 2:
                    case "line" when pts.Count >= 2:
                        loaded.Add(new AnnotationItem
                        {
                            ClassId = cls.Id,
                            ClassName = cls.Name,
                            Kind = AnnotationKind.Polyline,
                            Source = source,
                            Score = score,
                            Reviewed = reviewed,
                            Points = pts
                        });
                        break;

                    case "point":
                        loaded.Add(new AnnotationItem
                        {
                            ClassId = cls.Id,
                            ClassName = cls.Name,
                            Kind = AnnotationKind.Point,
                            Source = source,
                            Score = score,
                            Reviewed = reviewed,
                            Points = new List<ImagePoint> { pts[0] }
                        });
                        break;
                }
            }

            entry.Annotations = loaded;
            entry.RefreshCaption();
            return true;
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // YOLO PER-IMAGE SAVE / LOAD (+ classes.txt beside images)
    // =========================================================================

    private static string SaveYoloSingle(ImageEntry img, IReadOnlyList<LabelClass> classes)
    {
        string dir = Path.GetDirectoryName(img.FilePath) ?? string.Empty;
        string txtPath = GetLabelFilePath(img.FilePath, ExportMode.Yolo);

        var orderedClasses = classes.OrderBy(c => c.Id).ToList();
        var classIndexMap = new Dictionary<int, int>();
        for (int i = 0; i < orderedClasses.Count; i++)
            classIndexMap[orderedClasses[i].Id] = i;

        foreach (var ann in img.Annotations)
        {
            if (!classIndexMap.ContainsKey(ann.ClassId))
            {
                int idx = orderedClasses.Count;
                orderedClasses.Add(new LabelClass { Id = ann.ClassId, Name = ann.DisplayName });
                classIndexMap[ann.ClassId] = idx;
            }
        }

        if (orderedClasses.Count > 0 && !string.IsNullOrEmpty(dir))
        {
            string classesPath = Path.Combine(dir, "classes.txt");
            File.WriteAllLines(classesPath, orderedClasses.Select(c => c.Name), new UTF8Encoding(false));
        }

        int imgW = img.Width;
        int imgH = img.Height;
        var lines = new List<string>(img.Annotations.Count);

        if (imgW > 0 && imgH > 0)
        {
            foreach (var ann in img.Annotations)
            {
                int yoloClass = classIndexMap.TryGetValue(ann.ClassId, out int mapped) ? mapped : 0;

                if (ann.Kind == AnnotationKind.Obb)
                {
                    var corners = ann.GetObbCorners();
                    var parts = new List<string>(9) { yoloClass.ToString(Inv) };
                    foreach (var p in corners)
                    {
                        double nx = Math.Clamp(p.X / imgW, 0.0, 1.0);
                        double ny = Math.Clamp(p.Y / imgH, 0.0, 1.0);
                        parts.Add(nx.ToString("0.000000", Inv));
                        parts.Add(ny.ToString("0.000000", Inv));
                    }
                    lines.Add(string.Join(' ', parts));
                }
                else
                {
                    var (bx, by, bw, bh) = ann.GetBoundingBox();
                    if (ann.Kind == AnnotationKind.Point)
                    {
                        bx = Math.Max(0, bx - 2);
                        by = Math.Max(0, by - 2);
                        bw = Math.Min(4, imgW - bx);
                        bh = Math.Min(4, imgH - by);
                    }
                    if (bw <= 0 || bh <= 0) continue;

                    double cx = Math.Clamp((bx + bw * 0.5) / imgW, 0.0, 1.0);
                    double cy = Math.Clamp((by + bh * 0.5) / imgH, 0.0, 1.0);
                    double nw = Math.Clamp(bw / imgW, 0.0, 1.0);
                    double nh = Math.Clamp(bh / imgH, 0.0, 1.0);
                    lines.Add(string.Format(
                        Inv,
                        "{0} {1:0.000000} {2:0.000000} {3:0.000000} {4:0.000000}",
                        yoloClass, cx, cy, nw, nh));
                }
            }
        }

        File.WriteAllLines(txtPath, lines, new UTF8Encoding(false));
        return txtPath;
    }

    private static bool LoadYoloSingle(
        ImageEntry entry,
        Func<string, int?, LabelClass> ensureClass,
        IReadOnlyList<LabelClass> existingClasses)
    {
        string dir = Path.GetDirectoryName(entry.FilePath) ?? string.Empty;
        string txtPath = GetLabelFilePath(entry.FilePath, ExportMode.Yolo);

        // Read classes.txt beside images if present (even if current image has no .txt yet)
        var folderClasses = new List<string>();
        string classesTxt = Path.Combine(dir, "classes.txt");
        if (File.Exists(classesTxt))
        {
            try
            {
                foreach (string raw in File.ReadAllLines(classesTxt))
                {
                    string clean = raw.Trim();
                    if (!string.IsNullOrEmpty(clean))
                        folderClasses.Add(clean);
                }
                for (int i = 0; i < folderClasses.Count; i++)
                    ensureClass(folderClasses[i], i);
            }
            catch
            {
                // Ignore unreadable classes.txt
            }
        }

        if (!File.Exists(txtPath))
            return false;

        EnsureDimensions(entry);
        if (entry.Width <= 0 || entry.Height <= 0)
            return false;

        try
        {
            var orderedExisting = existingClasses.OrderBy(c => c.Id).ToList();
            var loaded = new List<AnnotationItem>();
            int imgW = entry.Width;
            int imgH = entry.Height;

            foreach (string rawLine in File.ReadAllLines(txtPath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;

                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5) continue;
                if (!int.TryParse(parts[0], NumberStyles.Integer, Inv, out int clsIdx) || clsIdx < 0)
                    continue;

                string clsName;
                if (clsIdx < folderClasses.Count)
                    clsName = folderClasses[clsIdx];
                else if (clsIdx < orderedExisting.Count)
                    clsName = orderedExisting[clsIdx].Name;
                else
                    clsName = $"class_{clsIdx}";

                var cls = ensureClass(clsName, clsIdx);

                if (parts.Length == 5)
                {
                    if (TryParseDouble(parts[1], out double cx) &&
                        TryParseDouble(parts[2], out double cy) &&
                        TryParseDouble(parts[3], out double nw) &&
                        TryParseDouble(parts[4], out double nh))
                    {
                        double bw = nw * imgW;
                        double bh = nh * imgH;
                        double bx = cx * imgW - bw * 0.5;
                        double by = cy * imgH - bh * 0.5;
                        loaded.Add(new AnnotationItem
                        {
                            ClassId = cls.Id,
                            ClassName = cls.Name,
                            Kind = AnnotationKind.Rect,
                            Source = AnnotationSource.Manual,
                            X = Math.Clamp(bx, 0, imgW),
                            Y = Math.Clamp(by, 0, imgH),
                            Width = Math.Clamp(bw, 1, imgW),
                            Height = Math.Clamp(bh, 1, imgH)
                        });
                    }
                }
                else if (parts.Length == 9)
                {
                    var pts = new List<ImagePoint>(4);
                    bool ok = true;
                    for (int k = 1; k < 9; k += 2)
                    {
                        if (TryParseDouble(parts[k], out double nx) && TryParseDouble(parts[k + 1], out double ny))
                            pts.Add(new ImagePoint(nx * imgW, ny * imgH));
                        else
                            ok = false;
                    }
                    if (ok && pts.Count == 4)
                    {
                        loaded.Add(BuildObbFromFourCorners(pts, cls, AnnotationSource.Manual, null, false));
                    }
                }
                else if (parts.Length >= 7 && (parts.Length - 1) % 2 == 0)
                {
                    var pts = new List<ImagePoint>();
                    bool ok = true;
                    for (int k = 1; k < parts.Length; k += 2)
                    {
                        if (TryParseDouble(parts[k], out double nx) && TryParseDouble(parts[k + 1], out double ny))
                            pts.Add(new ImagePoint(nx * imgW, ny * imgH));
                        else
                            ok = false;
                    }
                    if (ok && pts.Count >= 3)
                    {
                        loaded.Add(new AnnotationItem
                        {
                            ClassId = cls.Id,
                            ClassName = cls.Name,
                            Kind = AnnotationKind.Polygon,
                            Source = AnnotationSource.Manual,
                            Points = pts
                        });
                    }
                }
            }

            entry.Annotations = loaded;
            entry.RefreshCaption();
            return true;
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // COCO FOLDER-LEVEL LOAD
    // =========================================================================

    private static bool LoadCocoForImage(
        ImageEntry entry,
        Func<string, int?, LabelClass> ensureClass,
        Dictionary<string, JsonDocument?>? cocoCache)
    {
        string cocoPath = GetLabelFilePath(entry.FilePath, ExportMode.Coco);
        if (!File.Exists(cocoPath))
            return false;

        JsonDocument? doc = null;
        bool ownsDoc = false;
        try
        {
            if (cocoCache != null)
            {
                if (!cocoCache.TryGetValue(cocoPath, out doc))
                {
                    doc = JsonDocument.Parse(File.ReadAllText(cocoPath));
                    cocoCache[cocoPath] = doc;
                }
            }
            else
            {
                doc = JsonDocument.Parse(File.ReadAllText(cocoPath));
                ownsDoc = true;
            }

            if (doc == null) return false;
            var root = doc.RootElement;

            var catMap = new Dictionary<int, LabelClass>();
            if (root.TryGetProperty("categories", out var catsEl) && catsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var cEl in catsEl.EnumerateArray())
                {
                    if (cEl.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int cid))
                    {
                        string name = cEl.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? $"class_{cid}") : $"class_{cid}";
                        catMap[cid] = ensureClass(name, cid);
                    }
                }
            }

            if (!root.TryGetProperty("images", out var imgsEl) || imgsEl.ValueKind != JsonValueKind.Array)
                return false;

            string targetName = Path.GetFileName(entry.FilePath);
            int matchedImageId = -1;
            foreach (var imgEl in imgsEl.EnumerateArray())
            {
                string fn = imgEl.TryGetProperty("file_name", out var fnEl) ? (fnEl.GetString() ?? "") : "";
                if (string.Equals(Path.GetFileName(fn), targetName, StringComparison.OrdinalIgnoreCase))
                {
                    if (imgEl.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int iid))
                        matchedImageId = iid;
                    if (imgEl.TryGetProperty("width", out var wEl) && wEl.TryGetInt32(out int iw) && iw > 0)
                        entry.Width = iw;
                    if (imgEl.TryGetProperty("height", out var hEl) && hEl.TryGetInt32(out int ih) && ih > 0)
                        entry.Height = ih;
                    break;
                }
            }

            if (matchedImageId < 0) return false;

            var loaded = new List<AnnotationItem>();
            if (root.TryGetProperty("annotations", out var annsEl) && annsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var aEl in annsEl.EnumerateArray())
                {
                    if (!aEl.TryGetProperty("image_id", out var iidEl) || !iidEl.TryGetInt32(out int iid) || iid != matchedImageId)
                        continue;

                    int catId = aEl.TryGetProperty("category_id", out var cidEl) && cidEl.TryGetInt32(out int c) ? c : 0;
                    var cls = catMap.TryGetValue(catId, out var foundCls)
                        ? foundCls
                        : ensureClass($"class_{catId}", catId);

                    float? score = null;
                    if (aEl.TryGetProperty("score", out var scEl) && scEl.TryGetSingle(out float sc))
                        score = sc;

                    double bx = 0, by = 0, bw = 0, bh = 0;
                    bool hasBbox = aEl.TryGetProperty("bbox", out var bbEl) &&
                                   bbEl.ValueKind == JsonValueKind.Array &&
                                   bbEl.GetArrayLength() >= 4;
                    if (hasBbox)
                    {
                        bx = bbEl[0].GetDouble();
                        by = bbEl[1].GetDouble();
                        bw = bbEl[2].GetDouble();
                        bh = bbEl[3].GetDouble();
                    }

                    List<ImagePoint>? segPoly = null;
                    if (aEl.TryGetProperty("segmentation", out var segEl) &&
                        segEl.ValueKind == JsonValueKind.Array &&
                        segEl.GetArrayLength() > 0 &&
                        segEl[0].ValueKind == JsonValueKind.Array)
                    {
                        var coords = segEl[0];
                        int len = coords.GetArrayLength();
                        if (len >= 6 && len % 2 == 0)
                        {
                            var pts = new List<ImagePoint>(len / 2);
                            for (int k = 0; k < len; k += 2)
                                pts.Add(new ImagePoint(coords[k].GetDouble(), coords[k + 1].GetDouble()));
                            segPoly = pts;
                        }
                    }

                    bool segIsExactRect = hasBbox && segPoly != null && IsAxisAlignedRectPolygon(segPoly, bx, by, bw, bh);
                    if (segPoly != null && !segIsExactRect)
                    {
                        loaded.Add(new AnnotationItem
                        {
                            ClassId = cls.Id,
                            ClassName = cls.Name,
                            Kind = AnnotationKind.Polygon,
                            Source = score.HasValue ? AnnotationSource.Predicted : AnnotationSource.Manual,
                            Score = score,
                            Points = segPoly
                        });
                    }
                    else if (hasBbox && bw > 0 && bh > 0)
                    {
                        loaded.Add(new AnnotationItem
                        {
                            ClassId = cls.Id,
                            ClassName = cls.Name,
                            Kind = AnnotationKind.Rect,
                            Source = score.HasValue ? AnnotationSource.Predicted : AnnotationSource.Manual,
                            Score = score,
                            X = bx,
                            Y = by,
                            Width = bw,
                            Height = bh
                        });
                    }
                }
            }

            entry.Annotations = loaded;
            entry.RefreshCaption();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (ownsDoc) doc?.Dispose();
        }
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private static void EnsureDimensions(ImageEntry entry)
    {
        if ((entry.Width <= 0 || entry.Height <= 0) && File.Exists(entry.FilePath))
        {
            try
            {
                (entry.Width, entry.Height) = ImageProcessingService.GetImageDimensions(entry.FilePath);
            }
            catch
            {
                // Ignore if unreadable
            }
        }
    }

    private static bool TryParseDouble(string token, out double value)
        => double.TryParse(token, NumberStyles.Float, Inv, out value);

    private static AnnotationItem BuildObbFromFourCorners(
        List<ImagePoint> corners,
        LabelClass cls,
        AnnotationSource source,
        float? score,
        bool reviewed)
    {
        double cx = corners.Average(p => p.X);
        double cy = corners.Average(p => p.Y);
        double w = double.Hypot(corners[1].X - corners[0].X, corners[1].Y - corners[0].Y);
        double h = double.Hypot(corners[2].X - corners[1].X, corners[2].Y - corners[1].Y);
        double angleDeg = GeometryHelper.NormalizeAngle(
            Math.Atan2(corners[1].Y - corners[0].Y, corners[1].X - corners[0].X) * 180.0 / Math.PI);

        return new AnnotationItem
        {
            ClassId = cls.Id,
            ClassName = cls.Name,
            Kind = AnnotationKind.Obb,
            Source = source,
            Score = score,
            Reviewed = reviewed,
            X = cx,
            Y = cy,
            Width = Math.Max(4, w),
            Height = Math.Max(4, h),
            AngleDeg = angleDeg
        };
    }

    private static bool IsAxisAlignedRectPolygon(List<ImagePoint> pts, double bx, double by, double bw, double bh)
    {
        if (pts.Count != 4) return false;
        const double eps = 0.75;
        var expected = new[]
        {
            (bx, by),
            (bx + bw, by),
            (bx + bw, by + bh),
            (bx, by + bh)
        };
        for (int i = 0; i < 4; i++)
        {
            if (Math.Abs(pts[i].X - expected[i].Item1) > eps || Math.Abs(pts[i].Y - expected[i].Item2) > eps)
                return false;
        }
        return true;
    }
}
