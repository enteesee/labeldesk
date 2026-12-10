using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LabelDesk.Models;
using LabelDesk.Services;
using CvMat = OpenCvSharp.Mat;
using CvRect = OpenCvSharp.Rect;

namespace LabelDesk;

public class ImageSurface : FrameworkElement
{
    private enum DragMode
    {
        None,
        Pan,
        CreateRect,
        CreateObb,
        CreateRegion,
        MoveAnnotations,
        ResizeRect,
        ResizeObb,
        RotateObb,
        DragVertex,
        BrushPaint,
        EraseMask,
        ErasePolygon,
        DrawPen
    }

    private static readonly Typeface LabelTypeface =
        new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private BitmapSource? _imageSource;
    private int _originalWidth;
    private int _originalHeight;
    private IList<AnnotationItem> _annotations = new List<AnnotationItem>();
    private readonly HashSet<string> _selectedIds = new();

    private CanvasTool _activeTool = CanvasTool.Select;
    private bool _showLabels = true;
    private bool _showCrosshair = true;
    private bool _snapToEdges = true;
    private bool _showTileGrid;
    private int _tileSize = 640;
    private float _tileOverlap = 0.2f;
    private bool _showPredictRegion = true;
    private RegionBox? _predictRegion;
    private bool _spaceHeld;

    // Viewport transform: screen = image * Zoom + Offset
    private double _zoom = 1.0;
    private double _offsetX;
    private double _offsetY;
    private bool _hasFittedOnce;

    // Cursor tracking
    private Point _mouseScreenPos;
    private bool _mouseInside;

    // Interaction state
    private DragMode _dragMode = DragMode.None;
    private Point _dragStartScreen;
    private Point _dragStartImg;
    private double _panStartOffsetX;
    private double _panStartOffsetY;

    // Draft drawing state (Rect/OBB/Region/Polygon/Polyline)
    private const double PolygonCloseHitRadiusScreen = 12.0;
    private Point _draftCurrentImg;
    private readonly List<ImagePoint> _draftPoints = new();
    private bool _isHoveringPolygonStart;

    // Brush / Pen / Eraser state (temporary mask only — never persisted as annotation)
    private double _brushSize = 24.0;
    private CvMat? _brushMask;
    private WriteableBitmap? _brushOverlayBitmap;
    private bool _hasBrushMask;
    private ImagePoint _lastStrokeImg = new();
    private readonly List<ImagePoint> _penPoints = new();
    private readonly List<StrokeSegment> _eraserPolygonStrokes = new();
    private CvMat? _lastBrushDotBackup;
    private CvRect _lastBrushDotRect;
    private bool _lastBrushStrokeDragged;
    private int _activeClassId;

    // Edit state
    private AnnotationItem? _editingItem;
    private int _activeHandleIndex = -1; // 0..7 for Rect/OBB corners+edges, or vertex index
    private double _origX, _origY, _origW, _origH, _origAngle;
    private readonly Dictionary<string, AnnotationItem> _moveSnapshots = new();
    private bool _editRecorded;

    // Selected polygon/polyline vertex & edge hover state
    private string? _selectedVertexAnnotationId;
    private int _selectedVertexIndex = -1;
    private int _hoveredVertexIndex = -1;
    private int _hoveredEdgeIndex = -1;
    private Point _hoveredEdgeInsertScreenPt;

    public ImageSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    // =========================================================================
    // EVENTS
    // =========================================================================

    public event Action? ViewportChanged;
    public event Action<string>? PixelHudChanged;
    public event Action<IReadOnlyCollection<string>>? SelectionChanged;
    public event Action<AnnotationItem>? AnnotationCreated;
    public event Action<IReadOnlyList<AnnotationItem>>? AnnotationsCreated;
    public event Action? AnnotationEditStarted;
    public event Action? AnnotationModified;
    public event Action<RegionBox>? PredictRegionChanged;
    public event Action<AnnotationItem>? AnnotationDoubleClicked;
    public event Action<bool>? BrushMaskStateChanged;
    public event Action<string>? StatusMessageRequested;

    // =========================================================================
    // PROPERTIES
    // =========================================================================

    public int OriginalWidth => _originalWidth;

    public int OriginalHeight => _originalHeight;

    public bool HasImage => _imageSource != null && _originalWidth > 0 && _originalHeight > 0;

    public BitmapSource? ImageSource
    {
        get => _imageSource;
        set => SetImage(value, value?.PixelWidth ?? 0, value?.PixelHeight ?? 0, resetView: false);
    }

    /// <summary>
    /// Sets the display bitmap along with the true original image pixel dimensions.
    /// All annotation coordinates, fit/zoom, scrollbars, snapping, and HUD use OriginalWidth/OriginalHeight.
    /// </summary>
    public void SetImage(BitmapSource? displayBitmap, int originalWidth, int originalHeight, bool resetView = true)
    {
        int nextOrigW = displayBitmap != null
            ? (originalWidth > 0 ? originalWidth : displayBitmap.PixelWidth)
            : 0;
        int nextOrigH = displayBitmap != null
            ? (originalHeight > 0 ? originalHeight : displayBitmap.PixelHeight)
            : 0;

        bool sizeChanged = _imageSource == null || displayBitmap == null ||
                           _originalWidth != nextOrigW ||
                           _originalHeight != nextOrigH;

        _imageSource = displayBitmap;
        _originalWidth = nextOrigW;
        _originalHeight = nextOrigH;

        if (displayBitmap == null)
        {
            _hasFittedOnce = false;
            CancelDraft();
            CancelBrushMask();
        }
        else if (resetView || sizeChanged || !_hasFittedOnce)
        {
            if (resetView || sizeChanged)
            {
                CancelDraft();
                CancelBrushMask();
            }
            FitToView();
        }

        InvalidateVisual();
        UpdateHud();
    }

    /// <summary>
    /// Swaps only the rendered display bitmap (e.g. Brightness/Contrast/Gamma LUT update)
    /// without altering OriginalWidth/OriginalHeight, zoom/pan viewport, or active brush mask.
    /// </summary>
    public void UpdateDisplayBitmap(BitmapSource displayBitmap)
    {
        if (displayBitmap == null) return;
        _imageSource = displayBitmap;
        if (_originalWidth <= 0) _originalWidth = displayBitmap.PixelWidth;
        if (_originalHeight <= 0) _originalHeight = displayBitmap.PixelHeight;
        InvalidateVisual();
    }

    public IList<AnnotationItem> Annotations
    {
        get => _annotations;
        set
        {
            _annotations = value ?? new List<AnnotationItem>();
            InvalidateVisual();
        }
    }

    public IReadOnlyCollection<string> SelectedIds => _selectedIds;

    public CanvasTool ActiveTool
    {
        get => _activeTool;
        set
        {
            if (_activeTool != value)
            {
                // Preserve accumulated brush mask when switching between Brush, Eraser, and Pan
                // so the user can pan or erase parts of the painted region before committing.
                // Switching to any other tool auto-commits the painted region into Polygon(s).
                if (_hasBrushMask && value is not (CanvasTool.Brush or CanvasTool.Eraser or CanvasTool.Pan))
                {
                    CommitBrushMask();
                }

                CancelDraft();
                ClearSelectedVertex();
                ClearPolygonEditHover();
                _activeTool = value;
                UpdateCursor();
                UpdateHud();
                InvalidateVisual();
            }
        }
    }

    public bool ShowLabels
    {
        get => _showLabels;
        set { _showLabels = value; InvalidateVisual(); }
    }

    public bool ShowCrosshair
    {
        get => _showCrosshair;
        set { _showCrosshair = value; InvalidateVisual(); }
    }

    public bool SnapToEdges
    {
        get => _snapToEdges;
        set { _snapToEdges = value; }
    }

    public bool ShowTileGrid
    {
        get => _showTileGrid;
        set { _showTileGrid = value; InvalidateVisual(); }
    }

    public int TileSize
    {
        get => _tileSize;
        set { _tileSize = Math.Clamp(value, 128, 4096); InvalidateVisual(); }
    }

    public float TileOverlap
    {
        get => _tileOverlap;
        set { _tileOverlap = Math.Clamp(value, 0f, 0.75f); InvalidateVisual(); }
    }

    public bool ShowPredictRegion
    {
        get => _showPredictRegion;
        set { _showPredictRegion = value; InvalidateVisual(); }
    }

    public RegionBox? PredictRegion
    {
        get => _predictRegion;
        set { _predictRegion = value; InvalidateVisual(); }
    }

    public bool HasActiveDraft => _draftPoints.Count > 0 || _penPoints.Count > 0;

    public bool HasBrushMask => _hasBrushMask;

    public double BrushSize
    {
        get => _brushSize;
        set
        {
            double clamped = Math.Clamp(value, 2.0, 200.0);
            if (Math.Abs(_brushSize - clamped) > 1e-6)
            {
                _brushSize = clamped;
                UpdateHud();
                InvalidateVisual();
            }
        }
    }

    public double Zoom => _zoom;

    public int ActiveClassId
    {
        get => _activeClassId;
        set
        {
            if (_activeClassId != value)
            {
                _activeClassId = value;
                if (_hasBrushMask)
                {
                    RetintBrushOverlay();
                    InvalidateVisual();
                }
            }
        }
    }

    public string ActiveClassName { get; set; } = string.Empty;

    public bool HasSelectedVertex
    {
        get
        {
            if (_selectedVertexIndex < 0 || string.IsNullOrEmpty(_selectedVertexAnnotationId))
                return false;
            if (_selectedIds.Count != 1 || !_selectedIds.Contains(_selectedVertexAnnotationId))
                return false;
            var item = _annotations.FirstOrDefault(a => a.Id == _selectedVertexAnnotationId);
            return item != null &&
                   item.Kind is AnnotationKind.Polygon or AnnotationKind.Polyline &&
                   _selectedVertexIndex < item.Points.Count;
        }
    }

    public bool DeleteSelectedVertex()
    {
        if (!HasSelectedVertex) return false;
        var item = _annotations.FirstOrDefault(a => a.Id == _selectedVertexAnnotationId);
        if (item == null) return false;

        int minPts = item.Kind == AnnotationKind.Polygon ? 3 :
                     item.Kind == AnnotationKind.Polyline ? 2 : int.MaxValue;
        if (item.Points.Count <= minPts)
        {
            StatusMessageRequested?.Invoke(
                item.Kind == AnnotationKind.Polygon
                    ? "Polygon cần tối thiểu 3 điểm, không thể xóa thêm."
                    : "Đường cần tối thiểu 2 điểm, không thể xóa thêm.");
            return true;
        }

        AnnotationEditStarted?.Invoke();
        item.Points.RemoveAt(_selectedVertexIndex);
        if (item.Points.Count <= minPts)
            ClearSelectedVertex();
        else
            _selectedVertexIndex = Math.Clamp(_selectedVertexIndex, 0, item.Points.Count - 1);

        item.NotifyVisualChanged();
        AnnotationModified?.Invoke();
        UpdatePolygonEditHoverState();
        UpdateCursor();
        InvalidateVisual();
        StatusMessageRequested?.Invoke($"Đã xóa 1 đỉnh (còn {item.Points.Count} đỉnh).");
        return true;
    }

    public void ClearSelectedVertex()
    {
        _selectedVertexAnnotationId = null;
        _selectedVertexIndex = -1;
    }

    private void ClearPolygonEditHover()
    {
        _hoveredVertexIndex = -1;
        _hoveredEdgeIndex = -1;
    }

    // =========================================================================
    // SELECTION & VIEWPORT PUBLIC METHODS
    // =========================================================================

    public void SetSelection(IEnumerable<string> ids, bool raiseEvent = false)
    {
        _selectedIds.Clear();
        foreach (var id in ids)
            _selectedIds.Add(id);
        if (_selectedIds.Count != 1 || (_selectedVertexAnnotationId != null && !_selectedIds.Contains(_selectedVertexAnnotationId)))
            ClearSelectedVertex();
        UpdatePolygonEditHoverState();
        UpdateCursor();
        InvalidateVisual();
        if (raiseEvent)
            SelectionChanged?.Invoke(_selectedIds.ToList());
    }

    public void SetSpaceHeld(bool held)
    {
        if (_spaceHeld != held)
        {
            _spaceHeld = held;
            bool wasHovering = _isHoveringPolygonStart;
            UpdatePolygonCloseHoverState();
            UpdateCursor();
            if (wasHovering != _isHoveringPolygonStart)
                InvalidateVisual();
        }
    }

