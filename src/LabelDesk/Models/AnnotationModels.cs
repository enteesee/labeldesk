using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace LabelDesk.Models;

public enum ExportMode
{
    Labelme,
    Yolo,
    Coco
}

public enum AnnotationKind
{
    Rect,
    Obb,
    Polygon,
    Polyline,
    Point
}

public enum AnnotationSource
{
    Manual,
    Predicted,
    Copied
}

public enum CanvasTool
{
    Select,
    Pan,
    Rect,
    Obb,
    Polygon,
    Brush,
    Pen,
    Eraser,
    Point,
    Line,
    Region
}

public class ImagePoint
{
    public double X { get; set; }
    public double Y { get; set; }

    public ImagePoint() { }

    public ImagePoint(double x, double y)
    {
        X = x;
        Y = y;
    }

    public ImagePoint Clone() => new(X, Y);
}

public class RegionBox
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }

    public bool IsValid => Width >= 4 && Height >= 4;

    public RegionBox Clone() => new() { X = X, Y = Y, Width = Width, Height = Height };
}

public class LabelClass : INotifyPropertyChanged
{
    private int _id;
    private string _name = string.Empty;
    private string _colorHex = "#1FB6FF";

    public int Id
    {
        get => _id;
        set { if (_id != value) { _id = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayTitle)); } }
    }

    public string Name
    {
        get => _name;
        set { if (_name != value) { _name = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayTitle)); } }
    }

    public string ColorHex
    {
        get => _colorHex;
        set { if (_colorHex != value) { _colorHex = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public string DisplayTitle => $"[{Id}] {Name}";

    public LabelClass Clone() => new() { Id = Id, Name = Name, ColorHex = ColorHex };

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public class AnnotationItem : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N");
    private int _classId;
    private string _className = string.Empty;
    private AnnotationKind _kind = AnnotationKind.Rect;
    private AnnotationSource _source = AnnotationSource.Manual;
    private double _x;
    private double _y;
    private double _width;
    private double _height;
    private double _angleDeg;
    private List<ImagePoint> _points = new();
    private float? _score;
    private bool _reviewed;
    private bool _isHidden;
    private bool _overlapWarning;
    private double _maxOverlapIoU;
    private string _qualityWarning = string.Empty;

    public string Id
    {
        get => _id;
        set { if (_id != value) { _id = value; OnPropertyChanged(); } }
    }

    public int ClassId
    {
        get => _classId;
        set { if (_classId != value) { _classId = value; OnPropertyChanged(); } }
    }

    public string ClassName
    {
        get => _className;
        set
        {
            if (_className != value)
            {
                _className = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayName));
            }
        }
    }

    public AnnotationKind Kind
    {
        get => _kind;
        set
        {
            if (_kind != value)
            {
                _kind = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(KindName));
            }
        }
    }

    public AnnotationSource Source
    {
        get => _source;
        set
        {
            if (_source != value)
            {
                _source = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SourceBadge));
                OnPropertyChanged(nameof(IsPredicted));
            }
        }
    }

    /// <summary>
    /// For Rect: top-left X. For Obb: center X.
    /// </summary>
    public double X
    {
        get => _x;
        set { if (Math.Abs(_x - value) > 1e-9) { _x = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// For Rect: top-left Y. For Obb: center Y.
    /// </summary>
    public double Y
    {
        get => _y;
        set { if (Math.Abs(_y - value) > 1e-9) { _y = value; OnPropertyChanged(); } }
    }

    public double Width
    {
        get => _width;
        set { if (Math.Abs(_width - value) > 1e-9) { _width = value; OnPropertyChanged(); } }
    }

    public double Height
    {
        get => _height;
        set { if (Math.Abs(_height - value) > 1e-9) { _height = value; OnPropertyChanged(); } }
    }

    /// <summary>
    /// Rotation angle in degrees (clockwise) for OBB.
    /// </summary>
    public double AngleDeg
    {
        get => _angleDeg;
        set { if (Math.Abs(_angleDeg - value) > 1e-9) { _angleDeg = value; OnPropertyChanged(); OnPropertyChanged(nameof(KindName)); } }
    }

    /// <summary>
    /// Vertices for Polygon, Polyline, and Point.
    /// </summary>
    public List<ImagePoint> Points
    {
        get => _points;
        set { _points = value ?? new(); OnPropertyChanged(); }
    }

    public float? Score
    {
        get => _score;
        set { if (_score != value) { _score = value; OnPropertyChanged(); } }
    }

    public bool Reviewed
    {
        get => _reviewed;
        set { if (_reviewed != value) { _reviewed = value; OnPropertyChanged(); } }
    }

    [JsonIgnore]
    public bool IsHidden
    {
        get => _isHidden;
        set
        {
            if (_isHidden != value)
            {
                _isHidden = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(VisibilityGlyph));
                OnPropertyChanged(nameof(RowOpacity));
            }
        }
    }

    [JsonIgnore]
    public string VisibilityGlyph => _isHidden ? "◌" : "◉";

    [JsonIgnore]
    public double RowOpacity => _isHidden ? 0.48 : 1.0;

    [JsonIgnore]
    public string QualityWarning
    {
        get => _qualityWarning;
        set
        {
            string v = value ?? string.Empty;
            if (_qualityWarning != v)
            {
                _qualityWarning = v;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OverlapBadge));
            }
        }
    }

    [JsonIgnore]
    public bool OverlapWarning
    {
        get => _overlapWarning;
        set
        {
            if (_overlapWarning != value)
            {
                _overlapWarning = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OverlapBadge));
            }
        }
    }

    [JsonIgnore]
    public double MaxOverlapIoU
    {
        get => _maxOverlapIoU;
        set
        {
            if (Math.Abs(_maxOverlapIoU - value) > 1e-6)
            {
                _maxOverlapIoU = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OverlapBadge));
            }
        }
    }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(ClassName) ? $"class_{ClassId}" : ClassName;

    [JsonIgnore]
    public bool IsPredicted => Source == AnnotationSource.Predicted;

    [JsonIgnore]
    public string SourceBadge => Source switch
    {
        AnnotationSource.Predicted => "AI",
        AnnotationSource.Copied => "Copy",
        _ => string.Empty
    };

    [JsonIgnore]
    public string OverlapBadge
    {
        get
        {
            var parts = new List<string>(2);
            if (OverlapWarning)
                parts.Add($"⚠ Trùng IoU {MaxOverlapIoU:P0}");
            if (!string.IsNullOrEmpty(QualityWarning))
                parts.Add($"⚠ {QualityWarning}");
            return string.Join(" · ", parts);
        }
    }

    [JsonIgnore]
    public string KindName => Kind switch
    {
        AnnotationKind.Rect => "Box",
        AnnotationKind.Obb => $"OBB ({AngleDeg:0.#}°)",
        AnnotationKind.Polygon => $"Polygon ({Points.Count}đ)",
        AnnotationKind.Polyline => $"Đường ({Points.Count}đ)",
        AnnotationKind.Point => "Điểm",
        _ => Kind.ToString()
    };

    public void NotifyVisualChanged()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(KindName));
        OnPropertyChanged(nameof(SourceBadge));
        OnPropertyChanged(nameof(OverlapBadge));
    }

    /// <summary>
    /// Returns the 4 corners of an OBB in image pixel coordinates (TL, TR, BR, BL in local space).
    /// </summary>
    public List<ImagePoint> GetObbCorners()
    {
        double rad = AngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double hw = Width / 2.0;
        double hh = Height / 2.0;

        (double lx, double ly)[] local =
        {
            (-hw, -hh),
            ( hw, -hh),
            ( hw,  hh),
            (-hw,  hh)
        };

        var result = new List<ImagePoint>(4);
        foreach (var (lx, ly) in local)
        {
            double wx = X + lx * cos - ly * sin;
            double wy = Y + lx * sin + ly * cos;
            result.Add(new ImagePoint(wx, wy));
        }
        return result;
    }

    /// <summary>
    /// Axis-aligned bounding box (x, y, width, height) in image pixel coordinates.
    /// </summary>
    public (double X, double Y, double Width, double Height) GetBoundingBox()
    {
        switch (Kind)
        {
            case AnnotationKind.Rect:
                return (X, Y, Math.Max(0, Width), Math.Max(0, Height));

            case AnnotationKind.Obb:
            {
                var corners = GetObbCorners();
                double minX = corners.Min(p => p.X);
                double maxX = corners.Max(p => p.X);
                double minY = corners.Min(p => p.Y);
                double maxY = corners.Max(p => p.Y);
                return (minX, minY, maxX - minX, maxY - minY);
            }

            case AnnotationKind.Polygon:
            case AnnotationKind.Polyline:
            case AnnotationKind.Point:
            {
                if (Points.Count == 0)
                    return (0, 0, 0, 0);
                double minX = Points.Min(p => p.X);
                double maxX = Points.Max(p => p.X);
                double minY = Points.Min(p => p.Y);
                double maxY = Points.Max(p => p.Y);
                return (minX, minY, maxX - minX, maxY - minY);
            }

            default:
                return (0, 0, 0, 0);
        }
    }

    public AnnotationItem Clone(bool newId = false)
    {
        return new AnnotationItem
        {
            Id = newId ? Guid.NewGuid().ToString("N") : Id,
            ClassId = ClassId,
            ClassName = ClassName,
            Kind = Kind,
            Source = Source,
            X = X,
            Y = Y,
            Width = Width,
            Height = Height,
            AngleDeg = AngleDeg,
            Points = Points.Select(p => p.Clone()).ToList(),
            Score = Score,
            Reviewed = Reviewed,
            IsHidden = IsHidden,
            OverlapWarning = OverlapWarning,
            MaxOverlapIoU = MaxOverlapIoU,
            QualityWarning = QualityWarning
        };
    }

    public void Translate(double dx, double dy, double imgWidth, double imgHeight)
    {
        switch (Kind)
        {
            case AnnotationKind.Rect:
            {
                double nx = Math.Clamp(X + dx, 0, Math.Max(0, imgWidth - Width));
                double ny = Math.Clamp(Y + dy, 0, Math.Max(0, imgHeight - Height));
                X = nx;
                Y = ny;
                break;
            }
            case AnnotationKind.Obb:
            {
                X = Math.Clamp(X + dx, 0, imgWidth);
                Y = Math.Clamp(Y + dy, 0, imgHeight);
                break;
            }
            case AnnotationKind.Polygon:
            case AnnotationKind.Polyline:
            case AnnotationKind.Point:
            {
                if (Points.Count == 0) return;
                double minX = Points.Min(p => p.X);
                double maxX = Points.Max(p => p.X);
                double minY = Points.Min(p => p.Y);
                double maxY = Points.Max(p => p.Y);
                double clampedDx = Math.Clamp(dx, -minX, imgWidth - maxX);
                double clampedDy = Math.Clamp(dy, -minY, imgHeight - maxY);
                foreach (var p in Points)
                {
                    p.X += clampedDx;
                    p.Y += clampedDy;
                }
                break;
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public class ImageEntry : INotifyPropertyChanged
{
    private string _filePath = string.Empty;
    private int _width;
    private int _height;
    private bool _completed;
    private List<AnnotationItem> _annotations = new();

    public string FilePath
    {
        get => _filePath;
        set
        {
            if (_filePath != value)
            {
                _filePath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FileName));
                OnPropertyChanged(nameof(Caption));
            }
        }
    }

    public int Width
    {
        get => _width;
        set { if (_width != value) { _width = value; OnPropertyChanged(); } }
    }

    public int Height
    {
        get => _height;
        set { if (_height != value) { _height = value; OnPropertyChanged(); } }
    }

    public bool Completed
    {
        get => _completed;
        set
        {
            if (_completed != value)
            {
                _completed = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Caption));
            }
        }
    }

    public List<AnnotationItem> Annotations
    {
        get => _annotations;
        set
        {
            _annotations = value ?? new();
            OnPropertyChanged();
            OnPropertyChanged(nameof(AnnotationCount));
            OnPropertyChanged(nameof(Caption));
        }
    }

    [JsonIgnore]
    public string FileName => Path.GetFileName(FilePath);

    [JsonIgnore]
    public int AnnotationCount => Annotations.Count;

    [JsonIgnore]
    public string Caption => Annotations.Count > 0 ? $"{FileName}  ({Annotations.Count})" : FileName;

    public void RefreshCaption()
    {
        OnPropertyChanged(nameof(AnnotationCount));
        OnPropertyChanged(nameof(Caption));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? prop = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public class PredictConfig
{
    public float ConfidenceThreshold { get; set; } = 0.25f;
    public float IouThreshold { get; set; } = 0.45f;
    public bool UseTile { get; set; }
    public int TileSize { get; set; } = 640;
    public float TileOverlap { get; set; } = 0.20f;
    public bool UseRegion { get; set; }
    public bool ShowRegion { get; set; } = true;
    public RegionBox? Region { get; set; }
    public bool AppendPredictions { get; set; } = true;
    public int? InputSizeOverride { get; set; }

    public PredictConfig Clone() => new()
    {
        ConfidenceThreshold = ConfidenceThreshold,
        IouThreshold = IouThreshold,
        UseTile = UseTile,
        TileSize = TileSize,
        TileOverlap = TileOverlap,
        UseRegion = UseRegion,
        ShowRegion = ShowRegion,
        Region = Region?.Clone(),
        AppendPredictions = AppendPredictions,
        InputSizeOverride = InputSizeOverride
    };
}

public class ToneConfig
{
    public double Brightness { get; set; } = 0;
    public double Contrast { get; set; } = 100;
    public double Gamma { get; set; } = 1.0;
    public bool Enabled { get; set; } = true;

    public bool IsNeutral =>
        !Enabled || (Math.Abs(Brightness) < 0.01 && Math.Abs(Contrast - 100.0) < 0.01 && Math.Abs(Gamma - 1.0) < 0.005);
}