    private double GetMinZoom()
    {
        if (!HasImage)
            return 0.001;

        double availW = Math.Max(32, ActualWidth - 56.0);
        double availH = Math.Max(32, ActualHeight - 56.0);
        double fitZoom = Math.Min(availW / _originalWidth, availH / _originalHeight);
        return Math.Clamp(Math.Min(0.001, fitZoom * 0.25), 0.00001, 0.05);
    }

    public void FitToView()
    {
        if (!HasImage || ActualWidth <= 4 || ActualHeight <= 4)
        {
            _hasFittedOnce = false;
            return;
        }

        double margin = 28.0;
        double availW = Math.Max(32, ActualWidth - margin * 2);
        double availH = Math.Max(32, ActualHeight - margin * 2);

        double zx = availW / _originalWidth;
        double zy = availH / _originalHeight;
        _zoom = Math.Clamp(Math.Min(zx, zy), GetMinZoom(), 40.0);

        double imgW = _originalWidth * _zoom;
        double imgH = _originalHeight * _zoom;
        _offsetX = (ActualWidth - imgW) * 0.5;
        _offsetY = (ActualHeight - imgH) * 0.5;
        _hasFittedOnce = true;

        ApplyScalingMode();
        UpdatePolygonCloseHoverState();
        UpdatePolygonEditHoverState();
        UpdateCursor();
        InvalidateVisual();
        ViewportChanged?.Invoke();
    }

    public void ActualPixels()
    {
        if (!HasImage || ActualWidth <= 4 || ActualHeight <= 4) return;
        _zoom = 1.0;
        _offsetX = (ActualWidth - _originalWidth) * 0.5;
        _offsetY = (ActualHeight - _originalHeight) * 0.5;
        _hasFittedOnce = true;
        ApplyScalingMode();
        UpdatePolygonCloseHoverState();
        UpdateCursor();
        InvalidateVisual();
        ViewportChanged?.Invoke();
    }

    public void ZoomToAnnotation(AnnotationItem item)
    {
        if (_imageSource == null || ActualWidth <= 4 || ActualHeight <= 4) return;

        var (bx, by, bw, bh) = item.GetBoundingBox();
        bw = Math.Max(bw, 24);
        bh = Math.Max(bh, 24);

        double pad = 2.2;
        double zx = ActualWidth / (bw * pad);
        double zy = ActualHeight / (bh * pad);
        _zoom = Math.Clamp(Math.Min(zx, zy), GetMinZoom(), 20.0);

        double cx = bx + bw * 0.5;
        double cy = by + bh * 0.5;
        _offsetX = ActualWidth * 0.5 - cx * _zoom;
        _offsetY = ActualHeight * 0.5 - cy * _zoom;

        ApplyScalingMode();
        UpdatePolygonEditHoverState();
        InvalidateVisual();
        ViewportChanged?.Invoke();
    }

    public void ZoomByFactor(double factor, Point? screenAnchor = null)
    {
        if (_imageSource == null) return;
        Point anchor = screenAnchor ?? new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        double oldZoom = _zoom;
        double newZoom = Math.Clamp(_zoom * factor, GetMinZoom(), 40.0);
        if (Math.Abs(newZoom - oldZoom) < 1e-9) return;

        double imgX = (anchor.X - _offsetX) / oldZoom;
        double imgY = (anchor.Y - _offsetY) / oldZoom;

        _zoom = newZoom;
        _offsetX = anchor.X - imgX * _zoom;
        _offsetY = anchor.Y - imgY * _zoom;

        ApplyScalingMode();
        UpdatePolygonCloseHoverState();
        UpdatePolygonEditHoverState();
        UpdateCursor();
        InvalidateVisual();
        ViewportChanged?.Invoke();
    }

    public (bool NeedH, double HMax, double HVal, double HViewport,
            bool NeedV, double VMax, double VVal, double VViewport) GetScrollMetrics()
    {
        if (!HasImage || ActualWidth <= 0 || ActualHeight <= 0)
            return (false, 0, 0, 0, false, 0, 0, 0);

        double imgW = _originalWidth * _zoom;
        double imgH = _originalHeight * _zoom;

        bool needH = imgW > ActualWidth + 1;
        bool needV = imgH > ActualHeight + 1;

        double hMax = Math.Max(0, imgW - ActualWidth);
        double vMax = Math.Max(0, imgH - ActualHeight);

        double hVal = Math.Clamp(-_offsetX, 0, hMax);
        double vVal = Math.Clamp(-_offsetY, 0, vMax);

        return (needH, hMax, hVal, ActualWidth, needV, vMax, vVal, ActualHeight);
    }

    public void SetScrollOffsets(double hVal, double vVal)
    {
        if (!HasImage) return;
        double imgW = _originalWidth * _zoom;
        double imgH = _originalHeight * _zoom;

        if (imgW > ActualWidth + 1)
            _offsetX = -hVal;
        if (imgH > ActualHeight + 1)
            _offsetY = -vVal;

        UpdatePolygonCloseHoverState();
        UpdateCursor();
        InvalidateVisual();
    }

    public bool FinishPolygonOrLine()
    {
        if (_activeTool == CanvasTool.Polygon && _draftPoints.Count >= 3)
        {
            var ann = new AnnotationItem
            {
                ClassId = ActiveClassId,
                ClassName = ActiveClassName,
                Kind = AnnotationKind.Polygon,
                Source = AnnotationSource.Manual,
                Points = _draftPoints.Select(p => p.Clone()).ToList()
            };
            _draftPoints.Clear();
            _isHoveringPolygonStart = false;
            UpdateCursor();
            InvalidateVisual();
            AnnotationCreated?.Invoke(ann);
            return true;
        }

        if (_activeTool == CanvasTool.Line && _draftPoints.Count >= 2)
        {
            var ann = new AnnotationItem
            {
                ClassId = ActiveClassId,
                ClassName = ActiveClassName,
                Kind = AnnotationKind.Polyline,
                Source = AnnotationSource.Manual,
                Points = _draftPoints.Select(p => p.Clone()).ToList()
            };
            _draftPoints.Clear();
            _isHoveringPolygonStart = false;
            UpdateCursor();
            InvalidateVisual();
            AnnotationCreated?.Invoke(ann);
            return true;
        }

        return false;
    }

    public bool PopLastDraftVertex()
    {
        if (_draftPoints.Count == 0) return false;
        _draftPoints.RemoveAt(_draftPoints.Count - 1);
        UpdatePolygonCloseHoverState();
        UpdateCursor();
        InvalidateVisual();
        return true;
    }

    public void CancelDraft()
    {
        bool changed = false;
        if (_draftPoints.Count > 0)
        {
            _draftPoints.Clear();
            changed = true;
        }
        if (_isHoveringPolygonStart)
        {
            _isHoveringPolygonStart = false;
            changed = true;
        }
        if (_penPoints.Count > 0)
        {
            _penPoints.Clear();
            changed = true;
        }
        if (_eraserPolygonStrokes.Count > 0)
        {
            _eraserPolygonStrokes.Clear();
            changed = true;
        }

        if (_dragMode is DragMode.CreateRect or DragMode.CreateObb or DragMode.CreateRegion or DragMode.DrawPen or DragMode.ErasePolygon)
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            _dragMode = DragMode.None;
            changed = true;
        }

        if (changed)
        {
            UpdateCursor();
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Extracts outer contour polygon(s) from the accumulated temporary brush mask,
    /// maps coordinates back to original image pixel space, clears the temporary mask,
    /// and emits standard Polygon annotation(s).
    /// </summary>
    public bool CommitBrushMask()
    {
        if (!_hasBrushMask || _brushMask == null || !HasImage)
            return false;

        double sx = BrushMaskScaleX;
        double sy = BrushMaskScaleY;
        int origW = _originalWidth;
        int origH = _originalHeight;
        double minMaskArea = Math.Max(4.0, MaskPolygonService.DefaultMinAreaPx * sx * sy);

        var polygons = MaskPolygonService.ExtractPolygonsFromMask(_brushMask, minAreaPx: minMaskArea);
        DisposeBrushMaskInternal(notifyStateChange: true);

        if (polygons.Count > 0 && (Math.Abs(sx - 1.0) > 1e-6 || Math.Abs(sy - 1.0) > 1e-6))
        {
            double invX = 1.0 / sx;
            double invY = 1.0 / sy;
            foreach (var poly in polygons)
            {
                foreach (var pt in poly)
                {
                    pt.X = Math.Clamp(pt.X * invX, 0, origW);
                    pt.Y = Math.Clamp(pt.Y * invY, 0, origH);
                }
            }
        }

        if (polygons.Count == 0)
        {
            InvalidateVisual();
            StatusMessageRequested?.Invoke("Vùng tô quá nhỏ (< 30 px²), không tạo polygon.");
            return false;
        }

        EmitPolygonAnnotations(polygons);
        InvalidateVisual();
        return true;
    }

    /// <summary>
    /// Discards the in-progress temporary brush mask without creating any annotation.
    /// </summary>
    public void CancelBrushMask()
    {
        if (_dragMode is DragMode.BrushPaint or DragMode.EraseMask)
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            _dragMode = DragMode.None;
        }

        if (_hasBrushMask || _brushMask != null)
        {
            DisposeBrushMaskInternal(notifyStateChange: true);
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Releases unmanaged OpenCvSharp resources held by the surface.
    /// </summary>
    public void DisposeResources()
    {
        DisposeBrushMaskInternal(notifyStateChange: false);
    }

    private void DisposeBrushMaskInternal(bool notifyStateChange)
    {
        _lastBrushDotBackup?.Dispose();
        _lastBrushDotBackup = null;
        _brushMask?.Dispose();
        _brushMask = null;
        _brushOverlayBitmap = null;
        if (_hasBrushMask)
        {
            _hasBrushMask = false;
            if (notifyStateChange)
                BrushMaskStateChanged?.Invoke(false);
        }
    }

    private double BrushMaskScaleX => _brushMask != null && _originalWidth > 0
        ? _brushMask.Cols / (double)_originalWidth
        : 1.0;

    private double BrushMaskScaleY => _brushMask != null && _originalHeight > 0
        ? _brushMask.Rows / (double)_originalHeight
        : 1.0;

    private ImagePoint OriginalToBrushMask(ImagePoint p) =>
        new(p.X * BrushMaskScaleX, p.Y * BrushMaskScaleY);

    private double OriginalDiameterToBrushMask(double diameterPx) =>
        Math.Max(1.0, diameterPx * Math.Sqrt(BrushMaskScaleX * BrushMaskScaleY));

    private void EnsureBrushMaskAllocated()
    {
        if (!HasImage || _imageSource == null) return;
        // Allocate temporary brush mask at bounded display bitmap resolution so huge (>50,000px) images never OOM;
        // CommitBrushMask maps contour vertices back to exact OriginalWidth/OriginalHeight coordinates.
        int w = _imageSource.PixelWidth;
        int h = _imageSource.PixelHeight;
        if (_brushMask != null && _brushMask.Cols == w && _brushMask.Rows == h && _brushOverlayBitmap != null)
            return;

        _brushMask?.Dispose();
        _brushMask = MaskPolygonService.CreateEmptyMask(w, h);
        _brushOverlayBitmap = new WriteableBitmap(w, h, 96.0, 96.0, PixelFormats.Pbgra32, null);
    }

    private void UpdateBrushOverlayRegion(CvRect dirty)
    {
        if (_brushMask == null || _brushOverlayBitmap == null) return;
        int x = Math.Clamp(dirty.X, 0, _brushMask.Cols);
        int y = Math.Clamp(dirty.Y, 0, _brushMask.Rows);
        int w = Math.Clamp(dirty.Width, 0, _brushMask.Cols - x);
        int h = Math.Clamp(dirty.Height, 0, _brushMask.Rows - y);
        if (w <= 0 || h <= 0) return;

        Color c = PaletteService.GetColorForClass(_activeClassId);
        const byte alpha = 115; // Semi-transparent class-colored mask preview
        byte pr = (byte)(c.R * alpha / 255);
        byte pg = (byte)(c.G * alpha / 255);
        byte pb = (byte)(c.B * alpha / 255);
        int packedOn = pb | (pg << 8) | (pr << 16) | (alpha << 24);

        long step = _brushMask.Step();
        long baseAddr = _brushMask.Data.ToInt64();
        var rowMask = new byte[w];
        var pixels = new int[w * h];

        for (int row = 0; row < h; row++)
        {
            IntPtr srcRowPtr = new IntPtr(baseAddr + (y + row) * step + x);
            Marshal.Copy(srcRowPtr, rowMask, 0, w);
            int dstOffset = row * w;
            for (int col = 0; col < w; col++)
                pixels[dstOffset + col] = rowMask[col] != 0 ? packedOn : 0;
        }

        _brushOverlayBitmap.WritePixels(new Int32Rect(x, y, w, h), pixels, w * 4, 0);
    }

    private void RetintBrushOverlay()
    {
        if (_brushMask == null || _brushOverlayBitmap == null) return;
        const int stripHeight = 256;
        for (int y = 0; y < _brushMask.Rows; y += stripHeight)
        {
            int h = Math.Min(stripHeight, _brushMask.Rows - y);
            UpdateBrushOverlayRegion(new CvRect(0, y, _brushMask.Cols, h));
        }
    }

    private void EmitPolygonAnnotations(List<List<ImagePoint>> polygons)
    {
        var items = new List<AnnotationItem>(polygons.Count);
        foreach (var pts in polygons)
        {
            items.Add(new AnnotationItem
            {
                ClassId = _activeClassId,
                ClassName = ActiveClassName,
                Kind = AnnotationKind.Polygon,
                Source = AnnotationSource.Manual,
                Points = pts
            });
        }

        if (items.Count == 1)
        {
            AnnotationCreated?.Invoke(items[0]);
        }
        else if (items.Count > 1)
        {
            if (AnnotationsCreated != null)
            {
                AnnotationsCreated.Invoke(items);
            }
            else
            {
                foreach (var item in items)
                    AnnotationCreated?.Invoke(item);
            }
        }
    }

    private void ApplyEraserStrokesToExistingPolygons()
    {
        if (!HasImage || _eraserPolygonStrokes.Count == 0)
            return;

        int imgW = _originalWidth;
        int imgH = _originalHeight;

        var replacements = new List<(AnnotationItem Item, List<ImagePoint> NewPoints)>();
        var additions = new List<AnnotationItem>();
        var removals = new List<AnnotationItem>();

        // Safe: strictly operate on visible AnnotationKind.Polygon only (never Rect/Obb/Polyline/Point)
        foreach (var ann in _annotations)
        {
            if (ann.IsHidden || ann.Kind != AnnotationKind.Polygon || ann.Points.Count < 3)
                continue;

            var res = MaskPolygonService.EraseFromPolygon(ann.Points, _eraserPolygonStrokes, imgW, imgH);
            if (!res.Modified)
                continue;

            if (res.Polygons.Count == 0)
            {
                removals.Add(ann);
            }
            else
            {
                replacements.Add((ann, res.Polygons[0]));
                for (int i = 1; i < res.Polygons.Count; i++)
                {
                    additions.Add(new AnnotationItem
                    {
                        ClassId = ann.ClassId,
                        ClassName = ann.ClassName,
                        Kind = AnnotationKind.Polygon,
                        Source = ann.Source,
                        Reviewed = ann.Reviewed,
                        Score = ann.Score,
                        Points = res.Polygons[i]
                    });
                }
            }
        }

        if (replacements.Count == 0 && additions.Count == 0 && removals.Count == 0)
            return;

        AnnotationEditStarted?.Invoke();

        foreach (var (item, newPoints) in replacements)
        {
            item.Points = newPoints;
            item.NotifyVisualChanged();
        }

        if (removals.Count > 0)
        {
            var removeIds = new HashSet<string>(removals.Select(r => r.Id));
            for (int i = _annotations.Count - 1; i >= 0; i--)
            {
                if (removeIds.Contains(_annotations[i].Id))
                    _annotations.RemoveAt(i);
            }
            bool selChanged = false;
            foreach (var id in removeIds)
            {
                if (_selectedIds.Remove(id))
                    selChanged = true;
            }
            if (selChanged)
                SelectionChanged?.Invoke(_selectedIds.ToList());
        }

        foreach (var added in additions)
            _annotations.Add(added);

        AnnotationModified?.Invoke();

        var summaryParts = new List<string>();
        if (replacements.Count > 0)
            summaryParts.Add($"cập nhật {replacements.Count} polygon");
        if (additions.Count > 0)
            summaryParts.Add($"tách thêm {additions.Count} polygon");
        if (removals.Count > 0)
            summaryParts.Add($"xóa {removals.Count} polygon bị tẩy hết");

        if (summaryParts.Count > 0)
            StatusMessageRequested?.Invoke("Tẩy polygon: " + string.Join(", ", summaryParts) + ".");
    }

    private ImagePoint ClampImagePointNoSnap(Point p)
    {
        if (!HasImage) return new ImagePoint(p.X, p.Y);
        return new ImagePoint(
            Math.Clamp(p.X, 0, _originalWidth),
            Math.Clamp(p.Y, 0, _originalHeight));
    }

    // =========================================================================
    // COORDINATE TRANSFORMS
    // =========================================================================

    private Point ScreenToImage(Point s) => new((s.X - _offsetX) / _zoom, (s.Y - _offsetY) / _zoom);
    private Point ImageToScreen(double ix, double iy) => new(ix * _zoom + _offsetX, iy * _zoom + _offsetY);
    private Point ImageToScreen(ImagePoint p) => new(p.X * _zoom + _offsetX, p.Y * _zoom + _offsetY);

    private Point ClampAndSnapImagePoint(Point p)
    {
        if (!HasImage) return p;
        double snapThresh = 8.0 / _zoom;
        double x = GeometryHelper.SnapToImageEdge(p.X, _originalWidth, snapThresh, _snapToEdges);
        double y = GeometryHelper.SnapToImageEdge(p.Y, _originalHeight, snapThresh, _snapToEdges);
        return new Point(x, y);
    }

    private void ApplyScalingMode()
    {
        bool isUnscaled = _imageSource != null &&
                          _imageSource.PixelWidth == _originalWidth &&
                          _imageSource.PixelHeight == _originalHeight;
        RenderOptions.SetBitmapScalingMode(
            this,
            isUnscaled && _zoom >= 4.0 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_imageSource != null && !_hasFittedOnce)
        {
            FitToView();
        }
        else if (_imageSource != null)
        {
            ViewportChanged?.Invoke();
        }
    }

    // =========================================================================
    // MOUSE INTERACTION
    // =========================================================================

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_imageSource == null) return;

        double factor = e.Delta > 0 ? 1.18 : (1.0 / 1.18);
        ZoomByFactor(factor, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        _mouseInside = true;
        _mouseScreenPos = e.GetPosition(this);
        UpdatePolygonCloseHoverState();
        UpdateCursor();
        UpdateHud();
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _mouseInside = false;
        _isHoveringPolygonStart = false;
        ClearPolygonEditHover();
        UpdateCursor();
        UpdateHud();
        InvalidateVisual();
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (_imageSource == null) return;

        Point pos = e.GetPosition(this);
        _mouseScreenPos = pos;

        // Middle mouse button or Space+Left or Pan tool -> Pan
        if (e.ChangedButton == MouseButton.Middle ||
            (e.ChangedButton == MouseButton.Left && (_spaceHeld || _activeTool == CanvasTool.Pan)))
        {
            _dragMode = DragMode.Pan;
            _isHoveringPolygonStart = false;
            _dragStartScreen = pos;
            _panStartOffsetX = _offsetX;
            _panStartOffsetY = _offsetY;
            CaptureMouse();
            Cursor = Cursors.ScrollAll;
            e.Handled = true;
            return;
        }

        // Right-click in Polygon/Line finishes draft or removes vertex in Select mode
        if (e.ChangedButton == MouseButton.Right)
        {
            if (_activeTool is CanvasTool.Polygon or CanvasTool.Line && _draftPoints.Count > 0)
            {
                if (!FinishPolygonOrLine())
                    CancelDraft();
                e.Handled = true;
                return;
            }

            if (_activeTool == CanvasTool.Select)
            {
                if (TryDeleteVertexAt(pos))
                {
                    e.Handled = true;
                    return;
                }
            }
            return;
        }

        if (e.ChangedButton != MouseButton.Left) return;

        Point imgPos = ScreenToImage(pos);
        Point clampedImg = ClampAndSnapImagePoint(imgPos);

        // Double click handling
        if (e.ClickCount == 2)
        {
            if (_activeTool == CanvasTool.Brush && _hasBrushMask)
            {
                // Undo the stray dot painted on click 1 of this double-click before committing
                if (!_lastBrushStrokeDragged && _lastBrushDotBackup != null && _brushMask != null &&
                    _lastBrushDotRect.Width > 0 && _lastBrushDotRect.Height > 0 &&
                    _lastBrushDotRect.Right <= _brushMask.Cols && _lastBrushDotRect.Bottom <= _brushMask.Rows)
                {
                    using var dstRoi = _brushMask.SubMat(_lastBrushDotRect);
                    _lastBrushDotBackup.CopyTo(dstRoi);
                }
                _lastBrushDotBackup?.Dispose();
                _lastBrushDotBackup = null;

                CommitBrushMask();
                e.Handled = true;
                return;
            }

            if (_activeTool is CanvasTool.Polygon or CanvasTool.Line)
            {
                FinishPolygonOrLine();
                e.Handled = true;
                return;
            }

            if (_activeTool == CanvasTool.Select)
            {
                var hitAnn = HitTestAnnotation(imgPos);
                if (hitAnn != null)
                {
                    AnnotationDoubleClicked?.Invoke(hitAnn);
                    e.Handled = true;
                    return;
                }
            }
        }

        switch (_activeTool)
        {
            case CanvasTool.Rect:
                _dragMode = DragMode.CreateRect;
                _dragStartImg = clampedImg;
                _draftCurrentImg = clampedImg;
                CaptureMouse();
                break;

            case CanvasTool.Obb:
                _dragMode = DragMode.CreateObb;
                _dragStartImg = clampedImg;
                _draftCurrentImg = clampedImg;
                CaptureMouse();
                break;

            case CanvasTool.Region:
                _dragMode = DragMode.CreateRegion;
                _dragStartImg = clampedImg;
                _draftCurrentImg = clampedImg;
                CaptureMouse();
                break;

            case CanvasTool.Polygon:
                if (IsNearPolygonStart(pos))
                {
                    FinishPolygonOrLine();
                    e.Handled = true;
                    return;
                }
                _draftPoints.Add(new ImagePoint(clampedImg.X, clampedImg.Y));
                UpdatePolygonCloseHoverState();
                UpdateCursor();
                InvalidateVisual();
                break;

            case CanvasTool.Brush:
            {
                EnsureBrushMaskAllocated();
                var pt = ClampImagePointNoSnap(imgPos);
                var maskPt = OriginalToBrushMask(pt);
                double maskDiam = OriginalDiameterToBrushMask(_brushSize);
                _dragMode = DragMode.BrushPaint;
                _lastStrokeImg = pt;
                _lastBrushStrokeDragged = false;

                // Snapshot small patch under initial dot so double-click commit doesn't leave a stray dot
                int pad = (int)Math.Ceiling(maskDiam * 0.5) + 3;
                int bx = Math.Clamp((int)Math.Round(maskPt.X) - pad, 0, _brushMask!.Cols);
                int by = Math.Clamp((int)Math.Round(maskPt.Y) - pad, 0, _brushMask.Rows);
                int bx2 = Math.Clamp((int)Math.Round(maskPt.X) + pad + 1, bx, _brushMask.Cols);
                int by2 = Math.Clamp((int)Math.Round(maskPt.Y) + pad + 1, by, _brushMask.Rows);
                _lastBrushDotRect = new CvRect(bx, by, Math.Max(0, bx2 - bx), Math.Max(0, by2 - by));
                _lastBrushDotBackup?.Dispose();
                _lastBrushDotBackup = (_lastBrushDotRect.Width > 0 && _lastBrushDotRect.Height > 0)
                    ? _brushMask.SubMat(_lastBrushDotRect).Clone()
                    : null;

                var dirty = MaskPolygonService.PaintStrokeSegment(_brushMask, maskPt, maskPt, maskDiam, 255);
                UpdateBrushOverlayRegion(dirty);
                if (!_hasBrushMask)
                {
                    _hasBrushMask = true;
                    BrushMaskStateChanged?.Invoke(true);
                }
                CaptureMouse();
                InvalidateVisual();
                break;
            }

            case CanvasTool.Pen:
            {
                var pt = ClampImagePointNoSnap(imgPos);
                _dragMode = DragMode.DrawPen;
                _penPoints.Clear();
                _penPoints.Add(pt);
                CaptureMouse();
                InvalidateVisual();
                break;
            }

            case CanvasTool.Eraser:
            {
                var pt = ClampImagePointNoSnap(imgPos);
                _lastStrokeImg = pt;
                if (_hasBrushMask && _brushMask != null)
                {
                    _dragMode = DragMode.EraseMask;
                    var maskPt = OriginalToBrushMask(pt);
                    double maskDiam = OriginalDiameterToBrushMask(_brushSize);
                    var dirty = MaskPolygonService.PaintStrokeSegment(_brushMask, maskPt, maskPt, maskDiam, 0);
                    UpdateBrushOverlayRegion(dirty);
                }
                else
                {
                    _dragMode = DragMode.ErasePolygon;
                    _eraserPolygonStrokes.Clear();
                    _eraserPolygonStrokes.Add(new StrokeSegment(pt, pt, _brushSize));
                }
                CaptureMouse();
                InvalidateVisual();
                break;
            }

            case CanvasTool.Line:
                _draftPoints.Add(new ImagePoint(clampedImg.X, clampedImg.Y));
                InvalidateVisual();
                break;

            case CanvasTool.Point:
            {
                var ann = new AnnotationItem
                {
                    ClassId = ActiveClassId,
                    ClassName = ActiveClassName,
                    Kind = AnnotationKind.Point,
                    Source = AnnotationSource.Manual,
                    Points = new List<ImagePoint> { new(clampedImg.X, clampedImg.Y) }
                };
                AnnotationCreated?.Invoke(ann);
                break;
            }

            case CanvasTool.Select:
                HandleSelectMouseDown(pos, imgPos);
                break;
        }

        e.Handled = true;
    }

    private void HandleSelectMouseDown(Point screenPos, Point imgPos)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        // 1. Check handles on currently selected items first
        if (_selectedIds.Count == 1)
        {
            var sel = _annotations.FirstOrDefault(a => !a.IsHidden && _selectedIds.Contains(a.Id));
            if (sel != null)
            {
                if (TryBeginHandleDrag(sel, screenPos, imgPos))
                    return;

                // Single-click on an edge of a selected Polygon/Polyline inserts a vertex and lets user drag it immediately
                if (sel.Kind is AnnotationKind.Polygon or AnnotationKind.Polyline &&
                    TryInsertAndDragVertexOnEdge(sel, screenPos, imgPos))
                {
                    return;
                }
            }
        }

        ClearSelectedVertex();

        // 2. Hit test annotation bodies
        var hit = HitTestAnnotation(imgPos);
        if (hit != null)
        {
            if (ctrl)
            {
                if (!_selectedIds.Remove(hit.Id))
                    _selectedIds.Add(hit.Id);
                SelectionChanged?.Invoke(_selectedIds.ToList());
                InvalidateVisual();
                return;
            }

            if (!_selectedIds.Contains(hit.Id))
            {
                _selectedIds.Clear();
                _selectedIds.Add(hit.Id);
                SelectionChanged?.Invoke(_selectedIds.ToList());
            }

            // Begin moving all selected annotations
            _dragMode = DragMode.MoveAnnotations;
            _dragStartImg = imgPos;
            _editRecorded = false;
            _moveSnapshots.Clear();
            foreach (var ann in _annotations.Where(a => _selectedIds.Contains(a.Id)))
                _moveSnapshots[ann.Id] = ann.Clone();

            CaptureMouse();
            InvalidateVisual();
        }
        else
        {
            if (!ctrl && _selectedIds.Count > 0)
            {
                _selectedIds.Clear();
                SelectionChanged?.Invoke(_selectedIds.ToList());
                InvalidateVisual();
            }
        }
    }

    private bool TryBeginHandleDrag(AnnotationItem item, Point screenPos, Point imgPos)
    {
        const double hitR = 9.0;

        if (item.Kind == AnnotationKind.Rect)
        {
            var handles = GetRectHandles(item);
            for (int i = 0; i < handles.Length; i++)
            {
                if ((ImageToScreen(handles[i].X, handles[i].Y) - screenPos).Length <= hitR)
                {
                    _dragMode = DragMode.ResizeRect;
                    _editingItem = item;
                    _activeHandleIndex = i;
                    _origX = item.X;
                    _origY = item.Y;
                    _origW = item.Width;
                    _origH = item.Height;
                    _dragStartImg = imgPos;
                    _editRecorded = false;
                    CaptureMouse();
                    return true;
                }
            }
        }
        else if (item.Kind == AnnotationKind.Obb)
        {
            // Rotation handle first
            Point rotScreen = ImageToScreen(GetObbRotateHandle(item));
            if ((rotScreen - screenPos).Length <= hitR + 2)
            {
                _dragMode = DragMode.RotateObb;
                _editingItem = item;
                _origAngle = item.AngleDeg;
                _dragStartImg = imgPos;
                _editRecorded = false;
                CaptureMouse();
                return true;
            }

            // 8 OBB handles (4 corners + 4 midpoints)
            var handles = GetObbHandles(item);
            for (int i = 0; i < handles.Length; i++)
            {
                if ((ImageToScreen(handles[i].X, handles[i].Y) - screenPos).Length <= hitR)
                {
                    _dragMode = DragMode.ResizeObb;
                    _editingItem = item;
                    _activeHandleIndex = i;
                    _origX = item.X;
                    _origY = item.Y;
                    _origW = item.Width;
                    _origH = item.Height;
                    _origAngle = item.AngleDeg;
                    _dragStartImg = imgPos;
                    _editRecorded = false;
                    CaptureMouse();
                    return true;
                }
            }
        }
        else if (item.Kind is AnnotationKind.Polygon or AnnotationKind.Polyline or AnnotationKind.Point)
        {
            for (int i = 0; i < item.Points.Count; i++)
            {
                if ((ImageToScreen(item.Points[i]) - screenPos).Length <= hitR + 1.0)
                {
                    _dragMode = DragMode.DragVertex;
                    _editingItem = item;
                    _activeHandleIndex = i;
                    if (item.Kind is AnnotationKind.Polygon or AnnotationKind.Polyline)
                    {
                        _selectedVertexAnnotationId = item.Id;
                        _selectedVertexIndex = i;
                    }
                    else
                    {
                        ClearSelectedVertex();
                    }
                    _dragStartImg = imgPos;
                    _editRecorded = false;
                    CaptureMouse();
                    InvalidateVisual();
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryInsertAndDragVertexOnEdge(AnnotationItem item, Point screenPos, Point imgPos)
    {
        if (item.Kind is not (AnnotationKind.Polygon or AnnotationKind.Polyline))
            return false;

        int count = item.Points.Count;
        int segCount = item.Kind == AnnotationKind.Polygon ? count : count - 1;
        if (segCount <= 0) return false;

        double bestDist = 8.5;
        int insertAt = -1;
        Point bestProjScreen = screenPos;

        for (int i = 0; i < segCount; i++)
        {
            Point a = ImageToScreen(item.Points[i]);
            Point b = ImageToScreen(item.Points[(i + 1) % count]);
            var (d, px, py) = GeometryHelper.ProjectPointToSegment(screenPos.X, screenPos.Y, a.X, a.Y, b.X, b.Y);
            if (d < bestDist)
            {
                bestDist = d;
                insertAt = i + 1;
                bestProjScreen = new Point(px, py);
            }
        }

        if (insertAt >= 0)
        {
            Point imgPt = ClampAndSnapImagePoint(ScreenToImage(bestProjScreen));
            AnnotationEditStarted?.Invoke();
            item.Points.Insert(insertAt, new ImagePoint(imgPt.X, imgPt.Y));
            item.NotifyVisualChanged();

            _selectedVertexAnnotationId = item.Id;
            _selectedVertexIndex = insertAt;
            _dragMode = DragMode.DragVertex;
            _editingItem = item;
            _activeHandleIndex = insertAt;
            _dragStartImg = imgPos;
            _editRecorded = true; // Undo snapshot already recorded before insertion
            CaptureMouse();

            UpdatePolygonEditHoverState();
            InvalidateVisual();
            StatusMessageRequested?.Invoke($"Đã thêm đỉnh #{insertAt + 1} (tổng {item.Points.Count} đỉnh). Kéo để chỉnh hoặc Delete/chuột phải để xóa.");
            return true;
        }

        return false;
    }

    private bool TryDeleteVertexAt(Point screenPos)
    {
        if (_selectedIds.Count != 1) return false;
        var item = _annotations.FirstOrDefault(a => !a.IsHidden && _selectedIds.Contains(a.Id));
        if (item == null || item.Kind is not (AnnotationKind.Polygon or AnnotationKind.Polyline)) return false;

        int minPts = item.Kind == AnnotationKind.Polygon ? 3 : 2;

        for (int i = 0; i < item.Points.Count; i++)
        {
            if ((ImageToScreen(item.Points[i]) - screenPos).Length <= 10.0)
            {
                if (item.Points.Count <= minPts)
                {
                    StatusMessageRequested?.Invoke(
                        item.Kind == AnnotationKind.Polygon
                            ? "Polygon cần tối thiểu 3 điểm, không thể xóa thêm."
                            : "Đường cần tối thiểu 2 điểm, không thể xóa thêm.");
                    return true;
                }

                AnnotationEditStarted?.Invoke();
                item.Points.RemoveAt(i);
                if (_selectedVertexAnnotationId == item.Id)
                {
                    if (_selectedVertexIndex == i) ClearSelectedVertex();
                    else if (_selectedVertexIndex > i) _selectedVertexIndex--;
                }
                item.NotifyVisualChanged();
                AnnotationModified?.Invoke();
                UpdatePolygonEditHoverState();
                UpdateCursor();
                InvalidateVisual();
                StatusMessageRequested?.Invoke($"Đã xóa 1 đỉnh (còn {item.Points.Count} đỉnh).");
                return true;
            }
        }
        return false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point pos = e.GetPosition(this);
        _mouseScreenPos = pos;

        if (_imageSource == null)
        {
            UpdateHud();
            return;
        }

        Point imgPos = ScreenToImage(pos);
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        switch (_dragMode)
        {
            case DragMode.Pan:
                _offsetX = _panStartOffsetX + (pos.X - _dragStartScreen.X);
                _offsetY = _panStartOffsetY + (pos.Y - _dragStartScreen.Y);
                ViewportChanged?.Invoke();
                InvalidateVisual();
                break;

            case DragMode.CreateRect:
            case DragMode.CreateObb:
            case DragMode.CreateRegion:
                _draftCurrentImg = ClampAndSnapImagePoint(imgPos);
                if (shift)
                {
                    double dx = _draftCurrentImg.X - _dragStartImg.X;
                    double dy = _draftCurrentImg.Y - _dragStartImg.Y;
                    double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    _draftCurrentImg = new Point(
                        Math.Clamp(_dragStartImg.X + Math.Sign(dx == 0 ? 1 : dx) * side, 0, _originalWidth),
                        Math.Clamp(_dragStartImg.Y + Math.Sign(dy == 0 ? 1 : dy) * side, 0, _originalHeight));
                }
                InvalidateVisual();
                break;

            case DragMode.MoveAnnotations:
            {
                double dx = imgPos.X - _dragStartImg.X;
                double dy = imgPos.Y - _dragStartImg.Y;
                if (!_editRecorded && (Math.Abs(dx) > 0.3 || Math.Abs(dy) > 0.3))
                {
                    AnnotationEditStarted?.Invoke();
                    _editRecorded = true;
                }
                foreach (var ann in _annotations.Where(a => _selectedIds.Contains(a.Id)))
                {
                    if (!_moveSnapshots.TryGetValue(ann.Id, out var snap)) continue;
                    var moved = snap.Clone();
                    moved.Translate(dx, dy, _originalWidth, _originalHeight);
                    ann.X = moved.X;
                    ann.Y = moved.Y;
                    ann.Points = moved.Points;
                }
                InvalidateVisual();
                break;
            }

            case DragMode.ResizeRect:
                if (_editingItem != null)
                {
                    EnsureEditRecorded();
                    ApplyRectResize(_editingItem, imgPos, shift);
                    InvalidateVisual();
                }
                break;

            case DragMode.ResizeObb:
                if (_editingItem != null)
                {
                    EnsureEditRecorded();
                    ApplyObbResize(_editingItem, imgPos, shift);
                    InvalidateVisual();
                }
                break;

            case DragMode.RotateObb:
                if (_editingItem != null)
                {
                    EnsureEditRecorded();
                    double angleRad = Math.Atan2(imgPos.Y - _editingItem.Y, imgPos.X - _editingItem.X);
                    double deg = angleRad * 180.0 / Math.PI + 90.0; // handle sits at -90 deg (top)
                    if (shift)
                        deg = Math.Round(deg / 15.0) * 15.0;
                    _editingItem.AngleDeg = GeometryHelper.NormalizeAngle(deg);
                    InvalidateVisual();
                }
                break;

            case DragMode.DragVertex:
                if (_editingItem != null && _activeHandleIndex >= 0 && _activeHandleIndex < _editingItem.Points.Count)
                {
                    EnsureEditRecorded();
                    Point p = ClampAndSnapImagePoint(imgPos);
                    _editingItem.Points[_activeHandleIndex].X = p.X;
                    _editingItem.Points[_activeHandleIndex].Y = p.Y;
                    InvalidateVisual();
                }
                break;

            case DragMode.BrushPaint:
                if (_brushMask != null)
                {
                    var cur = ClampImagePointNoSnap(imgPos);
                    if (double.Hypot(cur.X - _lastStrokeImg.X, cur.Y - _lastStrokeImg.Y) >= 0.5)
                    {
                        _lastBrushStrokeDragged = true;
                        _lastBrushDotBackup?.Dispose();
                        _lastBrushDotBackup = null;
                        var dirty = MaskPolygonService.PaintStrokeSegment(
                            _brushMask,
                            OriginalToBrushMask(_lastStrokeImg),
                            OriginalToBrushMask(cur),
                            OriginalDiameterToBrushMask(_brushSize),
                            255);
                        _lastStrokeImg = cur;
                        UpdateBrushOverlayRegion(dirty);
                    }
                    InvalidateVisual();
                }
                break;

            case DragMode.EraseMask:
                if (_brushMask != null)
                {
                    var cur = ClampImagePointNoSnap(imgPos);
                    if (double.Hypot(cur.X - _lastStrokeImg.X, cur.Y - _lastStrokeImg.Y) >= 0.5)
                    {
                        var dirty = MaskPolygonService.PaintStrokeSegment(
                            _brushMask,
                            OriginalToBrushMask(_lastStrokeImg),
                            OriginalToBrushMask(cur),
                            OriginalDiameterToBrushMask(_brushSize),
                            0);
                        _lastStrokeImg = cur;
                        UpdateBrushOverlayRegion(dirty);
                    }
                    InvalidateVisual();
                }
                break;

            case DragMode.ErasePolygon:
            {
                var cur = ClampImagePointNoSnap(imgPos);
                if (double.Hypot(cur.X - _lastStrokeImg.X, cur.Y - _lastStrokeImg.Y) >= 0.5)
                {
                    _eraserPolygonStrokes.Add(new StrokeSegment(_lastStrokeImg, cur, _brushSize));
                    _lastStrokeImg = cur;
                }
                InvalidateVisual();
                break;
            }

            case DragMode.DrawPen:
            {
                var cur = ClampImagePointNoSnap(imgPos);
                double minDist = Math.Max(1.0, 1.5 / _zoom);
                if (_penPoints.Count == 0 ||
                    double.Hypot(cur.X - _penPoints[^1].X, cur.Y - _penPoints[^1].Y) >= minDist)
                {
                    _penPoints.Add(cur);
                }
                InvalidateVisual();
                break;
            }

            case DragMode.None:
            {
                int prevHoverV = _hoveredVertexIndex;
                int prevHoverE = _hoveredEdgeIndex;
                Point prevEdgePt = _hoveredEdgeInsertScreenPt;
                UpdatePolygonCloseHoverState();
                UpdatePolygonEditHoverState();
                UpdateCursor();
                bool editHoverChanged = prevHoverV != _hoveredVertexIndex ||
                                        prevHoverE != _hoveredEdgeIndex ||
                                        (_hoveredEdgeIndex >= 0 && (prevEdgePt - _hoveredEdgeInsertScreenPt).Length > 0.5);
                if (_showCrosshair || _draftPoints.Count > 0 || editHoverChanged ||
                    _activeTool is CanvasTool.Brush or CanvasTool.Eraser)
                    InvalidateVisual();
                break;
            }
        }

        UpdateHud();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);

        if (_dragMode == DragMode.None) return;

        var finishedMode = _dragMode;
        _dragMode = DragMode.None;
        if (IsMouseCaptured) ReleaseMouseCapture();

        switch (finishedMode)
        {
            case DragMode.CreateRect:
            {
                double x1 = Math.Min(_dragStartImg.X, _draftCurrentImg.X);
                double y1 = Math.Min(_dragStartImg.Y, _draftCurrentImg.Y);
                double w = Math.Abs(_draftCurrentImg.X - _dragStartImg.X);
                double h = Math.Abs(_draftCurrentImg.Y - _dragStartImg.Y);
                if (w >= 3 && h >= 3)
                {
                    var ann = new AnnotationItem
                    {
                        ClassId = ActiveClassId,
                        ClassName = ActiveClassName,
                        Kind = AnnotationKind.Rect,
                        Source = AnnotationSource.Manual,
                        X = x1,
                        Y = y1,
                        Width = w,
                        Height = h
                    };
                    AnnotationCreated?.Invoke(ann);
                }
                break;
            }

            case DragMode.CreateObb:
            {
                double x1 = Math.Min(_dragStartImg.X, _draftCurrentImg.X);
                double y1 = Math.Min(_dragStartImg.Y, _draftCurrentImg.Y);
                double w = Math.Abs(_draftCurrentImg.X - _dragStartImg.X);
                double h = Math.Abs(_draftCurrentImg.Y - _dragStartImg.Y);
                if (w >= 4 && h >= 4)
                {
                    var ann = new AnnotationItem
                    {
                        ClassId = ActiveClassId,
                        ClassName = ActiveClassName,
                        Kind = AnnotationKind.Obb,
                        Source = AnnotationSource.Manual,
                        X = x1 + w * 0.5,
                        Y = y1 + h * 0.5,
                        Width = w,
                        Height = h,
                        AngleDeg = 0
                    };
                    AnnotationCreated?.Invoke(ann);
                }
                break;
            }

            case DragMode.CreateRegion:
            {
                double x1 = Math.Min(_dragStartImg.X, _draftCurrentImg.X);
                double y1 = Math.Min(_dragStartImg.Y, _draftCurrentImg.Y);
                double w = Math.Abs(_draftCurrentImg.X - _dragStartImg.X);
                double h = Math.Abs(_draftCurrentImg.Y - _dragStartImg.Y);
                if (w >= 8 && h >= 8)
                {
                    _predictRegion = new RegionBox { X = x1, Y = y1, Width = w, Height = h };
                    PredictRegionChanged?.Invoke(_predictRegion.Clone());
                }
                break;
            }

            case DragMode.MoveAnnotations:
            case DragMode.ResizeRect:
            case DragMode.ResizeObb:
            case DragMode.RotateObb:
            case DragMode.DragVertex:
                if (_editRecorded)
                    AnnotationModified?.Invoke();
                break;

            case DragMode.BrushPaint:
                // Mask accumulates across strokes until explicit commit (Enter, double-click, button, or tool switch)
                break;

            case DragMode.EraseMask:
                if (_brushMask != null && !MaskPolygonService.HasNonZeroPixels(_brushMask))
                {
                    DisposeBrushMaskInternal(notifyStateChange: true);
                    StatusMessageRequested?.Invoke("Đã tẩy hết vùng tô tạm.");
                }
                break;

            case DragMode.ErasePolygon:
                ApplyEraserStrokesToExistingPolygons();
                _eraserPolygonStrokes.Clear();
                break;

            case DragMode.DrawPen:
                if (HasImage && _penPoints.Count >= 3)
                {
                    var polygons = MaskPolygonService.ExtractPolygonsFromFreehandPath(
                        _penPoints,
                        _originalWidth,
                        _originalHeight);
                    _penPoints.Clear();

                    if (polygons.Count == 0)
                        StatusMessageRequested?.Invoke("Nét bút quá nhỏ hoặc chưa tạo vùng kín (≥ 30 px²).");
                    else
                        EmitPolygonAnnotations(polygons);
                }
                else
                {
                    _penPoints.Clear();
                }
                break;
        }

        _editingItem = null;
        _activeHandleIndex = -1;
        _moveSnapshots.Clear();
        _editRecorded = false;
        UpdatePolygonCloseHoverState();
        UpdatePolygonEditHoverState();
        UpdateCursor();
        InvalidateVisual();
        UpdateHud();
    }

    private void EnsureEditRecorded()
    {
        if (!_editRecorded)
        {
            AnnotationEditStarted?.Invoke();
            _editRecorded = true;
        }
    }

    private void ApplyRectResize(AnnotationItem item, Point imgPos, bool lockAspect)
    {
        if (_imageSource == null) return;
        Point snapped = ClampAndSnapImagePoint(imgPos);

        double left = _origX;
        double top = _origY;
        double right = _origX + _origW;
        double bottom = _origY + _origH;
        double aspect = _origH > 1e-6 ? _origW / _origH : 1.0;

        // Handles: 0:TL, 1:T, 2:TR, 3:R, 4:BR, 5:B, 6:BL, 7:L
        switch (_activeHandleIndex)
        {
            case 0: left = snapped.X; top = snapped.Y; break;
            case 1: top = snapped.Y; break;
            case 2: right = snapped.X; top = snapped.Y; break;
            case 3: right = snapped.X; break;
            case 4: right = snapped.X; bottom = snapped.Y; break;
            case 5: bottom = snapped.Y; break;
            case 6: left = snapped.X; bottom = snapped.Y; break;
            case 7: left = snapped.X; break;
        }

        if (lockAspect && _activeHandleIndex is 0 or 2 or 4 or 6)
        {
            double nw = Math.Max(4, Math.Abs(right - left));
            double nh = Math.Max(4, Math.Abs(bottom - top));
            if (nw / nh > aspect)
                nh = nw / aspect;
            else
                nw = nh * aspect;

            if (_activeHandleIndex == 0) { left = right - nw; top = bottom - nh; }
            else if (_activeHandleIndex == 2) { right = left + nw; top = bottom - nh; }
            else if (_activeHandleIndex == 4) { right = left + nw; bottom = top + nh; }
            else if (_activeHandleIndex == 6) { left = right - nw; bottom = top + nh; }
        }

        double nx1 = Math.Clamp(Math.Min(left, right), 0, _originalWidth);
        double ny1 = Math.Clamp(Math.Min(top, bottom), 0, _originalHeight);
        double nx2 = Math.Clamp(Math.Max(left, right), 0, _originalWidth);
        double ny2 = Math.Clamp(Math.Max(top, bottom), 0, _originalHeight);

        if (nx2 - nx1 >= 3 && ny2 - ny1 >= 3)
        {
            item.X = nx1;
            item.Y = ny1;
            item.Width = nx2 - nx1;
            item.Height = ny2 - ny1;
        }
    }

    private void ApplyObbResize(AnnotationItem item, Point imgPos, bool lockAspect)
    {
        var origItem = new AnnotationItem
        {
            Kind = AnnotationKind.Obb,
            X = _origX,
            Y = _origY,
            Width = _origW,
            Height = _origH,
            AngleDeg = _origAngle
        };

        var (lx, ly) = GeometryHelper.WorldToObbLocal(imgPos.X, imgPos.Y, origItem);
        double left = -_origW * 0.5;
        double right = _origW * 0.5;
        double top = -_origH * 0.5;
        double bottom = _origH * 0.5;
        double aspect = _origH > 1e-6 ? _origW / _origH : 1.0;

        switch (_activeHandleIndex)
        {
            case 0: left = lx; top = ly; break;
            case 1: top = ly; break;
            case 2: right = lx; top = ly; break;
            case 3: right = lx; break;
            case 4: right = lx; bottom = ly; break;
            case 5: bottom = ly; break;
            case 6: left = lx; bottom = ly; break;
            case 7: left = lx; break;
        }

        double nw = Math.Max(4, right - left);
        double nh = Math.Max(4, bottom - top);

        if (lockAspect && _activeHandleIndex is 0 or 2 or 4 or 6)
        {
            if (nw / nh > aspect) nh = nw / aspect;
            else nw = nh * aspect;

            if (_activeHandleIndex == 0) { left = right - nw; top = bottom - nh; }
            else if (_activeHandleIndex == 2) { right = left + nw; top = bottom - nh; }
            else if (_activeHandleIndex == 4) { right = left + nw; bottom = top + nh; }
            else if (_activeHandleIndex == 6) { left = right - nw; bottom = top + nh; }
        }

        if (right - left >= 4 && bottom - top >= 4)
        {
            double lcx = (left + right) * 0.5;
            double lcy = (top + bottom) * 0.5;
            var (wcx, wcy) = GeometryHelper.ObbLocalToWorld(lcx, lcy, origItem);
            item.X = wcx;
            item.Y = wcy;
            item.Width = right - left;
            item.Height = bottom - top;
        }
    }

    private AnnotationItem? HitTestAnnotation(Point imgPos)
    {
        double tol = 8.0 / _zoom;
        AnnotationItem? best = null;
        double bestArea = double.MaxValue;

        foreach (var ann in _annotations)
        {
            if (ann.IsHidden) continue;
            bool hit = false;
            double area = double.MaxValue;

            switch (ann.Kind)
            {
                case AnnotationKind.Rect:
                    if (imgPos.X >= ann.X - tol && imgPos.X <= ann.X + ann.Width + tol &&
                        imgPos.Y >= ann.Y - tol && imgPos.Y <= ann.Y + ann.Height + tol)
                    {
                        hit = true;
                        area = ann.Width * ann.Height;
                    }
                    break;

                case AnnotationKind.Obb:
                    if (GeometryHelper.PointInObb(imgPos.X, imgPos.Y, ann, tol))
                    {
                        hit = true;
                        area = ann.Width * ann.Height;
                    }
                    break;

                case AnnotationKind.Polygon:
                    if (GeometryHelper.PointInPolygon(imgPos.X, imgPos.Y, ann.Points) ||
                        IsNearPolyline(imgPos, ann.Points, closed: true, tol))
                    {
                        hit = true;
                        area = GeometryHelper.PolygonArea(ann.Points);
                    }
                    break;

                case AnnotationKind.Polyline:
                    if (IsNearPolyline(imgPos, ann.Points, closed: false, tol))
                    {
                        hit = true;
                        area = 100.0;
                    }
                    break;

                case AnnotationKind.Point:
                    if (ann.Points.Count > 0 &&
                        double.Hypot(imgPos.X - ann.Points[0].X, imgPos.Y - ann.Points[0].Y) <= tol * 1.4)
                    {
                        hit = true;
                        area = 1.0;
                    }
                    break;
            }

            if (hit && area <= bestArea)
            {
                bestArea = area;
                best = ann;
            }
        }

        return best;
    }

    private static bool IsNearPolyline(Point p, IReadOnlyList<ImagePoint> pts, bool closed, double tol)
    {
        if (pts.Count < 2) return false;
        int segs = closed ? pts.Count : pts.Count - 1;
        for (int i = 0; i < segs; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            if (GeometryHelper.DistancePointToSegment(p.X, p.Y, a.X, a.Y, b.X, b.Y) <= tol)
                return true;
        }
        return false;
    }

    private bool IsNearPolygonStart(Point screenPos)
    {
        if (_imageSource == null || _activeTool != CanvasTool.Polygon || _draftPoints.Count < 3)
            return false;

        double hitRadiusImg = PolygonCloseHitRadiusScreen / Math.Max(_zoom, 1e-6);
        Point imgPos = ScreenToImage(screenPos);
        double dx = imgPos.X - _draftPoints[0].X;
        double dy = imgPos.Y - _draftPoints[0].Y;
        return double.Hypot(dx, dy) <= hitRadiusImg;
    }

    private void UpdatePolygonCloseHoverState()
    {
        _isHoveringPolygonStart = _mouseInside
            && _dragMode == DragMode.None
            && !_spaceHeld
            && IsNearPolygonStart(_mouseScreenPos);
    }

    private void UpdatePolygonEditHoverState()
    {
        _hoveredVertexIndex = -1;
        _hoveredEdgeIndex = -1;

        if (!_mouseInside || _imageSource == null || _activeTool != CanvasTool.Select ||
            _dragMode != DragMode.None || _spaceHeld || _selectedIds.Count != 1)
            return;

        var sel = _annotations.FirstOrDefault(a => !a.IsHidden && _selectedIds.Contains(a.Id));
        if (sel == null || sel.Kind is not (AnnotationKind.Polygon or AnnotationKind.Polyline))
            return;

        const double vertexHitR = 10.0;
        for (int i = 0; i < sel.Points.Count; i++)
        {
            if ((ImageToScreen(sel.Points[i]) - _mouseScreenPos).Length <= vertexHitR)
            {
                _hoveredVertexIndex = i;
                return;
            }
        }

        int count = sel.Points.Count;
        int segCount = sel.Kind == AnnotationKind.Polygon ? count : count - 1;
        double bestDist = 8.5;
        int bestSeg = -1;
        Point bestProj = default;

        for (int i = 0; i < segCount; i++)
        {
            Point a = ImageToScreen(sel.Points[i]);
            Point b = ImageToScreen(sel.Points[(i + 1) % count]);
            var (d, px, py) = GeometryHelper.ProjectPointToSegment(_mouseScreenPos.X, _mouseScreenPos.Y, a.X, a.Y, b.X, b.Y);
            if (d < bestDist)
            {
                bestDist = d;
                bestSeg = i;
                bestProj = new Point(px, py);
            }
        }

        if (bestSeg >= 0)
        {
            _hoveredEdgeIndex = bestSeg;
            _hoveredEdgeInsertScreenPt = bestProj;
        }
    }

    private Color GetThemeAccentColor()
    {
        if (TryFindResource("Accent") is SolidColorBrush brush)
            return brush.Color;
        return Color.FromRgb(0x29, 0xB6, 0xF6);
    }

    private void UpdateCursor()
    {
        if (_dragMode == DragMode.Pan || _spaceHeld || _activeTool == CanvasTool.Pan)
        {
            Cursor = Cursors.Hand;
            return;
        }

        if (_isHoveringPolygonStart)
        {
            Cursor = Cursors.Hand;
            return;
        }

        if (_activeTool is CanvasTool.Rect or CanvasTool.Obb or CanvasTool.Polygon or CanvasTool.Brush or CanvasTool.Pen or CanvasTool.Eraser or CanvasTool.Line or CanvasTool.Point or CanvasTool.Region)
        {
            Cursor = Cursors.Cross;
            return;
        }

        // Select tool: show resize / vertex / edge-insert cursor when hovering handle
        if (_selectedIds.Count == 1 && _imageSource != null)
        {
            var sel = _annotations.FirstOrDefault(a => !a.IsHidden && _selectedIds.Contains(a.Id));
            if (sel != null && sel.Kind == AnnotationKind.Rect)
            {
                var handles = GetRectHandles(sel);
                for (int i = 0; i < handles.Length; i++)
                {
                    if ((ImageToScreen(handles[i].X, handles[i].Y) - _mouseScreenPos).Length <= 9.0)
                    {
                        Cursor = i switch
                        {
                            0 or 4 => Cursors.SizeNWSE,
                            2 or 6 => Cursors.SizeNESW,
                            1 or 5 => Cursors.SizeNS,
                            3 or 7 => Cursors.SizeWE,
                            _ => Cursors.Arrow
                        };
                        return;
                    }
                }
            }
            else if (sel != null && sel.Kind == AnnotationKind.Obb)
            {
                if ((ImageToScreen(GetObbRotateHandle(sel)) - _mouseScreenPos).Length <= 11.0)
                {
                    Cursor = Cursors.Hand;
                    return;
                }
            }
            else if (sel != null && sel.Kind is AnnotationKind.Polygon or AnnotationKind.Polyline)
            {
                if (_hoveredVertexIndex >= 0)
                {
                    Cursor = Cursors.SizeAll;
                    return;
                }
                if (_hoveredEdgeIndex >= 0)
                {
                    Cursor = Cursors.Cross;
                    return;
                }
            }
        }

        Cursor = Cursors.Arrow;
    }

    private void UpdateHud()
    {
        if (!HasImage)
        {
            PixelHudChanged?.Invoke("W —   H —   X —   Y —");
            return;
        }

        int w = _originalWidth;
        int h = _originalHeight;

        if (!_mouseInside)
        {
            PixelHudChanged?.Invoke($"W {w}   H {h}   X —   Y —");
            return;
        }

        Point img = ScreenToImage(_mouseScreenPos);
        int ix = (int)Math.Floor(img.X);
        int iy = (int)Math.Floor(img.Y);

        if (_dragMode is DragMode.CreateRect or DragMode.CreateObb or DragMode.CreateRegion)
        {
            int bw = (int)Math.Round(Math.Abs(_draftCurrentImg.X - _dragStartImg.X));
            int bh = (int)Math.Round(Math.Abs(_draftCurrentImg.Y - _dragStartImg.Y));
            PixelHudChanged?.Invoke($"W {w}   H {h}   X {ix}   Y {iy}   [ {bw} × {bh} ]");
            return;
        }

        if (_activeTool == CanvasTool.Brush)
        {
            PixelHudChanged?.Invoke($"W {w}   H {h}   X {ix}   Y {iy}   [ Cọ {_brushSize:0}px ]");
            return;
        }

        if (_activeTool == CanvasTool.Eraser)
        {
            PixelHudChanged?.Invoke($"W {w}   H {h}   X {ix}   Y {iy}   [ Tẩy {_brushSize:0}px ]");
            return;
        }

        PixelHudChanged?.Invoke($"W {w}   H {h}   X {ix}   Y {iy}");
    }

    // =========================================================================
    // HANDLE GEOMETRY HELPERS
    // =========================================================================

    private static Point[] GetRectHandles(AnnotationItem r)
    {
        double x1 = r.X, y1 = r.Y, x2 = r.X + r.Width, y2 = r.Y + r.Height;
        double mx = (x1 + x2) * 0.5, my = (y1 + y2) * 0.5;
        return new[]
        {
            new Point(x1, y1), new Point(mx, y1), new Point(x2, y1), new Point(x2, my),
            new Point(x2, y2), new Point(mx, y2), new Point(x1, y2), new Point(x1, my)
        };
    }

    private static Point[] GetObbHandles(AnnotationItem obb)
    {
        double hw = obb.Width * 0.5;
        double hh = obb.Height * 0.5;
        (double lx, double ly)[] local =
        {
            (-hw, -hh), (0, -hh), (hw, -hh), (hw, 0),
            (hw, hh), (0, hh), (-hw, hh), (-hw, 0)
        };

        var pts = new Point[8];
        for (int i = 0; i < 8; i++)
        {
            var (wx, wy) = GeometryHelper.ObbLocalToWorld(local[i].lx, local[i].ly, obb);
            pts[i] = new Point(wx, wy);
        }
        return pts;
    }

    private ImagePoint GetObbRotateHandle(AnnotationItem obb)
    {
        double handleOffset = obb.Height * 0.5 + 24.0 / _zoom;
        var (wx, wy) = GeometryHelper.ObbLocalToWorld(0, -handleOffset, obb);
        return new ImagePoint(wx, wy);
    }

    // =========================================================================
    // RENDERING
    // =========================================================================

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        // Transparent hit-test surface
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

        if (!HasImage || _imageSource == null)
            return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Draw downscaled display bitmap stretched into the exact OriginalWidth × OriginalHeight image rect
        var imgRect = new Rect(_offsetX, _offsetY, _originalWidth * _zoom, _originalHeight * _zoom);
        dc.DrawImage(_imageSource, imgRect);

        // Crisp subtle frame around image
        var framePen = new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1.0);
        dc.DrawRectangle(null, framePen, imgRect);

        // Tile preview grid overlay
        if (_showTileGrid)
            DrawTileGridOverlay(dc);

        // Predict region overlay
        if (_showPredictRegion && _predictRegion != null && _predictRegion.IsValid)
            DrawPredictRegion(dc, _predictRegion, dpi);

        // Draw all visible annotations (unselected first, selected on top)
        foreach (var ann in _annotations)
        {
            if (!ann.IsHidden && !_selectedIds.Contains(ann.Id))
                DrawAnnotation(dc, ann, isSelected: false, dpi);
        }
        foreach (var ann in _annotations)
        {
            if (!ann.IsHidden && _selectedIds.Contains(ann.Id))
                DrawAnnotation(dc, ann, isSelected: true, dpi);
        }

        // Draw temporary in-progress brush mask overlay (semi-transparent class color)
        if (_hasBrushMask && _brushOverlayBitmap != null)
            dc.DrawImage(_brushOverlayBitmap, imgRect);

        // Draw active creation drafts
        DrawDrafts(dc, dpi);

        // Brush / Eraser cursor circle preview or crosshair
        if (_mouseInside && _dragMode != DragMode.Pan && !_spaceHeld)
        {
            if (_activeTool is CanvasTool.Brush or CanvasTool.Eraser)
                DrawBrushCursorPreview(dc);
            else if (_showCrosshair && _activeTool != CanvasTool.Pan)
                DrawCrosshair(dc);
        }
    }

    private void DrawAnnotation(DrawingContext dc, AnnotationItem ann, bool isSelected, double dpi)
    {
        Color baseColor = PaletteService.GetColorForClass(ann.ClassId);
        Color accentColor = GetThemeAccentColor();
        bool isMultiSelected = isSelected && _selectedIds.Count > 1;
        byte fillAlpha = isSelected ? (byte)76 : (byte)32;
        var fillBrush = new SolidColorBrush(Color.FromArgb(fillAlpha, baseColor.R, baseColor.G, baseColor.B));
        var strokeBrush = new SolidColorBrush(baseColor);
        double strokeThick = isSelected ? 2.6 : 1.7;

        var strokePen = new Pen(strokeBrush, strokeThick)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        if (ann.Source == AnnotationSource.Predicted && !ann.Reviewed)
        {
            strokePen.DashStyle = new DashStyle(new[] { 5.0, 3.0 }, 0);
        }

        // Outer luminous accent glow + dark contrast halo behind selected shape
        Pen? glowPen = isSelected
            ? new Pen(
                new SolidColorBrush(Color.FromArgb(isMultiSelected ? (byte)115 : (byte)82, accentColor.R, accentColor.G, accentColor.B)),
                strokeThick + 5.6)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            }
            : null;

        Pen? haloPen = isSelected
            ? new Pen(new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)), strokeThick + 2.4)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            }
            : null;

        // Crisp white dashed overlay on multi-selected shapes so every selected item pops on dark & light images
        Pen? multiSelectPen = isMultiSelected
            ? new Pen(new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)), 1.25)
            {
                LineJoin = PenLineJoin.Round,
                DashStyle = new DashStyle(new[] { 5.0, 4.0 }, 0)
            }
            : null;

        // Overlap or quality warning outer dashed amber border
        bool hasWarn = ann.OverlapWarning || !string.IsNullOrEmpty(ann.QualityWarning);
        Pen? warnPen = hasWarn
            ? new Pen(new SolidColorBrush(Color.FromRgb(255, 193, 7)), 1.8) { DashStyle = DashStyles.Dot }
            : null;

        Point tagAnchor = new Point(0, 0);

        switch (ann.Kind)
        {
            case AnnotationKind.Rect:
            {
                Point tl = ImageToScreen(ann.X, ann.Y);
                var rect = new Rect(tl.X, tl.Y, Math.Max(1, ann.Width * _zoom), Math.Max(1, ann.Height * _zoom));
                if (glowPen != null) dc.DrawRectangle(null, glowPen, rect);
                if (haloPen != null) dc.DrawRectangle(null, haloPen, rect);
                dc.DrawRectangle(fillBrush, strokePen, rect);
                if (multiSelectPen != null) dc.DrawRectangle(null, multiSelectPen, rect);
                if (warnPen != null) dc.DrawRectangle(null, warnPen, Rect.Inflate(rect, 3, 3));
                tagAnchor = tl;

                if (isSelected && _selectedIds.Count == 1)
                {
                    foreach (var hp in GetRectHandles(ann))
                        DrawHandle(dc, ImageToScreen(hp.X, hp.Y), baseColor);
                }
                break;
            }

            case AnnotationKind.Obb:
            {
                var obbImgCorners = ann.GetObbCorners();
                var corners = obbImgCorners.Select(ImageToScreen).ToList();
                var geo = BuildPolygonGeometry(corners, closed: true);
                if (glowPen != null) dc.DrawGeometry(null, glowPen, geo);
                if (haloPen != null) dc.DrawGeometry(null, haloPen, geo);
                dc.DrawGeometry(fillBrush, strokePen, geo);
                if (multiSelectPen != null) dc.DrawGeometry(null, multiSelectPen, geo);
                if (warnPen != null) dc.DrawGeometry(null, warnPen, geo);

                // Direction indicator tick on top edge
                var topMid = ImageToScreen(
                    (obbImgCorners[0].X + obbImgCorners[1].X) * 0.5,
                    (obbImgCorners[0].Y + obbImgCorners[1].Y) * 0.5);
                var center = ImageToScreen(ann.X, ann.Y);
                var dirPen = new Pen(strokeBrush, 1.3) { DashStyle = DashStyles.Dot };
                dc.DrawLine(dirPen, center, topMid);

                tagAnchor = corners.OrderBy(p => p.Y).First();

                if (isSelected && _selectedIds.Count == 1)
                {
                    var rotPt = ImageToScreen(GetObbRotateHandle(ann));
                    dc.DrawLine(new Pen(strokeBrush, 1.4), topMid, rotPt);
                    dc.DrawEllipse(Brushes.White, new Pen(strokeBrush, 2.0), rotPt, 5.5, 5.5);

                    foreach (var hp in GetObbHandles(ann))
                        DrawHandle(dc, ImageToScreen(hp.X, hp.Y), baseColor);
                }
                break;
            }

            case AnnotationKind.Polygon:
            {
                if (ann.Points.Count < 2) break;
                var pts = ann.Points.Select(ImageToScreen).ToList();
                var geo = BuildPolygonGeometry(pts, closed: true);
                if (glowPen != null) dc.DrawGeometry(null, glowPen, geo);
                if (haloPen != null) dc.DrawGeometry(null, haloPen, geo);
                dc.DrawGeometry(fillBrush, strokePen, geo);
                if (multiSelectPen != null) dc.DrawGeometry(null, multiSelectPen, geo);
                if (warnPen != null) dc.DrawGeometry(null, warnPen, geo);

                tagAnchor = pts.OrderBy(p => p.Y).First();

                if (isSelected && _selectedIds.Count == 1)
                {
                    DrawPolygonEdgeAndVertexHandles(dc, ann, pts, baseColor, closed: true);
                }
                break;
            }

            case AnnotationKind.Polyline:
            {
                if (ann.Points.Count < 2) break;
                var pts = ann.Points.Select(ImageToScreen).ToList();
                var geo = BuildPolygonGeometry(pts, closed: false);
                if (glowPen != null) dc.DrawGeometry(null, glowPen, geo);
                if (haloPen != null) dc.DrawGeometry(null, haloPen, geo);
                dc.DrawGeometry(null, strokePen, geo);
                if (multiSelectPen != null) dc.DrawGeometry(null, multiSelectPen, geo);

                tagAnchor = pts[0];

                if (isSelected && _selectedIds.Count == 1)
                {
                    DrawPolygonEdgeAndVertexHandles(dc, ann, pts, baseColor, closed: false);
                }
                break;
            }

            case AnnotationKind.Point:
            {
                if (ann.Points.Count == 0) break;
                Point pt = ImageToScreen(ann.Points[0]);
                double r = isSelected ? 7.2 : 5.5;
                if (isSelected)
                {
                    dc.DrawEllipse(
                        new SolidColorBrush(Color.FromArgb(isMultiSelected ? (byte)110 : (byte)80, accentColor.R, accentColor.G, accentColor.B)),
                        null,
                        pt,
                        r + 5.0,
                        r + 5.0);
                }
                dc.DrawEllipse(fillBrush, haloPen ?? new Pen(Brushes.Black, 2.4), pt, r + 1.5, r + 1.5);
                dc.DrawEllipse(strokeBrush, new Pen(Brushes.White, isSelected ? 2.0 : 1.6), pt, r, r);
                tagAnchor = new Point(pt.X + 8, pt.Y - 10);
                break;
            }
        }

        if (_showLabels)
            DrawLabelTag(dc, ann, tagAnchor, baseColor, isSelected, dpi);
    }

    private void DrawLabelTag(DrawingContext dc, AnnotationItem ann, Point anchor, Color baseColor, bool isSelected, double dpi)
    {
        var parts = new List<string> { ann.DisplayName };
        if (ann.Score.HasValue)
            parts.Add($"{ann.Score.Value:P0}");
        if (ann.Source == AnnotationSource.Predicted)
            parts.Add("AI");
        if (ann.Reviewed)
            parts.Add("✓");
        if (ann.OverlapWarning || !string.IsNullOrEmpty(ann.QualityWarning))
            parts.Add("⚠");

        string labelText = string.Join(" · ", parts);

        // Compute readable foreground (dark or white depending on luminance)
        double lum = 0.299 * baseColor.R + 0.587 * baseColor.G + 0.114 * baseColor.B;
        Brush fg = lum > 155 ? new SolidColorBrush(Color.FromRgb(12, 16, 22)) : Brushes.White;

        var ft = new FormattedText(
            labelText,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            LabelTypeface,
            11.0,
            fg,
            dpi);

        double padX = 6, padY = 2;
        double boxW = ft.Width + padX * 2;
        double boxH = ft.Height + padY * 2;
        double x = Math.Clamp(anchor.X, 4, Math.Max(4, ActualWidth - boxW - 4));
        double y = anchor.Y - boxH - 3;
        if (y < 4) y = anchor.Y + 4;

        var bg = new SolidColorBrush(Color.FromArgb(isSelected ? (byte)248 : (byte)215, baseColor.R, baseColor.G, baseColor.B));
        Pen? tagBorder = isSelected ? new Pen(Brushes.White, 1.3) : null;
        dc.DrawRoundedRectangle(bg, tagBorder, new Rect(x, y, boxW, boxH), 3.5, 3.5);
        dc.DrawText(ft, new Point(x + padX, y + padY));
    }

    private void DrawPolygonEdgeAndVertexHandles(
        DrawingContext dc,
        AnnotationItem ann,
        List<Point> screenPts,
        Color baseColor,
        bool closed)
    {
        Color accent = GetThemeAccentColor();
        var accentBrush = new SolidColorBrush(accent);
        int count = screenPts.Count;
        int segCount = closed ? count : count - 1;

        // Highlight hovered edge + preview insertion point
        if (_activeTool == CanvasTool.Select && _hoveredEdgeIndex >= 0 && _hoveredEdgeIndex < segCount)
        {
            Point a = screenPts[_hoveredEdgeIndex];
            Point b = screenPts[(_hoveredEdgeIndex + 1) % count];
            var edgeGlow = new Pen(new SolidColorBrush(Color.FromArgb(95, accent.R, accent.G, accent.B)), 7.0)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            var edgeHi = new Pen(accentBrush, 2.8)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            dc.DrawLine(edgeGlow, a, b);
            dc.DrawLine(edgeHi, a, b);

            // Insert preview circle with "+" mark
            Point ins = _hoveredEdgeInsertScreenPt;
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(230, accent.R, accent.G, accent.B)),
                new Pen(Brushes.White, 1.5), ins, 6.0, 6.0);
            var plusPen = new Pen(Brushes.White, 1.4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawLine(plusPen, new Point(ins.X - 2.8, ins.Y), new Point(ins.X + 2.8, ins.Y));
            dc.DrawLine(plusPen, new Point(ins.X, ins.Y - 2.8), new Point(ins.X, ins.Y + 2.8));
        }

        // Draw vertex handles (selected & hovered states distinct)
        bool isVertexOwner = _selectedVertexAnnotationId == ann.Id;
        for (int i = 0; i < count; i++)
        {
            Point pt = screenPts[i];
            bool isVertSelected = isVertexOwner && _selectedVertexIndex == i;
            bool isVertHovered = _activeTool == CanvasTool.Select && _hoveredVertexIndex == i;

            if (isVertSelected || isVertHovered)
            {
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(80, accent.R, accent.G, accent.B)), null, pt, 9.5, 9.5);
                dc.DrawEllipse(isVertSelected ? accentBrush : Brushes.White,
                    new Pen(isVertSelected ? Brushes.White : accentBrush, 2.2),
                    pt, 5.8, 5.8);
            }
            else
            {
                DrawHandle(dc, pt, baseColor, circle: true);
            }
        }
    }

    private static void DrawHandle(DrawingContext dc, Point center, Color color, bool circle = false)
    {
        var pen = new Pen(new SolidColorBrush(color), 1.6);
        if (circle)
        {
            dc.DrawEllipse(Brushes.White, pen, center, 4.5, 4.5);
        }
        else
        {
            dc.DrawRectangle(Brushes.White, pen, new Rect(center.X - 4, center.Y - 4, 8, 8));
        }
    }

    private void DrawDrafts(DrawingContext dc, double dpi)
    {
        Color color = _dragMode == DragMode.CreateRegion
            ? Color.FromRgb(0x1F, 0xB6, 0xFF)
            : PaletteService.GetColorForClass(ActiveClassId);
        var strokeBrush = new SolidColorBrush(color);
        var fillBrush = new SolidColorBrush(Color.FromArgb(40, color.R, color.G, color.B));
        var pen = new Pen(strokeBrush, 2.0) { DashStyle = DashStyles.Dash };

        if (_dragMode is DragMode.CreateRect or DragMode.CreateObb or DragMode.CreateRegion)
        {
            Point p1 = ImageToScreen(_dragStartImg.X, _dragStartImg.Y);
            Point p2 = ImageToScreen(_draftCurrentImg.X, _draftCurrentImg.Y);
            var rect = new Rect(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y), Math.Abs(p2.X - p1.X), Math.Abs(p2.Y - p1.Y));
            dc.DrawRectangle(fillBrush, pen, rect);

            // Size pill while dragging
            int bw = (int)Math.Round(Math.Abs(_draftCurrentImg.X - _dragStartImg.X));
            int bh = (int)Math.Round(Math.Abs(_draftCurrentImg.Y - _dragStartImg.Y));
            string dimText = _dragMode == DragMode.CreateRegion ? $"Vùng predict: {bw} × {bh}" : $"{bw} × {bh}";
            var ft = new FormattedText(dimText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 11.0, Brushes.White, dpi);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(215, 14, 18, 24)), null,
                new Rect(rect.Left, Math.Max(4, rect.Top - ft.Height - 8), ft.Width + 12, ft.Height + 4), 4, 4);
            dc.DrawText(ft, new Point(rect.Left + 6, Math.Max(6, rect.Top - ft.Height - 6)));
        }
        else if (_draftPoints.Count > 0)
        {
            var pts = _draftPoints.Select(ImageToScreen).ToList();
            bool closingHover = _isHoveringPolygonStart && _activeTool == CanvasTool.Polygon && pts.Count >= 3;
            Color accentColor = GetThemeAccentColor();
            var accentBrush = new SolidColorBrush(accentColor);

            if (closingHover)
            {
                var closedPreviewGeo = BuildPolygonGeometry(pts, closed: true);
                dc.DrawGeometry(fillBrush, null, closedPreviewGeo);
            }

            var geo = BuildPolygonGeometry(pts, closed: false);
            dc.DrawGeometry(null, new Pen(strokeBrush, 2.0) { LineJoin = PenLineJoin.Round }, geo);

            if (closingHover)
            {
                var closePreviewPen = new Pen(accentBrush, 2.2)
                {
                    DashStyle = new DashStyle(new[] { 5.0, 3.0 }, 0),
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                dc.DrawLine(closePreviewPen, pts[^1], pts[0]);
            }
            else if (_mouseInside)
            {
                dc.DrawLine(pen, pts[^1], _mouseScreenPos);
                if (_activeTool == CanvasTool.Polygon && pts.Count >= 2)
                {
                    var closePen = new Pen(new SolidColorBrush(Color.FromArgb(140, color.R, color.G, color.B)), 1.2)
                    {
                        DashStyle = DashStyles.Dot
                    };
                    dc.DrawLine(closePen, _mouseScreenPos, pts[0]);
                }
            }

            const double normalRadius = 4.2;
            var vertexPen = new Pen(strokeBrush, 1.8);
            for (int i = 1; i < pts.Count; i++)
            {
                dc.DrawEllipse(Brushes.White, vertexPen, pts[i], normalRadius, normalRadius);
            }

            if (closingHover)
            {
                // Luminous close-polygon start marker (~1.85x normal vertex: outer soft glow + accent ring + bright white core)
                double highlightRadius = normalRadius * 1.85;
                var outerGlowBrush = new SolidColorBrush(Color.FromArgb(72, accentColor.R, accentColor.G, accentColor.B));
                var contrastHaloPen = new Pen(new SolidColorBrush(Color.FromArgb(165, 0, 0, 0)), 1.2);
                dc.DrawEllipse(outerGlowBrush, null, pts[0], highlightRadius + 4.2, highlightRadius + 4.2);
                dc.DrawEllipse(accentBrush, contrastHaloPen, pts[0], highlightRadius, highlightRadius);
                dc.DrawEllipse(Brushes.White, null, pts[0], normalRadius, normalRadius);
            }
            else
            {
                bool canClose = _activeTool == CanvasTool.Polygon && pts.Count >= 3;
                dc.DrawEllipse(
                    canClose ? strokeBrush : Brushes.White,
                    vertexPen,
                    pts[0],
                    canClose ? 5.0 : normalRadius,
                    canClose ? 5.0 : normalRadius);
            }
        }
        else if (_dragMode == DragMode.DrawPen && _penPoints.Count >= 2)
        {
            var pts = _penPoints.Select(ImageToScreen).ToList();
            var closedGeo = BuildPolygonGeometry(pts, closed: true);
            dc.DrawGeometry(fillBrush, null, closedGeo);

            var openGeo = BuildPolygonGeometry(pts, closed: false);
            var penStroke = new Pen(strokeBrush, 2.0)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            dc.DrawGeometry(null, penStroke, openGeo);

            var closePen = new Pen(new SolidColorBrush(Color.FromArgb(150, color.R, color.G, color.B)), 1.3)
            {
                DashStyle = DashStyles.Dot
            };
            dc.DrawLine(closePen, pts[^1], pts[0]);
            dc.DrawEllipse(strokeBrush, new Pen(Brushes.White, 1.2), pts[0], 3.5, 3.5);
        }
        else if (_dragMode == DragMode.ErasePolygon && _eraserPolygonStrokes.Count > 0)
        {
            double strokeWidth = Math.Max(2.0, _brushSize * _zoom);
            var erasePreviewPen = new Pen(new SolidColorBrush(Color.FromArgb(110, 242, 109, 117)), strokeWidth)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                Point p0 = ImageToScreen(_eraserPolygonStrokes[0].From);
                ctx.BeginFigure(p0, isFilled: false, isClosed: false);
                foreach (var seg in _eraserPolygonStrokes)
                    ctx.LineTo(ImageToScreen(seg.To), isStroked: true, isSmoothJoin: true);
            }
            geo.Freeze();
            dc.DrawGeometry(null, erasePreviewPen, geo);
        }
    }

    private void DrawBrushCursorPreview(DrawingContext dc)
    {
        double radius = Math.Max(1.5, (_brushSize * 0.5) * _zoom);
        var haloPen = new Pen(new SolidColorBrush(Color.FromArgb(185, 0, 0, 0)), 2.2);

        if (_activeTool == CanvasTool.Brush)
        {
            Color c = PaletteService.GetColorForClass(_activeClassId);
            var fill = new SolidColorBrush(Color.FromArgb(36, c.R, c.G, c.B));
            var ringPen = new Pen(new SolidColorBrush(c), 1.4);
            dc.DrawEllipse(fill, haloPen, _mouseScreenPos, radius, radius);
            dc.DrawEllipse(null, ringPen, _mouseScreenPos, radius, radius);
            if (radius >= 6.0)
                dc.DrawEllipse(new SolidColorBrush(c), null, _mouseScreenPos, 1.5, 1.5);
        }
        else
        {
            // Eraser: circle outline preview
            var ringPen = new Pen(new SolidColorBrush(Color.FromArgb(245, 255, 255, 255)), 1.4)
            {
                DashStyle = new DashStyle(new[] { 4.0, 3.0 }, 0)
            };
            dc.DrawEllipse(null, haloPen, _mouseScreenPos, radius, radius);
            dc.DrawEllipse(null, ringPen, _mouseScreenPos, radius, radius);
            if (radius >= 6.0)
                dc.DrawEllipse(Brushes.White, null, _mouseScreenPos, 1.2, 1.2);
        }
    }

    private void DrawPredictRegion(DrawingContext dc, RegionBox region, double dpi)
    {
        Point tl = ImageToScreen(region.X, region.Y);
        var rect = new Rect(tl.X, tl.Y, region.Width * _zoom, region.Height * _zoom);

        var accent = Color.FromRgb(0x1F, 0xB6, 0xFF);
        var fill = new SolidColorBrush(Color.FromArgb(24, accent.R, accent.G, accent.B));
        var pen = new Pen(new SolidColorBrush(accent), 2.0) { DashStyle = new DashStyle(new[] { 6.0, 4.0 }, 0) };
        dc.DrawRectangle(fill, pen, rect);

        string text = $"VÙNG PREDICT ({region.Width:0}×{region.Height:0})";
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelTypeface, 10.5, Brushes.White, dpi);
        var tagBg = new SolidColorBrush(Color.FromArgb(220, 14, 42, 61));
        double ty = Math.Max(4, rect.Top - ft.Height - 6);
        dc.DrawRoundedRectangle(tagBg, new Pen(new SolidColorBrush(accent), 1), new Rect(rect.Left, ty, ft.Width + 12, ft.Height + 4), 4, 4);
        dc.DrawText(ft, new Point(rect.Left + 6, ty + 2));
    }

    private void DrawTileGridOverlay(DrawingContext dc)
    {
        if (!HasImage) return;

        int rx = 0, ry = 0, rw = _originalWidth, rh = _originalHeight;
        if (_showPredictRegion && _predictRegion != null && _predictRegion.IsValid)
        {
            rx = Math.Clamp((int)Math.Floor(_predictRegion.X), 0, _originalWidth - 1);
            ry = Math.Clamp((int)Math.Floor(_predictRegion.Y), 0, _originalHeight - 1);
            rw = Math.Clamp((int)Math.Ceiling(_predictRegion.Width), 1, _originalWidth - rx);
            rh = Math.Clamp((int)Math.Ceiling(_predictRegion.Height), 1, _originalHeight - ry);
        }

        int stride = Math.Max(32, (int)Math.Round(_tileSize * (1.0f - _tileOverlap)));
        var tilePen = new Pen(new SolidColorBrush(Color.FromArgb(110, 61, 220, 151)), 1.0)
        {
            DashStyle = new DashStyle(new[] { 4.0, 4.0 }, 0)
        };

        // Cull tiles to visible viewport bounds + hard draw cap so >50,000px images stay fluid
        Point visTl = ScreenToImage(new Point(0, 0));
        Point visBr = ScreenToImage(new Point(ActualWidth, ActualHeight));
        double visMinX = Math.Max(rx, visTl.X - _tileSize);
        double visMinY = Math.Max(ry, visTl.Y - _tileSize);
        double visMaxX = Math.Min(rx + rw, visBr.X + _tileSize);
        double visMaxY = Math.Min(ry + rh, visBr.Y + _tileSize);
        if (visMaxX <= visMinX || visMaxY <= visMinY) return;

        int startTy = ry + Math.Max(0, (int)Math.Floor((visMinY - ry) / stride)) * stride;
        int startTx = rx + Math.Max(0, (int)Math.Floor((visMinX - rx) / stride)) * stride;
        int drawn = 0;
        const int maxVisibleTiles = 2500;

        for (int ty = startTy; ty < visMaxY && drawn < maxVisibleTiles; ty += stride)
        {
            int y = Math.Min(ty, Math.Max(ry, ry + rh - _tileSize));
            int h = Math.Min(_tileSize, ry + rh - y);
            for (int tx = startTx; tx < visMaxX && drawn < maxVisibleTiles; tx += stride)
            {
                int x = Math.Min(tx, Math.Max(rx, rx + rw - _tileSize));
                int w = Math.Min(_tileSize, rx + rw - x);
                Point tl = ImageToScreen(x, y);
                dc.DrawRectangle(null, tilePen, new Rect(tl.X, tl.Y, w * _zoom, h * _zoom));
                drawn++;
                if (x + _tileSize >= rx + rw) break;
            }
            if (y + _tileSize >= ry + rh) break;
        }
    }

    private void DrawCrosshair(DrawingContext dc)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromArgb(100, 31, 182, 255)), 1.0)
        {
            DashStyle = new DashStyle(new[] { 4.0, 4.0 }, 0)
        };
        dc.DrawLine(pen, new Point(0, _mouseScreenPos.Y), new Point(ActualWidth, _mouseScreenPos.Y));
        dc.DrawLine(pen, new Point(_mouseScreenPos.X, 0), new Point(_mouseScreenPos.X, ActualHeight));
    }

    private static StreamGeometry BuildPolygonGeometry(IReadOnlyList<Point> pts, bool closed)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(pts[0], isFilled: closed, isClosed: closed);
            for (int i = 1; i < pts.Count; i++)
                ctx.LineTo(pts[i], isStroked: true, isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }
}
