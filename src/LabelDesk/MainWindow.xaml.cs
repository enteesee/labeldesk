using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using LabelDesk.Dialogs;
using LabelDesk.Models;
using LabelDesk.Services;
using Microsoft.Win32;
using CvMat = OpenCvSharp.Mat;

namespace LabelDesk;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<LabelClass> _classes = new();
    private readonly ObservableCollection<ImageEntry> _images = new();
    private readonly ObservableCollection<ImageEntry> _visibleImages = new();
    private readonly ObservableCollection<AnnotationItem> _visibleRows = new();
    private readonly UndoManager _undoManager = new();
    private readonly OnnxInferenceService _onnxService = new();
    private readonly ImageCacheService _imageCache = new();

    private AppSettings _settings = new();
    private Dictionary<ShortcutAction, ShortcutBinding> _shortcuts = ShortcutService.CreateDefaults();
    private ExportMode _exportMode = ExportMode.Labelme;
    private readonly List<string> _recentClasses = new();

    private readonly List<AnnotationItem> _clipboardAnnotations = new();
    private string? _clipboardSourceImagePath;
    private int _pasteCascadeCount;

    private ImageEntry? _currentImage;
    private ImageEntry? _selectedNavImage;
    private LoadedDisplayImage? _currentDisplayImage;
    private CvMat? _currentDisplayToneMat;
    private string? _currentFolderPath;
    private int _nextClassId;

    private PredictConfig _predictConfig = new();
    private readonly ToneConfig _toneConfig = new();

    private CancellationTokenSource? _predictCts;
    private CancellationTokenSource? _imageLoadCts;
    private long _imageLoadSequence;
    private bool _isLoadingImage;
    private bool _isPredicting;
    private bool _isReady;
    private bool _syncingSelection;
    private bool _syncingScroll;
    private bool _syncingFolderSelection;
    private bool _currentImageDirty;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettingsService.Load();
        _shortcuts = ShortcutService.LoadFromStorage(_settings.Shortcuts);
        _exportMode = _settings.ExportMode;
        _recentClasses.AddRange(_settings.RecentClasses.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(8));
        if (!string.IsNullOrWhiteSpace(_settings.LastFolderPath) && Directory.Exists(_settings.LastFolderPath))
            _currentFolderPath = _settings.LastFolderPath;

        // Apply persisted theme & UI toggles before ready
        App.ApplyTheme(_settings.IsLightTheme);
        ThemeButton.Content = _settings.IsLightTheme ? "☀  Sáng" : "☾  Tối";

        ExportModeLabelme.IsChecked = _exportMode == ExportMode.Labelme;
        ExportModeYolo.IsChecked = _exportMode == ExportMode.Yolo;
        ExportModeCoco.IsChecked = _exportMode == ExportMode.Coco;

        AutoSaveInput.IsChecked = _settings.AutoSave;
        KeepPreviousInput.IsChecked = _settings.KeepPreviousLabels;
        SnapEdgesInput.IsChecked = _settings.SnapToEdges;
        ShowLabelsInput.IsChecked = _settings.ShowLabels;
        LockClassInput.IsChecked = _settings.LockActiveClass;
        ReviewedOnlyInput.IsChecked = _settings.ReviewedOnlyExport;
        BrushSizeSlider.Value = Math.Clamp(_settings.BrushSize, BrushSizeSlider.Minimum, BrushSizeSlider.Maximum);

        // No default "object" class — user picks or creates class when drawing or loads from label files/model
        ActiveClassCombo.ItemsSource = _classes;
        FolderImages.ItemsSource = _visibleImages;
        Rows.ItemsSource = _visibleRows;

        // Wire canvas events
        View.ViewportChanged += OnCanvasViewportChanged;
        View.PixelHudChanged += text => PixelText.Text = text;
        View.SelectionChanged += OnCanvasSelectionChanged;
        View.AnnotationCreated += OnCanvasAnnotationCreated;
        View.AnnotationsCreated += OnCanvasAnnotationsCreated;
        View.AnnotationEditStarted += OnCanvasAnnotationEditStarted;
        View.AnnotationModified += OnCanvasAnnotationModified;
        View.PredictRegionChanged += OnCanvasPredictRegionChanged;
        View.AnnotationDoubleClicked += OnCanvasAnnotationDoubleClicked;
        View.BrushMaskStateChanged += OnCanvasBrushMaskStateChanged;
        View.StatusMessageRequested += SetStatus;

        View.SnapToEdges = _settings.SnapToEdges;
        View.ShowLabels = _settings.ShowLabels;
        View.BrushSize = BrushSizeSlider.Value;
        BrushSizeText.Text = $"{BrushSizeSlider.Value:0} px";

        _isReady = true;

        SelectTool(CanvasTool.Select);
        SyncActiveClassToCanvas();
        UpdateExportModeUi();
        RefreshShortcutTooltips();
        UpdateUiState();
    }

    private void SaveSettings()
    {
        if (!_isReady) return;
        _settings.ExportMode = _exportMode;
        _settings.IsLightTheme = App.IsLightTheme;
        _settings.AutoSave = AutoSaveInput.IsChecked == true;
        _settings.KeepPreviousLabels = KeepPreviousInput.IsChecked == true;
        _settings.SnapToEdges = SnapEdgesInput.IsChecked == true;
        _settings.ShowLabels = ShowLabelsInput.IsChecked == true;
        _settings.LockActiveClass = LockClassInput.IsChecked == true;
        _settings.ReviewedOnlyExport = ReviewedOnlyInput.IsChecked == true;
        _settings.BrushSize = BrushSizeSlider.Value;
        _settings.LastFolderPath = _currentFolderPath;
        _settings.RecentClasses = _recentClasses.Take(8).ToList();
        _settings.Shortcuts = ShortcutService.ToStorage(_shortcuts);
        AppSettingsService.Save(_settings);
    }

    private void RecordRecentClass(string className)
    {
        if (string.IsNullOrWhiteSpace(className)) return;
        _recentClasses.RemoveAll(c => string.Equals(c, className, StringComparison.OrdinalIgnoreCase));
        _recentClasses.Insert(0, className.Trim());
        if (_recentClasses.Count > 8)
            _recentClasses.RemoveRange(8, _recentClasses.Count - 8);
        SaveSettings();
    }

    // =========================================================================
    // FILE / FOLDER / LABEL FILE ACTIONS (NO PROJECT FILE)
    // =========================================================================

    private void OpenImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Mở ảnh",
            Filter = "Tệp ảnh|*.jpg;*.jpeg;*.png;*.bmp;*.webp;*.tif;*.tiff|Tất cả tệp|*.*",
            Multiselect = true
        };
        if (!string.IsNullOrEmpty(_currentFolderPath) && Directory.Exists(_currentFolderPath))
            dlg.InitialDirectory = _currentFolderPath;

        if (dlg.ShowDialog(this) != true || dlg.FileNames.Length == 0)
            return;

        LoadImagePaths(dlg.FileNames);
    }

    private void LoadImagePaths(IEnumerable<string> rawPaths)
    {
        var ordered = rawPaths
            .Where(p => File.Exists(p) && ProjectStorageService.IsSupportedImage(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordered.Count == 0) return;

        FlushBeforeLeavingCurrentImage();
        _imageCache.Clear();

        _currentFolderPath = Path.GetDirectoryName(ordered[0]);
        SaveSettings();

        _images.Clear();
        var cocoCache = new Dictionary<string, JsonDocument?>(StringComparer.OrdinalIgnoreCase);
        int loadedLabelFiles = 0;
        try
        {
            foreach (string path in ordered)
            {
                var entry = CreateImageEntryWithLabels(path, cocoCache, out bool hadLabels);
                if (hadLabels) loadedLabelFiles++;
                _images.Add(entry);
            }
        }
        finally
        {
            foreach (var doc in cocoCache.Values)
                doc?.Dispose();
        }

        if (ActiveClassCombo.SelectedItem == null && _classes.Count > 0)
            ActiveClassCombo.SelectedIndex = 0;
        SyncActiveClassToCanvas();

        ImageFilterCombo.SelectedIndex = 0;
        RefreshVisibleImages();
        FolderPanel.Visibility = _images.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        string summaryStatus = $"Đã mở {_images.Count} ảnh (nạp sẵn nhãn {loadedLabelFiles} ảnh theo mode {LabelFileService.GetModeDisplayName(_exportMode)}).";
        _ = LoadImageEntryAsync(_images[0], loadedStatusOverride: summaryStatus);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Chọn thư mục chứa ảnh"
        };
        if (!string.IsNullOrEmpty(_currentFolderPath) && Directory.Exists(_currentFolderPath))
            dlg.InitialDirectory = _currentFolderPath;

        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        LoadFolder(dlg.FolderName);
    }

    private void LoadFolder(string folderPath)
    {
        var files = ProjectStorageService.ScanImageFolder(folderPath);
        if (files.Count == 0)
        {
            MessageBox.Show(
                "Không tìm thấy ảnh hợp lệ (jpg, png, bmp, webp, tif) trong thư mục đã chọn.",
                "LabelDesk",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        FlushBeforeLeavingCurrentImage();
        _imageCache.Clear();

        _currentFolderPath = folderPath;
        SaveSettings();

        _images.Clear();
        var cocoCache = new Dictionary<string, JsonDocument?>(StringComparer.OrdinalIgnoreCase);
        int loadedLabelFiles = 0;
        try
        {
            foreach (string path in files)
            {
                var entry = CreateImageEntryWithLabels(path, cocoCache, out bool hadLabels);
                if (hadLabels) loadedLabelFiles++;
                _images.Add(entry);
            }
        }
        finally
        {
            foreach (var doc in cocoCache.Values)
                doc?.Dispose();
        }

        if (ActiveClassCombo.SelectedItem == null && _classes.Count > 0)
            ActiveClassCombo.SelectedIndex = 0;
        SyncActiveClassToCanvas();

        ImageFilterCombo.SelectedIndex = 0;
        RefreshVisibleImages();
        FolderPanel.Visibility = Visibility.Visible;
        string summaryStatus = $"Đã mở thư mục ({_images.Count} ảnh, nạp sẵn nhãn {loadedLabelFiles} ảnh · mode {LabelFileService.GetModeDisplayName(_exportMode)}): {folderPath}";
        _ = LoadImageEntryAsync(_images[0], loadedStatusOverride: summaryStatus);
    }

    private ImageEntry CreateImageEntryWithLabels(
        string imagePath,
        Dictionary<string, JsonDocument?> cocoCache,
        out bool loadedFromDisk)
    {
        var entry = new ImageEntry { FilePath = imagePath };
        loadedFromDisk = LabelFileService.LoadImageLabels(
            entry,
            _exportMode,
            (name, prefId) => EnsureClassExists(name, prefId),
            _classes,
            cocoCache);
        return entry;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0)
            return;

        if (dropped.Length == 1 && Directory.Exists(dropped[0]))
        {
            LoadFolder(dropped[0]);
            return;
        }

        var imgPaths = new List<string>();
        foreach (string item in dropped)
        {
            if (Directory.Exists(item))
                imgPaths.AddRange(ProjectStorageService.ScanImageFolder(item));
            else if (File.Exists(item) && ProjectStorageService.IsSupportedImage(item))
                imgPaths.Add(item);
        }

        if (imgPaths.Count > 0)
            LoadImagePaths(imgPaths);
        else
            SetStatus("Không có tệp ảnh hợp lệ trong mục vừa kéo thả.");
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentImageManual();
    }

    private void SaveCurrentImageManual()
    {
        if (_currentImage == null)
        {
            SetStatus("Chưa mở ảnh để lưu nhãn.");
            return;
        }

        try
        {
            if (View.HasBrushMask)
                View.CommitBrushMask();

            string savedPath = LabelFileService.SaveImageLabels(_currentImage, _images, _classes, _exportMode);
            _currentImageDirty = false;
            SetStatus($"Đã lưu nhãn ({LabelFileService.GetModeDisplayName(_exportMode)}): {Path.GetFileName(savedPath)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Lỗi khi lưu file nhãn:\n{ex.Message}", "Lỗi lưu nhãn", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveCurrentImageLabelsIfAutoSave()
    {
        if (_currentImage == null || AutoSaveInput.IsChecked != true) return;
        try
        {
            LabelFileService.SaveImageLabels(_currentImage, _images, _classes, _exportMode);
            _currentImageDirty = false;
        }
        catch (Exception ex)
        {
            SetStatus($"Cảnh báo tự lưu thất bại: {ex.Message}");
        }
    }

    private void FlushBeforeLeavingCurrentImage()
    {
        if (_currentImage == null) return;
        if (View.HasBrushMask)
            View.CommitBrushMask();

        if (AutoSaveInput.IsChecked == true)
        {
            bool needsSave = _currentImageDirty ||
                             (_currentImage.Annotations.Count > 0 &&
                              !File.Exists(LabelFileService.GetLabelFilePath(_currentImage.FilePath, _exportMode)));
            if (needsSave)
                SaveCurrentImageLabelsIfAutoSave();
        }
    }

    private void AutoSave_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings();
        if (AutoSaveInput.IsChecked == true && _currentImage != null)
        {
            if (_currentImageDirty || _currentImage.Annotations.Count > 0)
                SaveCurrentImageLabelsIfAutoSave();
            SetStatus($"Đã bật Tự lưu ({LabelFileService.GetModeDisplayName(_exportMode)} cạnh ảnh).");
        }
        else
        {
            SetStatus("Đã tắt Tự lưu (dùng Ctrl+S hoặc nút Lưu nhãn để lưu thủ công).");
        }
    }

    private void KeepPrevious_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings();
    }

    private void ReviewedOnly_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings();
    }

    private void LockClass_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings();
        if (LockClassInput.IsChecked == true)
        {
            if (ActiveClassCombo.SelectedItem is LabelClass cls)
                SetStatus($"Đã khóa lớp \"{cls.Name}\": vẽ tiếp sẽ gán luôn không hỏi lại.");
            else
                SetStatus("Đã bật Khóa lớp (sẽ hỏi 1 lần cho đối tượng đầu tiên rồi khóa lớp đó).");
        }
        else
        {
            SetStatus("Đã tắt Khóa lớp: vẽ xong mỗi đối tượng sẽ hiện hộp chọn nhãn.");
        }
    }

    private void DeleteLabelFile_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null) return;

        string targetPath = LabelFileService.GetLabelFilePath(_currentImage.FilePath, _exportMode);
        string targetName = Path.GetFileName(targetPath);
        bool existsOnDisk = File.Exists(targetPath);
        var otherFiles = LabelFileService.FindOtherModeLabelFiles(_currentImage.FilePath, _exportMode);

        string detail = _exportMode == ExportMode.Coco
            ? $"Thao tác này sẽ xóa toàn bộ nhãn của ảnh \"{_currentImage.FileName}\" trên màn hình và cập nhật/xóa khỏi file {targetName}."
            : existsOnDisk
                ? $"Thao tác này sẽ XÓA file nhãn \"{targetName}\" trên ổ đĩa và xóa toàn bộ nhãn đang hiện trên ảnh \"{_currentImage.FileName}\"."
                : $"Chưa có file \"{targetName}\" trên ổ đĩa. Thao tác này sẽ xóa toàn bộ nhãn đang hiện trên ảnh \"{_currentImage.FileName}\".";

        string otherNote = otherFiles.Count > 0
            ? $"\n\nGhi chú: Cạnh ảnh còn có file nhãn của mode khác ({string.Join(", ", otherFiles)}) — chỉ xử lý file theo mode đang chọn ({LabelFileService.GetModeDisplayName(_exportMode)})."
            : string.Empty;

        var confirm = MessageBox.Show(
            $"{detail}{otherNote}\n\n• Không xóa file ảnh gốc.\n• Lưu ý: Undo không thể khôi phục file đã xóa trên ổ đĩa.\n\nBạn có chắc chắn muốn tiếp tục?",
            "Xác nhận xóa file nhãn",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            View.CancelDraft();
            View.CancelBrushMask();

            var res = LabelFileService.DeleteImageLabelFile(_currentImage, _images, _classes, _exportMode);

            _currentImage.Annotations.Clear();
            _currentImage.Completed = false;
            _currentImage.RefreshCaption();
            _undoManager.Clear();
            _currentImageDirty = false;

            View.SetSelection(Array.Empty<string>());
            RecalculateOverlapWarnings();
            RefreshLabelList();
            RefreshVisibleImages();
            View.InvalidateVisual();
            UpdateUiState();
            SetStatus(res.Message);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể xóa file nhãn:\n{ex.Message}", "Lỗi xóa file nhãn", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // =========================================================================
    // IMAGE LOADING, FILTERING & NAVIGATION (ASYNC + DOWNSCALED + PREFETCH CACHE)
    // =========================================================================

    private async Task LoadImageEntryAsync(
        ImageEntry target,
        bool forceReload = false,
        string? loadedStatusOverride = null)
    {
        var prevImage = _currentImage;
        if (prevImage != null && prevImage != target)
        {
            FlushBeforeLeavingCurrentImage();
        }

        if (!forceReload &&
            prevImage == target &&
            _currentDisplayImage != null &&
            !_isLoadingImage &&
            ErrorOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        long seq = Interlocked.Increment(ref _imageLoadSequence);
        _imageLoadCts?.Cancel();
        _imageLoadCts?.Dispose();
        _imageLoadCts = new CancellationTokenSource();
        CancellationToken ct = _imageLoadCts.Token;

        _selectedNavImage = target;
        _syncingFolderSelection = true;
        FolderImages.SelectedItem = target;
        if (FolderImages.SelectedItem != null)
            FolderImages.ScrollIntoView(target);
        _syncingFolderSelection = false;

        // Instant zero-flicker path when neighbor was already prefetched in cache
        if (!forceReload && _imageCache.TryGet(target.FilePath, out var cached) && cached != null)
        {
            ApplyLoadedImageToUi(target, cached, prevImage, loadedStatusOverride);
            ScheduleNeighborPrefetch(target, cached);
            return;
        }

        // Non-blocking loading state on cache miss
        _isLoadingImage = true;
        EmptyState.Visibility = Visibility.Collapsed;
        ErrorOverlay.Visibility = Visibility.Collapsed;
        LoadingTitleText.Text = $"Đang tải ảnh: {target.FileName}";
        LoadingDetailText.Text = target.Width > 0 && target.Height > 0
            ? $"Kích thước gốc {target.Width:N0} × {target.Height:N0} px · đang giải mã thu nhỏ cho hiển thị..."
            : "Đang đọc thông tin ảnh và giải mã tối ưu cho hiển thị...";
        LoadingOverlay.Visibility = Visibility.Visible;
        View.IsHitTestVisible = false;
        TonePanel.IsEnabled = false;
        View.CancelDraft();
        View.CancelBrushMask();

        if (!_isPredicting)
        {
            RunProgress.IsIndeterminate = true;
            RunProgress.Visibility = Visibility.Visible;
        }

        SetStatus($"Đang tải ảnh: {target.FileName}...");
        UpdateUiState();

        try
        {
            LoadedDisplayImage loaded = await _imageCache.GetOrLoadAsync(
                target.FilePath,
                forceReload: forceReload,
                cancellationToken: ct);

            if (seq != _imageLoadSequence || ct.IsCancellationRequested)
                return;

            ApplyLoadedImageToUi(target, loaded, prevImage, loadedStatusOverride);
            ScheduleNeighborPrefetch(target, loaded);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer navigation request — silently ignore
        }
        catch (Exception ex)
        {
            if (seq != _imageLoadSequence)
                return;

            ApplyImageLoadFailureToUi(target, ex);
        }
    }

    private void ApplyLoadedImageToUi(
        ImageEntry target,
        LoadedDisplayImage loaded,
        ImageEntry? prevImage,
        string? statusOverride)
    {
        _isLoadingImage = false;
        _currentDisplayToneMat?.Dispose();
        _currentDisplayToneMat = null;
        _currentDisplayImage = loaded;

        target.Width = loaded.OriginalWidth;
        target.Height = loaded.OriginalHeight;

        bool copiedFromPrev = false;
        // Keep previous labels if checkbox is checked and target image currently has 0 annotations
        if (KeepPreviousInput.IsChecked == true &&
            prevImage != null &&
            prevImage != target &&
            target.Annotations.Count == 0 &&
            prevImage.Annotations.Count > 0)
        {
            foreach (var oldAnn in prevImage.Annotations)
            {
                var copied = oldAnn.Clone(newId: true);
                copied.Source = AnnotationSource.Copied;
                copied.Reviewed = false;
                copied.Score = null;
                copied.IsHidden = false;
                ClampAnnotationToImage(copied, target.Width, target.Height);
                target.Annotations.Add(copied);
            }
            target.RefreshCaption();
            copiedFromPrev = true;
        }

        _currentImage = target;
        _selectedNavImage = target;
        _currentImageDirty = copiedFromPrev;
        _pasteCascadeCount = 0;
        _undoManager.Clear();

        _syncingFolderSelection = true;
        FolderImages.SelectedItem = target;
        if (FolderImages.SelectedItem != null)
            FolderImages.ScrollIntoView(target);
        _syncingFolderSelection = false;

        EmptyState.Visibility = Visibility.Collapsed;
        LoadingOverlay.Visibility = Visibility.Collapsed;
        ErrorOverlay.Visibility = Visibility.Collapsed;
        View.IsHitTestVisible = true;
        TonePanel.IsEnabled = true;

        if (!_isPredicting)
        {
            RunProgress.IsIndeterminate = false;
            RunProgress.Visibility = Visibility.Collapsed;
        }

        View.Annotations = target.Annotations;
        View.SetSelection(Array.Empty<string>());
        RefreshDisplayBitmap(resetView: true);

        if (copiedFromPrev)
            SaveCurrentImageLabelsIfAutoSave();

        RecalculateOverlapWarnings();
        RefreshLabelList();
        UpdateUiState();
        Title = $"LabelDesk — {target.FileName}";

        if (!string.IsNullOrEmpty(statusOverride))
        {
            SetStatus(loaded.IsDownscaled
                ? $"{statusOverride} · Hiển thị thu nhỏ {loaded.DisplayWidth:N0}×{loaded.DisplayHeight:N0} (gốc {loaded.OriginalWidth:N0}×{loaded.OriginalHeight:N0})."
                : statusOverride);
        }
        else if (loaded.IsDownscaled)
        {
            SetStatus($"Đã mở {target.FileName} · Gốc {loaded.OriginalWidth:N0}×{loaded.OriginalHeight:N0} px (hiển thị thu nhỏ {loaded.DisplayWidth:N0}×{loaded.DisplayHeight:N0} px, tọa độ nhãn giữ theo ảnh gốc).");
        }
        else
        {
            SetStatus($"Đã mở {target.FileName} ({loaded.OriginalWidth:N0}×{loaded.OriginalHeight:N0} px).");
        }
    }

    private void ApplyImageLoadFailureToUi(ImageEntry target, Exception ex)
    {
        _isLoadingImage = false;
        _currentDisplayToneMat?.Dispose();
        _currentDisplayToneMat = null;
        _currentDisplayImage = null;
        _currentImage = null;
        _currentImageDirty = false;
        _undoManager.Clear();

        View.Annotations = new List<AnnotationItem>();
        View.SetSelection(Array.Empty<string>());
        View.SetImage(null, 0, 0, resetView: true);
        View.IsHitTestVisible = false;

        EmptyState.Visibility = Visibility.Collapsed;
        LoadingOverlay.Visibility = Visibility.Collapsed;
        TonePanel.IsEnabled = false;
        OverlapBanner.Visibility = Visibility.Collapsed;

        if (!_isPredicting)
        {
            RunProgress.IsIndeterminate = false;
            RunProgress.Visibility = Visibility.Collapsed;
        }

        string friendly = BuildFriendlyImageErrorMessage(target.FilePath, ex);
        ErrorTitleText.Text = $"Không thể mở ảnh: {target.FileName}";
        ErrorDetailText.Text = friendly;
        ErrorOverlay.Visibility = Visibility.Visible;

        RefreshLabelList();
        OnCanvasViewportChanged();
        UpdateUiState();
        Title = $"LabelDesk — {target.FileName} (Lỗi đọc ảnh)";
        SetStatus($"Lỗi đọc ảnh {target.FileName}: {friendly}");
    }

    private static string BuildFriendlyImageErrorMessage(string filePath, Exception ex)
    {
        if (ex is FileNotFoundException || !File.Exists(filePath))
            return $"Không tìm thấy tệp ảnh trên ổ đĩa:\n{filePath}";
        if (ex is UnauthorizedAccessException)
            return "Không có quyền truy cập tệp ảnh (tệp bị khóa quyền đọc).";
        if (ex is IOException && ex is not InvalidDataException)
            return $"Không thể đọc tệp (tệp có thể đang bị chương trình khác khóa): {ex.Message}";
        if (ex is OutOfMemoryException)
            return "Không đủ bộ nhớ để giải mã tệp ảnh này (ví dụ ảnh nén không hỗ trợ streaming hoặc PNG xen kẽ siêu lớn).";
        return ex.Message;
    }

    private void ScheduleNeighborPrefetch(ImageEntry current, LoadedDisplayImage loaded)
    {
        var list = _visibleImages.Count > 0 ? _visibleImages : _images;
        int idx = list.IndexOf(current);
        if (idx < 0 || list.Count <= 1) return;

        bool isHuge = (long)loaded.OriginalWidth * loaded.OriginalHeight > 20_000_000;
        var neighbors = new List<string>(3);
        if (idx + 1 < list.Count) neighbors.Add(list[idx + 1].FilePath);
        if (idx - 1 >= 0) neighbors.Add(list[idx - 1].FilePath);
        if (!isHuge && idx + 2 < list.Count) neighbors.Add(list[idx + 2].FilePath);

        _imageCache.PrefetchInBackground(current.FilePath, neighbors);
    }

    private void RetryLoadImage_Click(object sender, RoutedEventArgs e)
    {
        var target = _selectedNavImage ?? _currentImage;
        if (target != null)
            _ = LoadImageEntryAsync(target, forceReload: true);
    }

    private static void ClampAnnotationToImage(AnnotationItem ann, int w, int h)
    {
        switch (ann.Kind)
        {
            case AnnotationKind.Rect:
                ann.X = Math.Clamp(ann.X, 0, Math.Max(0, w - 4));
                ann.Y = Math.Clamp(ann.Y, 0, Math.Max(0, h - 4));
                ann.Width = Math.Clamp(ann.Width, 3, Math.Max(3, w - ann.X));
                ann.Height = Math.Clamp(ann.Height, 3, Math.Max(3, h - ann.Y));
                break;
            case AnnotationKind.Obb:
                ann.X = Math.Clamp(ann.X, 0, w);
                ann.Y = Math.Clamp(ann.Y, 0, h);
                break;
            case AnnotationKind.Polygon:
            case AnnotationKind.Polyline:
            case AnnotationKind.Point:
                foreach (var p in ann.Points)
                {
                    p.X = Math.Clamp(p.X, 0, w);
                    p.Y = Math.Clamp(p.Y, 0, h);
                }
                break;
        }
    }

    private void ImageFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        RefreshVisibleImages();
        UpdateUiState();
    }

    private void RefreshVisibleImages()
    {
        int mode = ImageFilterCombo?.SelectedIndex ?? 0;
        _syncingFolderSelection = true;
        _visibleImages.Clear();

        foreach (var img in _images)
        {
            bool include = mode switch
            {
                1 => img.AnnotationCount == 0,
                2 => img.AnnotationCount > 0,
                3 => !img.Completed,
                4 => img.Completed,
                _ => true
            };
            if (include)
                _visibleImages.Add(img);
        }

        var navAnchor = _selectedNavImage ?? _currentImage;
        if (navAnchor != null && _visibleImages.Contains(navAnchor))
        {
            FolderImages.SelectedItem = navAnchor;
            FolderImages.ScrollIntoView(navAnchor);
        }
        else
        {
            FolderImages.SelectedItem = null;
        }

        _syncingFolderSelection = false;
    }

    private void FolderImages_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _syncingFolderSelection) return;
        if (FolderImages.SelectedItem is ImageEntry entry && entry != (_selectedNavImage ?? _currentImage))
            _ = LoadImageEntryAsync(entry);
    }

    private void PrevImage_Click(object sender, RoutedEventArgs e)
    {
        var list = _visibleImages.Count > 0 ? _visibleImages : _images;
        var navAnchor = _selectedNavImage ?? _currentImage;
        if (list.Count <= 1 || navAnchor == null) return;
        int idx = list.IndexOf(navAnchor);
        if (idx > 0)
            _ = LoadImageEntryAsync(list[idx - 1]);
        else if (idx < 0 && list.Count > 0)
            _ = LoadImageEntryAsync(list[0]);
    }

    private void NextImage_Click(object sender, RoutedEventArgs e)
    {
        var list = _visibleImages.Count > 0 ? _visibleImages : _images;
        var navAnchor = _selectedNavImage ?? _currentImage;
        if (list.Count <= 1 || navAnchor == null) return;
        int idx = list.IndexOf(navAnchor);
        if (idx >= 0 && idx < list.Count - 1)
            _ = LoadImageEntryAsync(list[idx + 1]);
        else if (idx < 0 && list.Count > 0)
            _ = LoadImageEntryAsync(list[0]);
    }

    private void NextUnlabeled_Click(object sender, RoutedEventArgs e)
    {
        if (_images.Count == 0) return;
        var navAnchor = _selectedNavImage ?? _currentImage;
        int start = navAnchor != null ? _images.IndexOf(navAnchor) : -1;
        for (int offset = 1; offset <= _images.Count; offset++)
        {
            int idx = (start + offset) % _images.Count;
            if (_images[idx].AnnotationCount == 0)
            {
                if (!_visibleImages.Contains(_images[idx]))
                {
                    ImageFilterCombo.SelectedIndex = 0;
                    RefreshVisibleImages();
                }
                _ = LoadImageEntryAsync(
                    _images[idx],
                    loadedStatusOverride: $"Đã nhảy tới ảnh chưa gán nhãn: {_images[idx].FileName} ({idx + 1}/{_images.Count}).");
                return;
            }
        }
        SetStatus("Tất cả ảnh trong danh sách đều đã có nhãn!");
    }

    private void MarkDone_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null) return;
        _currentImage.Completed = !_currentImage.Completed;
        if (_currentImage.Completed)
        {
            foreach (var ann in _currentImage.Annotations)
                ann.Reviewed = true;
            RefreshLabelList();
            View.InvalidateVisual();
        }
        _currentImageDirty = true;
        SaveCurrentImageLabelsIfAutoSave();
        RefreshVisibleImages();
        UpdateUiState();
        SetStatus(_currentImage.Completed
            ? $"Đã đánh dấu hoàn thành ảnh {_currentImage.FileName}."
            : $"Đã bỏ đánh dấu hoàn thành ảnh {_currentImage.FileName}.");
    }

    // =========================================================================
    // CANVAS & LABEL OPERATIONS
    // =========================================================================

    private void OnCanvasViewportChanged()
    {
        if (_currentImage == null)
        {
            ZoomText.Text = "—";
            HScroll.Visibility = Visibility.Hidden;
            VScroll.Visibility = Visibility.Hidden;
            return;
        }

        double pct = View.Zoom * 100.0;
        ZoomText.Text = pct < 1.0
            ? $"{pct:0.00}%"
            : pct < 10.0
                ? $"{pct:0.0}%"
                : $"{pct:0}%";

        var m = View.GetScrollMetrics();
        _syncingScroll = true;

        HScroll.Visibility = m.NeedH ? Visibility.Visible : Visibility.Hidden;
        if (m.NeedH)
        {
            HScroll.Minimum = 0;
            HScroll.Maximum = m.HMax;
            HScroll.ViewportSize = m.HViewport;
            HScroll.Value = m.HVal;
        }

        VScroll.Visibility = m.NeedV ? Visibility.Visible : Visibility.Hidden;
        if (m.NeedV)
        {
            VScroll.Minimum = 0;
            VScroll.Maximum = m.VMax;
            VScroll.ViewportSize = m.VViewport;
            VScroll.Value = m.VVal;
        }

        _syncingScroll = false;
    }

    private void ViewportScroll_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady || _syncingScroll) return;
        View.SetScrollOffsets(HScroll.Value, VScroll.Value);
    }

    private void OnCanvasSelectionChanged(IReadOnlyCollection<string> selectedIds)
    {
        if (_syncingSelection) return;
        _syncingSelection = true;

        var idSet = new HashSet<string>(selectedIds);
        Rows.SelectedItems.Clear();
        AnnotationItem? firstMatched = null;
        foreach (var row in _visibleRows)
        {
            if (idSet.Contains(row.Id))
            {
                Rows.SelectedItems.Add(row);
                firstMatched ??= row;
            }
        }
        Rows.SyncAnchorFromSelection();
        if (firstMatched != null && idSet.Count == 1)
            Rows.ScrollIntoView(firstMatched);

        _syncingSelection = false;
        UpdateSelectionSummary();
    }

    private void OnCanvasAnnotationCreated(AnnotationItem item)
    {
        AddCreatedAnnotations(new[] { item });
    }

    private void OnCanvasAnnotationsCreated(IReadOnlyList<AnnotationItem> items)
    {
        AddCreatedAnnotations(items);
    }

    private void AddCreatedAnnotations(IReadOnlyList<AnnotationItem> items)
    {
        if (_currentImage == null || items.Count == 0) return;

        LabelClass? chosenClass = null;

        // If Lock Class is active and an active class is selected, assign directly without prompting
        if (LockClassInput.IsChecked == true && ActiveClassCombo.SelectedItem is LabelClass lockedCls)
        {
            chosenClass = lockedCls;
        }
        else
        {
            string? suggested = (ActiveClassCombo.SelectedItem as LabelClass)?.Name
                                ?? _recentClasses.FirstOrDefault();

            var dlg = new LabelPickerDialog(
                _classes.ToList(),
                _recentClasses,
                suggested,
                items.Count,
                initialLockChecked: LockClassInput.IsChecked == true)
            {
                Owner = this
            };

            if (dlg.ShowDialog() != true)
            {
                View.InvalidateVisual();
                SetStatus(items.Count == 1
                    ? "Đã hủy đối tượng vừa vẽ (Esc)."
                    : $"Đã hủy {items.Count} Polygon vừa tạo (Esc).");
                return;
            }

            chosenClass = EnsureClassExists(dlg.SelectedClassName);
            if (dlg.LockClassSelected && LockClassInput.IsChecked != true)
            {
                LockClassInput.IsChecked = true;
            }
        }

        ActiveClassCombo.SelectedItem = chosenClass;
        SyncActiveClassToCanvas();
        RecordRecentClass(chosenClass.Name);

        RecordUndoSnapshot();
        var createdIds = new List<string>(items.Count);
        foreach (var item in items)
        {
            item.ClassId = chosenClass.Id;
            item.ClassName = chosenClass.Name;
            item.NotifyVisualChanged();
            _currentImage.Annotations.Add(item);
            createdIds.Add(item.Id);
        }
        _currentImage.RefreshCaption();
        _currentImageDirty = true;

        RecalculateOverlapWarnings();
        RefreshLabelList();
        SelectAnnotationsByIds(createdIds);

        // For OBB, immediately switch to Select so user can rotate via handle if desired
        if (items.Count == 1 && items[0].Kind == AnnotationKind.Obb)
            SelectTool(CanvasTool.Select);

        SaveCurrentImageLabelsIfAutoSave();
        RefreshVisibleImages();
        UpdateUiState();
        SetStatus(items.Count == 1
            ? $"Đã tạo nhãn {items[0].KindName}: {chosenClass.Name}"
            : $"Đã tạo {items.Count} nhãn Polygon: {chosenClass.Name}");
    }

    private void OnCanvasAnnotationEditStarted()
    {
        RecordUndoSnapshot();
    }

    private void OnCanvasAnnotationModified()
    {
        if (_currentImage == null) return;
        _currentImage.RefreshCaption();
        _currentImageDirty = true;
        RecalculateOverlapWarnings();
        RefreshLabelList();
        View.InvalidateVisual();
        SaveCurrentImageLabelsIfAutoSave();
        UpdateUiState();
    }

    private void OnCanvasPredictRegionChanged(RegionBox region)
    {
        _predictConfig.Region = region;
        _predictConfig.UseRegion = true;
        _predictConfig.ShowRegion = true;
        SyncPredictUiFromConfig();
        SelectTool(CanvasTool.Select);
        SetStatus($"Đã đặt vùng predict: {region.Width:0}×{region.Height:0} px tại ({region.X:0}, {region.Y:0}).");
    }

    private void OnCanvasAnnotationDoubleClicked(AnnotationItem item)
    {
        SelectAnnotationsByIds(new[] { item.Id });
        OpenRenameDialogForSelection();
    }

    private void Rows_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _syncingSelection) return;
        _syncingSelection = true;

        var ids = Rows.SelectedItems.Cast<AnnotationItem>().Select(a => a.Id).ToList();
        View.SetSelection(ids);

        _syncingSelection = false;
        UpdateSelectionSummary();
    }

    private void Rows_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Rows.SelectedItems.Count > 0)
            OpenRenameDialogForSelection();
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        RefreshLabelList();
    }

    private void RefreshLabelList()
    {
        _syncingSelection = true;
        var prevSelected = new HashSet<string>(View.SelectedIds);

        _visibleRows.Clear();
        if (_currentImage != null)
        {
            int filterIdx = ReviewFilter.SelectedIndex; // 0=All, 1=Unreviewed, 2=Reviewed
            foreach (var ann in _currentImage.Annotations)
            {
                bool include = filterIdx switch
                {
                    1 => !ann.Reviewed,
                    2 => ann.Reviewed,
                    _ => true
                };
                if (include)
                    _visibleRows.Add(ann);
            }

            Rows.SelectedItems.Clear();
            foreach (var row in _visibleRows)
            {
                if (prevSelected.Contains(row.Id))
                    Rows.SelectedItems.Add(row);
            }
            Rows.SyncAnchorFromSelection();

            int reviewedCount = _currentImage.Annotations.Count(a => a.Reviewed);
            int hiddenCount = _currentImage.Annotations.Count(a => a.IsHidden);
            RowsTitle.Text = hiddenCount > 0
                ? $"NHÃN {reviewedCount}/{_currentImage.Annotations.Count} ({hiddenCount} ẩn)"
                : $"NHÃN {reviewedCount}/{_currentImage.Annotations.Count}";
            ShowAllHiddenButton.Visibility = hiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            RowsTitle.Text = "NHÃN 0/0";
            ShowAllHiddenButton.Visibility = Visibility.Collapsed;
        }

        _syncingSelection = false;
        UpdateSelectionSummary();
    }

    private void SelectAnnotationsByIds(IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids);
        _syncingSelection = true;
        View.SetSelection(set);
        Rows.SelectedItems.Clear();
        foreach (var row in _visibleRows)
        {
            if (set.Contains(row.Id))
                Rows.SelectedItems.Add(row);
        }
        Rows.SyncAnchorFromSelection();
        _syncingSelection = false;
        UpdateSelectionSummary();
    }

    private List<AnnotationItem> GetSelectedAnnotations()
    {
        if (_currentImage == null) return new List<AnnotationItem>();
        var ids = new HashSet<string>(View.SelectedIds);
        return _currentImage.Annotations.Where(a => ids.Contains(a.Id)).ToList();
    }

    private void RecalculateOverlapWarnings()
    {
        if (_currentImage == null)
        {
            OverlapBanner.Visibility = Visibility.Collapsed;
            return;
        }

        int warnCount = GeometryHelper.EvaluateOverlapWarnings(_currentImage.Annotations, 0.80);
        int qualityCount = GeometryHelper.EvaluateQualityIssues(_currentImage.Annotations, out int tinyCount, out int selfCount);

        if (warnCount > 0 || qualityCount > 0)
        {
            var msgs = new List<string>();
            if (warnCount > 0) msgs.Add($"{warnCount} trùng IoU ≥80%");
            if (tinyCount > 0) msgs.Add($"{tinyCount} quá nhỏ");
            if (selfCount > 0) msgs.Add($"{selfCount} polygon tự cắt");
            OverlapBannerText.Text = "⚠ " + string.Join(" · ", msgs);
            OverlapBanner.Visibility = Visibility.Visible;
        }
        else
        {
            OverlapBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        SelectAllLabels(preferFilteredList: true);
    }

    private void SelectAllLabels(bool preferFilteredList)
    {
        if (_currentImage == null || _currentImage.Annotations.Count == 0)
            return;

        bool useFiltered = preferFilteredList && ReviewFilter.SelectedIndex != 0;
        var targetItems = useFiltered ? (IEnumerable<AnnotationItem>)_visibleRows : _currentImage.Annotations;
        var ids = targetItems.Select(r => r.Id).ToList();
        if (ids.Count == 0)
        {
            SetStatus("Không có nhãn nào trong bộ lọc hiện tại.");
            return;
        }

        SelectAnnotationsByIds(ids);
        SetStatus(useFiltered
            ? $"Đã chọn tất cả {ids.Count} nhãn đang hiển thị trong danh sách."
            : $"Đã chọn tất cả {ids.Count} nhãn của ảnh hiện tại.");
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        SelectAnnotationsByIds(Array.Empty<string>());
    }

    private void CopySelectedAnnotations()
    {
        if (_currentImage == null) return;
        var selected = GetSelectedAnnotations();
        if (selected.Count == 0)
        {
            SetStatus("Chưa chọn nhãn để sao chép.");
            return;
        }

        _clipboardAnnotations.Clear();
        foreach (var ann in selected)
            _clipboardAnnotations.Add(ann.Clone(newId: false));
        _clipboardSourceImagePath = _currentImage.FilePath;
        _pasteCascadeCount = 0;

        SetStatus($"Đã sao chép {_clipboardAnnotations.Count} nhãn ({ShortcutService.GetDisplayText(_shortcuts, ShortcutAction.Paste)} để dán).");
    }

    private void PasteClipboardAnnotations()
    {
        if (_currentImage == null) return;
        if (_clipboardAnnotations.Count == 0)
        {
            SetStatus("Bộ nhớ tạm chưa có nhãn nào để dán.");
            return;
        }

        RecordUndoSnapshot();

        bool sameImage = string.Equals(_clipboardSourceImagePath, _currentImage.FilePath, StringComparison.OrdinalIgnoreCase);
        _pasteCascadeCount++;
        double offset = sameImage ? 16.0 * _pasteCascadeCount : 12.0 * _pasteCascadeCount;
        // Wrap offset if user pastes many times in a row so shapes remain well inside image
        if (offset > Math.Min(_currentImage.Width, _currentImage.Height) * 0.4)
            offset = 16.0;

        var newIds = new List<string>(_clipboardAnnotations.Count);
        foreach (var src in _clipboardAnnotations)
        {
            var cls = EnsureClassExists(src.DisplayName, src.ClassId);
            var copy = src.Clone(newId: true);
            copy.ClassId = cls.Id;
            copy.ClassName = cls.Name;
            copy.Source = AnnotationSource.Copied;
            copy.Reviewed = false;
            copy.Score = null;
            copy.IsHidden = false;
            ClampAnnotationToImage(copy, _currentImage.Width, _currentImage.Height);
            copy.Translate(offset, offset, _currentImage.Width, _currentImage.Height);
            _currentImage.Annotations.Add(copy);
            newIds.Add(copy.Id);
        }

        _currentImage.RefreshCaption();
        _currentImageDirty = true;
        RecalculateOverlapWarnings();
        RefreshLabelList();
        SelectAnnotationsByIds(newIds);
        SelectTool(CanvasTool.Select);
        View.InvalidateVisual();
        SaveCurrentImageLabelsIfAutoSave();
        RefreshVisibleImages();
        UpdateUiState();
        SetStatus($"Đã dán {newIds.Count} nhãn.");
    }

    private void ToggleItemVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null || sender is not Button btn || btn.Tag is not AnnotationItem item)
            return;

        item.IsHidden = !item.IsHidden;
        if (item.IsHidden && View.SelectedIds.Contains(item.Id))
        {
            var remaining = View.SelectedIds.Where(id => id != item.Id).ToList();
            SelectAnnotationsByIds(remaining);
        }
        RefreshLabelList();
        View.InvalidateVisual();
        SetStatus(item.IsHidden
            ? $"Đã ẩn nhãn \"{item.DisplayName}\"."
            : $"Đã hiện lại nhãn \"{item.DisplayName}\".");
        e.Handled = true;
    }

    private void ToggleSelectedVisibility()
    {
        if (_currentImage == null) return;
        var selected = GetSelectedAnnotations();
        if (selected.Count == 0)
        {
            // If nothing selected and some items are hidden, reveal all!
            if (_currentImage.Annotations.Any(a => a.IsHidden))
                ShowAllHidden_Click(this, new RoutedEventArgs());
            return;
        }

        bool hide = selected.Any(a => !a.IsHidden);
        foreach (var ann in selected)
            ann.IsHidden = hide;

        RefreshLabelList();
        View.InvalidateVisual();
        SetStatus(hide
            ? $"Đã ẩn {selected.Count} nhãn đang chọn."
            : $"Đã hiện lại {selected.Count} nhãn.");
    }

    private void ShowAllHidden_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null) return;
        int count = 0;
        foreach (var ann in _currentImage.Annotations)
        {
            if (ann.IsHidden)
            {
                ann.IsHidden = false;
                count++;
            }
        }
        RefreshLabelList();
        View.InvalidateVisual();
        if (count > 0)
            SetStatus($"Đã hiện lại {count} nhãn đang ẩn.");
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null) return;
        var selected = GetSelectedAnnotations();
        if (selected.Count == 0) return;

        RecordUndoSnapshot();
        var newIds = new List<string>();
        foreach (var item in selected)
        {
            var copy = item.Clone(newId: true);
            copy.Source = AnnotationSource.Copied;
            copy.Reviewed = false;
            copy.IsHidden = false;
            copy.Translate(16, 16, _currentImage.Width, _currentImage.Height);
            _currentImage.Annotations.Add(copy);
            newIds.Add(copy.Id);
        }

        _currentImage.RefreshCaption();
        _currentImageDirty = true;
        RecalculateOverlapWarnings();
        RefreshLabelList();
        SelectAnnotationsByIds(newIds);
        View.InvalidateVisual();
        SaveCurrentImageLabelsIfAutoSave();
        UpdateUiState();
        SetStatus($"Đã nhân bản {newIds.Count} nhãn.");
    }

    private void EditLabel_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedAnnotations();
        if (selected.Count == 0) return;
        SelectTool(CanvasTool.Select);
        View.ZoomToAnnotation(selected[0]);
        SetStatus("Chế độ sửa hình: kéo handle để đổi kích thước / xoay OBB / chỉnh đỉnh.");
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        OpenRenameDialogForSelection();
    }

    private void OpenRenameDialogForSelection()
    {
        if (_currentImage == null) return;
        var selected = GetSelectedAnnotations();
        if (selected.Count == 0) return;

        double? obbAngle = selected.Count == 1 && selected[0].Kind == AnnotationKind.Obb
            ? selected[0].AngleDeg
            : null;

        var dlg = new RenameLabelDialog(_classes.ToList(), selected[0].DisplayName, obbAngle)
        {
            Owner = this
        };

        if (dlg.ShowDialog() != true) return;

        RecordUndoSnapshot();
        var cls = EnsureClassExists(dlg.SelectedClassName);

        foreach (var item in selected)
        {
            item.ClassId = cls.Id;
            item.ClassName = cls.Name;
            if (dlg.EditedAngleDeg.HasValue && item.Kind == AnnotationKind.Obb)
                item.AngleDeg = GeometryHelper.NormalizeAngle(dlg.EditedAngleDeg.Value);
            item.NotifyVisualChanged();
        }

        _currentImageDirty = true;
        RecordRecentClass(cls.Name);
        RefreshLabelList();
        View.InvalidateVisual();
        SaveCurrentImageLabelsIfAutoSave();
        SetStatus($"Đã đổi nhãn cho {selected.Count} đối tượng thành \"{cls.Name}\".");
    }

    private void Review_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null) return;
        var selected = GetSelectedAnnotations();
        if (selected.Count == 0) return;

        RecordUndoSnapshot();
        bool markReviewed = selected.Any(a => !a.Reviewed);
        foreach (var item in selected)
            item.Reviewed = markReviewed;

        _currentImageDirty = true;
        RefreshLabelList();
        View.InvalidateVisual();
        SaveCurrentImageLabelsIfAutoSave();
        SetStatus(markReviewed
            ? $"Đã duyệt {selected.Count} nhãn."
            : $"Đã bỏ duyệt {selected.Count} nhãn.");
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null) return;
        var selected = GetSelectedAnnotations();
        if (selected.Count == 0) return;

        if (selected.Count > 1)
        {
            string scopeText = selected.Count == _currentImage.Annotations.Count
                ? $"tất cả {selected.Count} nhãn của ảnh \"{_currentImage.FileName}\""
                : $"{selected.Count} nhãn đang chọn";

            var classBreakdown = selected
                .GroupBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            string preview = string.Join(", ", classBreakdown.Take(4).Select(g => $"{g.Key} ({g.Count()})"));
            if (classBreakdown.Count > 4)
                preview += $", ... (+{classBreakdown.Count - 4} lớp khác)";

            string undoKey = ShortcutService.GetDisplayText(_shortcuts, ShortcutAction.Undo);
            var confirm = MessageBox.Show(
                this,
                $"Bạn có chắc chắn muốn xóa {scopeText}?\n\nNhãn sẽ xóa: {preview}\n\n• Thao tác này có thể hoàn tác bằng {undoKey}.",
                "Xác nhận xóa nhiều nhãn",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes)
                return;
        }

        RecordUndoSnapshot();
        var toRemove = new HashSet<string>(selected.Select(a => a.Id));
        _currentImage.Annotations.RemoveAll(a => toRemove.Contains(a.Id));
        _currentImage.RefreshCaption();
        _currentImageDirty = true;

        RecalculateOverlapWarnings();
        SelectAnnotationsByIds(Array.Empty<string>());
        RefreshLabelList();
        RefreshVisibleImages();
        View.InvalidateVisual();
        SaveCurrentImageLabelsIfAutoSave();
        UpdateUiState();
        SetStatus(toRemove.Count == 1
            ? $"Đã xóa 1 nhãn ({selected[0].DisplayName})."
            : $"Đã xóa {toRemove.Count} nhãn.");
    }

    // =========================================================================
    // UNDO / REDO
    // =========================================================================

    private void RecordUndoSnapshot()
    {
        if (_currentImage == null) return;
        _undoManager.Record(_currentImage.Annotations, View.SelectedIds);
        UpdateUiState();
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null || !_undoManager.CanUndo) return;
        var snap = _undoManager.Undo(_currentImage.Annotations, View.SelectedIds);
        if (snap == null) return;
        RestoreUndoSnapshot(snap);
        SetStatus("Đã hoàn tác.");
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null || !_undoManager.CanRedo) return;
        var snap = _undoManager.Redo(_currentImage.Annotations, View.SelectedIds);
        if (snap == null) return;
        RestoreUndoSnapshot(snap);
        SetStatus("Đã làm lại.");
    }

    private void RestoreUndoSnapshot(UndoSnapshot snap)
    {
        if (_currentImage == null) return;
        _currentImage.Annotations.Clear();
        _currentImage.Annotations.AddRange(snap.Annotations);
        _currentImage.RefreshCaption();
        _currentImageDirty = true;

        RecalculateOverlapWarnings();
        RefreshLabelList();
        RefreshVisibleImages();
        SelectAnnotationsByIds(snap.SelectedIds);
        View.InvalidateVisual();
        SaveCurrentImageLabelsIfAutoSave();
        UpdateUiState();
    }

    // =========================================================================
    // TOOLS & VIEWPORT COMMANDS
    // =========================================================================

    private void Tool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<CanvasTool>(tag, out var tool))
            SelectTool(tool);
    }

    private void SelectTool(CanvasTool tool)
    {
        bool hadMaskBeforeSwitch = View.HasBrushMask;
        View.ActiveTool = tool;
        bool committedOnSwitch = hadMaskBeforeSwitch && !View.HasBrushMask;
        string tagStr = tool.ToString();

        foreach (var child in ToolRail.Children)
        {
            if (child is Button b && b.Tag is string t)
                Selector.SetIsSelected(b, string.Equals(t, tagStr, StringComparison.OrdinalIgnoreCase));
        }

        ToolText.Text = tool switch
        {
            CanvasTool.Select => "Chọn & sửa · Bấm cạnh thêm đỉnh · Kéo đỉnh để chỉnh · Chuột phải / Delete xóa đỉnh",
            CanvasTool.Pan => "Di chuyển ảnh · Kéo chuột trái hoặc giữ Space",
            CanvasTool.Rect => "Vẽ Box · Kéo để tạo hộp chữ nhật (+ Shift hình vuông)",
            CanvasTool.Obb => "Vẽ Box xoay (OBB) · Kéo tạo hộp rồi kéo tay cầm tròn để xoay",
            CanvasTool.Polygon => "Vẽ Polygon · Click thêm đỉnh, bấm điểm đầu / Enter kết thúc, Esc hủy",
            CanvasTool.Brush => "Cọ vẽ (Polygon) · Tô nhiều nét, chuyển E để tẩy, Enter / double-click chốt, Esc hủy",
            CanvasTool.Pen => "Bút vẽ tự do (Polygon) · Kéo vẽ viền kín, thả chuột tự trích polygon",
            CanvasTool.Eraser => "Tẩy · Tẩy vùng cọ đang vẽ hoặc tẩy cắt trực tiếp nhãn Polygon có sẵn",
            CanvasTool.Point => "Đánh dấu Điểm · Click lên ảnh để tạo điểm",
            CanvasTool.Line => "Vẽ Đường (Polyline) · Click thêm đỉnh, Enter / double-click kết thúc",
            CanvasTool.Region => "Vẽ Vùng Predict (ROI) · Kéo vùng cần suy luận trên ảnh",
            _ => string.Empty
        };

        UpdateBrushOptionsBar();

        if (!committedOnSwitch)
        {
            switch (tool)
            {
                case CanvasTool.Brush:
                    SetStatus("Cọ vẽ (B): Kéo tô vùng (tích lũy nhiều nét) · Nhấn E để tẩy trước khi chốt · Enter / Double-click / \"Chốt polygon\" để tạo Polygon · Esc để hủy · [ / ] đổi cỡ.");
                    break;
                case CanvasTool.Pen:
                    SetStatus("Bút tự do (N): Kéo vẽ đường viền kín theo chuột, thả chuột để tự động trích Polygon · Esc để hủy nét đang vẽ.");
                    break;
                case CanvasTool.Eraser:
                    SetStatus(View.HasBrushMask
                        ? "Tẩy (E): Kéo để tẩy vùng tô cọ hiện tại · Nhấn B tô tiếp, Enter / \"Chốt polygon\" để chốt, Esc để hủy · [ / ] đổi cỡ."
                        : "Tẩy (E): Kéo qua nhãn Polygon có sẵn để tẩy cắt (chỉ áp dụng cho Polygon) · [ / ] đổi cỡ.");
                    break;
            }
        }
    }

    private void UpdateBrushOptionsBar()
    {
        if (!_isReady) return;

        var tool = View.ActiveTool;
        bool hasMask = View.HasBrushMask;
        bool showBar = tool is CanvasTool.Brush or CanvasTool.Pen or CanvasTool.Eraser || hasMask;
        BrushOptionsBar.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;
        if (!showBar) return;

        bool showSize = tool is CanvasTool.Brush or CanvasTool.Eraser;
        BrushSizeControls.Visibility = showSize ? Visibility.Visible : Visibility.Collapsed;
        BrushSizeLabel.Text = tool == CanvasTool.Eraser ? "CỠ TẨY" : "CỠ CỌ";

        bool showMaskActions = tool == CanvasTool.Brush || hasMask;
        BrushMaskActions.Visibility = showMaskActions ? Visibility.Visible : Visibility.Collapsed;
        CommitMaskButton.IsEnabled = hasMask;
        CancelMaskButton.IsEnabled = hasMask;

        ToolOptionsHint.Text = tool switch
        {
            CanvasTool.Brush => hasMask
                ? "Enter / Double-click hoặc \"Chốt polygon\" để chốt · E để tẩy · Esc hủy · [ / ] đổi cỡ"
                : "Kéo tô nhiều nét trên ảnh · E để tẩy trước khi chốt · [ / ] đổi cỡ cọ",
            CanvasTool.Eraser => hasMask
                ? "Đang tẩy trên vùng tô cọ · B tô tiếp · Enter chốt polygon · Esc hủy · [ / ] đổi cỡ"
                : "Kéo qua nhãn Polygon có sẵn để tẩy cắt (chỉ tác dụng lên Polygon) · [ / ] đổi cỡ",
            CanvasTool.Pen => "Kéo vẽ đường viền tự do · Thả chuột tự khép kín và trích xuất Polygon (tự xử lý nét tự cắt)",
            _ => hasMask
                ? "Đang có vùng tô cọ chưa chốt · Enter để chốt polygon · Esc hủy"
                : string.Empty
        };
    }

    private void OnCanvasBrushMaskStateChanged(bool hasMask)
    {
        UpdateBrushOptionsBar();
    }

    private void BrushSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        double sz = Math.Round(BrushSizeSlider.Value);
        View.BrushSize = sz;
        BrushSizeText.Text = $"{sz:0} px";
        SaveSettings();
    }

    private void AdjustBrushSize(int direction)
    {
        double cur = BrushSizeSlider.Value;
        double step = cur switch
        {
            <= 10 => 1,
            <= 30 => 2,
            <= 80 => 4,
            _ => 8
        };
        if (direction < 0 && cur is > 10 and <= 12) step = 1;
        double next = Math.Clamp(Math.Round(cur + direction * step), BrushSizeSlider.Minimum, BrushSizeSlider.Maximum);
        BrushSizeSlider.Value = next;
        View.BrushSize = next;
        BrushSizeText.Text = $"{next:0} px";

        string kind = View.ActiveTool == CanvasTool.Eraser ? "tẩy" : "cọ";
        SetStatus($"Kích thước {kind}: {next:0} px");
    }

    private void CommitMask_Click(object sender, RoutedEventArgs e)
    {
        if (View.HasBrushMask)
            View.CommitBrushMask();
    }

    private void CancelMask_Click(object sender, RoutedEventArgs e)
    {
        if (View.HasBrushMask)
        {
            View.CancelBrushMask();
            SetStatus("Đã hủy vùng tô cọ.");
        }
    }

    private void SnapEdges_Click(object sender, RoutedEventArgs e)
    {
        View.SnapToEdges = SnapEdgesInput.IsChecked == true;
        SaveSettings();
    }

    private void ShowLabels_Click(object sender, RoutedEventArgs e)
    {
        View.ShowLabels = ShowLabelsInput.IsChecked == true;
        SaveSettings();
    }

    private void ZoomLabel_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedAnnotations();
        if (selected.Count > 0)
            View.ZoomToAnnotation(selected[0]);
        else if (_currentImage?.Annotations.Count > 0)
            View.ZoomToAnnotation(_currentImage.Annotations[0]);
    }

    private void Fit_Click(object sender, RoutedEventArgs e) => View.FitToView();
    private void ActualPixels_Click(object sender, RoutedEventArgs e) => View.ActualPixels();

    private void Shortcuts_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ShortcutsDialog(_shortcuts) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ResultShortcuts != null)
        {
            _shortcuts = dlg.ResultShortcuts;
            SaveSettings();
            RefreshShortcutTooltips();
            SetStatus($"Đã lưu cài đặt phím tắt vào {AppSettingsService.SettingsFilePath}");
        }
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AboutDialog { Owner = this };
        dlg.ShowDialog();
    }

    private void Stats_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ProjectStatsDialog(_images.ToList(), _classes.ToList()) { Owner = this };
        dlg.ShowDialog();
    }

    // =========================================================================
    // CLASS MANAGEMENT
    // =========================================================================

    private void ActiveClass_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        SyncActiveClassToCanvas();
    }

    private void SyncActiveClassToCanvas()
    {
        if (ActiveClassCombo.SelectedItem is LabelClass cls)
        {
            View.ActiveClassId = cls.Id;
            View.ActiveClassName = cls.Name;
        }
        else
        {
            View.ActiveClassId = 0;
            View.ActiveClassName = string.Empty;
        }
    }

    private void ManageClasses_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ClassManagerDialog(
            _classes,
            AllocateNextClassId,
            onRenamed: (id, newName) =>
            {
                foreach (var img in _images)
                {
                    foreach (var ann in img.Annotations.Where(a => a.ClassId == id))
                    {
                        ann.ClassName = newName;
                        ann.NotifyVisualChanged();
                    }
                }
                _currentImageDirty = true;
            },
            onDeleted: _ => { _currentImageDirty = true; })
        {
            Owner = this
        };

        dlg.ShowDialog();
        PaletteService.SyncClasses(_classes);
        if (ActiveClassCombo.SelectedItem == null && _classes.Count > 0)
            ActiveClassCombo.SelectedIndex = 0;
        SyncActiveClassToCanvas();
        RefreshLabelList();
        View.InvalidateVisual();
    }

    private int AllocateNextClassId()
    {
        while (_classes.Any(c => c.Id == _nextClassId))
            _nextClassId++;
        return _nextClassId++;
    }

    private LabelClass EnsureClassExists(string name, int? preferredId = null)
    {
        string clean = name.Trim();
        if (string.IsNullOrEmpty(clean))
            clean = $"class_{preferredId ?? _nextClassId}";

        var existing = _classes.FirstOrDefault(c => string.Equals(c.Name, clean, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;

        int id = preferredId.HasValue && _classes.All(c => c.Id != preferredId.Value)
            ? preferredId.Value
            : AllocateNextClassId();

        if (id >= _nextClassId) _nextClassId = id + 1;

        var cls = new LabelClass
        {
            Id = id,
            Name = clean,
            ColorHex = PaletteService.GetDefaultHex(id)
        };
        _classes.Add(cls);
        PaletteService.SetClassColor(cls.Id, cls.ColorHex);
        return cls;
    }

    // =========================================================================
    // ONNX MODEL IMPORT & PREDICT / TILE / REGION / BATCH
    // =========================================================================

    private void ImportModel_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Chọn file model ONNX",
            Filter = "ONNX Model (*.onnx)|*.onnx|Tất cả tệp|*.*"
        };

        if (dlg.ShowDialog(this) != true)
            return;

        int? sizeOverride = ParseInputSizeText(SizeInput.Text);
        _predictConfig.InputSizeOverride = sizeOverride;

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            var info = _onnxService.LoadModel(dlg.FileName, sizeOverride);

            // Sync model classes into project roster
            if (info.ClassNames.Count > 0)
            {
                // If only default placeholder "object" exists with no annotations yet, replace cleanly
                bool canReplaceDefault = _classes.Count == 1 &&
                                         _classes[0].Name == "object" &&
                                         _images.All(i => i.Annotations.Count == 0);
                if (canReplaceDefault)
                {
                    _classes.Clear();
                    _nextClassId = 0;
                }

                foreach (var kv in info.ClassNames.OrderBy(k => k.Key))
                    EnsureClassExists(kv.Value, kv.Key);

                if (ActiveClassCombo.SelectedItem == null && _classes.Count > 0)
                    ActiveClassCombo.SelectedIndex = 0;
                SyncActiveClassToCanvas();
            }

            ModelText.Text = info.Summary;
            ModelText.Foreground = (System.Windows.Media.Brush)FindResource("TextMain");
            SyncPredictUiFromConfig();
            UpdateUiState();
            SetStatus($"Đã nạp model {info.Summary}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Không thể nạp model ONNX:\n{ex.Message}",
                "Lỗi nạp model",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private static int? ParseInputSizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string trimmed = text.Trim();
        if (string.Equals(trimmed, "Auto", StringComparison.OrdinalIgnoreCase))
            return null;
        if (int.TryParse(trimmed, out int sz) && sz >= 64 && sz <= 4096)
            return sz;
        return null;
    }

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        _predictConfig.UseTile = TileInput.IsChecked == true;
        SyncPredictUiFromConfig();
        SetStatus(_predictConfig.UseTile
            ? $"Đã bật chia ô ({_predictConfig.TileSize}px, chồng lấn {_predictConfig.TileOverlap:P0})."
            : "Đã tắt chia ô.");
    }

    private void Region_Click(object sender, RoutedEventArgs e)
    {
        bool show = RegionInput.IsChecked == true;
        _predictConfig.ShowRegion = show;
        _predictConfig.UseRegion = show && _predictConfig.Region != null && _predictConfig.Region.IsValid;
        View.ShowPredictRegion = show;
        View.PredictRegion = _predictConfig.Region;
    }

    private void PredictSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PredictSettingsDialog(_predictConfig, _onnxService.ModelInfo, _images.Count > 1)
        {
            Owner = this
        };

        if (dlg.ShowDialog() != true) return;

        _predictConfig = dlg.ResultConfig;
        SyncPredictUiFromConfig();

        if (dlg.RequestDrawRegion)
        {
            SelectTool(CanvasTool.Region);
            SetStatus("Kéo chuột trên ảnh để vẽ vùng predict (ROI).");
        }
        else if (dlg.RequestBatchPredict)
        {
            _ = RunBatchPredictAsync();
        }
        else
        {
            SetStatus($"Đã lưu cấu hình predict (Conf={_predictConfig.ConfidenceThreshold:0.00}, IoU={_predictConfig.IouThreshold:0.00}).");
        }
    }

    private void SyncPredictUiFromConfig()
    {
        TileInput.IsChecked = _predictConfig.UseTile;
        RegionInput.IsChecked = _predictConfig.ShowRegion;
        View.ShowTileGrid = _predictConfig.UseTile;
        View.TileSize = _predictConfig.TileSize;
        View.TileOverlap = _predictConfig.TileOverlap;
        View.ShowPredictRegion = _predictConfig.ShowRegion;
        View.PredictRegion = _predictConfig.Region;
    }

    private async void Predict_Click(object sender, RoutedEventArgs e)
    {
        if (!_onnxService.IsLoaded || _currentImage == null || _currentDisplayImage == null || _isPredicting || _isLoadingImage)
            return;

        var targetImage = _currentImage;
        _isPredicting = true;
        _predictCts = new CancellationTokenSource();
        var ct = _predictCts.Token;

        UpdateUiState();
        RunProgress.IsIndeterminate = true;
        RunProgress.Visibility = Visibility.Visible;
        SetStatus(_predictConfig.UseTile
            ? "Đang suy luận ONNX (chế độ chia ô)..."
            : _predictConfig.UseRegion && _predictConfig.Region?.IsValid == true
                ? "Đang suy luận ONNX trong vùng chọn..."
                : "Đang suy luận ONNX...");

        try
        {
            var configSnap = _predictConfig.Clone();
            var detections = await _onnxService.PredictImageFileAsync(targetImage.FilePath, configSnap, ct);

            ApplyDetectionsToImage(targetImage, detections, configSnap.AppendPredictions, recordUndo: targetImage == _currentImage);
            SetStatus($"Suy luận hoàn tất: phát hiện {detections.Count} đối tượng.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Đã hủy suy luận.");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Lỗi khi suy luận ONNX:\n{ex.Message}", "Lỗi Predict", MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus("Suy luận thất bại.");
        }
        finally
        {
            _isPredicting = false;
            _predictCts?.Dispose();
            _predictCts = null;
            RunProgress.IsIndeterminate = false;
            RunProgress.Visibility = Visibility.Collapsed;
            UpdateUiState();
        }
    }

    private async void BatchPredict_Click(object sender, RoutedEventArgs e)
    {
        await RunBatchPredictAsync();
    }

    private async Task RunBatchPredictAsync()
    {
        if (!_onnxService.IsLoaded || _images.Count == 0 || _isPredicting)
            return;

        var confirm = MessageBox.Show(
            $"Chạy suy luận ONNX tự động cho tất cả {_images.Count} ảnh trong danh sách?\n" +
            $"Ngưỡng Confidence: {_predictConfig.ConfidenceThreshold:0.00} · IoU NMS: {_predictConfig.IouThreshold:0.00}\n" +
            $"Chia ô: {(_predictConfig.UseTile ? "Bật" : "Tắt")}",
            "Batch Predict thư mục",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        _isPredicting = true;
        _predictCts = new CancellationTokenSource();
        var ct = _predictCts.Token;

        UpdateUiState();
        RunProgress.IsIndeterminate = false;
        RunProgress.Minimum = 0;
        RunProgress.Maximum = _images.Count;
        RunProgress.Value = 0;
        RunProgress.Visibility = Visibility.Visible;

        int totalDetections = 0;
        int processed = 0;
        var configSnap = _predictConfig.Clone();
        bool autoSave = AutoSaveInput.IsChecked == true;

        try
        {
            for (int i = 0; i < _images.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = _images[i];
                SetStatus($"Batch predict [{i + 1}/{_images.Count}]: {entry.FileName}...");

                if (!File.Exists(entry.FilePath)) continue;

                var dets = await _onnxService.PredictImageFileAsync(entry.FilePath, configSnap, ct);
                ApplyDetectionsToImage(entry, dets, configSnap.AppendPredictions, recordUndo: entry == _currentImage);

                if (autoSave)
                {
                    try { LabelFileService.SaveImageLabels(entry, _images, _classes, _exportMode); }
                    catch { /* ignore individual label file write error */ }
                }

                totalDetections += dets.Count;
                processed++;
                RunProgress.Value = processed;
            }

            SetStatus($"Batch predict hoàn tất: {processed}/{_images.Count} ảnh, tổng {totalDetections} nhãn mới.");
        }
        catch (OperationCanceledException)
        {
            SetStatus($"Đã hủy batch predict sau {processed}/{_images.Count} ảnh ({totalDetections} nhãn).");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Lỗi trong quá trình batch predict:\n{ex.Message}", "Lỗi Batch Predict", MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus($"Batch predict dừng do lỗi sau {processed} ảnh.");
        }
        finally
        {
            _isPredicting = false;
            _predictCts?.Dispose();
            _predictCts = null;
            RunProgress.Visibility = Visibility.Collapsed;
            UpdateUiState();
        }
    }

    private void ApplyDetectionsToImage(ImageEntry entry, List<DetectionResult> detections, bool append, bool recordUndo)
    {
        if (recordUndo && entry == _currentImage)
            RecordUndoSnapshot();

        if (!append)
            entry.Annotations.RemoveAll(a => a.Source == AnnotationSource.Predicted);

        foreach (var det in detections)
        {
            var cls = EnsureClassExists(det.ClassName, det.ClassId);
            entry.Annotations.Add(new AnnotationItem
            {
                ClassId = cls.Id,
                ClassName = cls.Name,
                Kind = AnnotationKind.Rect,
                Source = AnnotationSource.Predicted,
                X = det.X,
                Y = det.Y,
                Width = det.Width,
                Height = det.Height,
                Score = det.Score,
                Reviewed = false
            });
        }

        entry.RefreshCaption();
        if (entry == _currentImage)
            _currentImageDirty = true;

        if (entry == _currentImage)
        {
            RecalculateOverlapWarnings();
            RefreshLabelList();
            RefreshVisibleImages();
            View.InvalidateVisual();
            SaveCurrentImageLabelsIfAutoSave();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _predictCts?.Cancel();
        SetStatus("Đang hủy tác vụ suy luận...");
    }

    // =========================================================================
    // IMAGE TONE (BRIGHTNESS / CONTRAST / GAMMA)
    // =========================================================================

    private void Tone_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        SyncToneConfigFromSliders();
        RefreshDisplayBitmap();
    }

    private void ToneToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        SyncToneConfigFromSliders();
        RefreshDisplayBitmap();
    }

    private void ResetTone_Click(object sender, RoutedEventArgs e)
    {
        _isReady = false;
        BrightnessInput.Value = 0;
        ContrastInput.Value = 100;
        GammaInput.Value = 1.0;
        UseToneInput.IsChecked = true;
        SyncToneConfigFromSliders();
        _isReady = true;
        RefreshDisplayBitmap();
        SetStatus("Đã đặt lại hiển thị ảnh về mặc định.");
    }

    private void SyncToneConfigFromSliders()
    {
        _toneConfig.Brightness = BrightnessInput.Value;
        _toneConfig.Contrast = ContrastInput.Value;
        _toneConfig.Gamma = GammaInput.Value;
        _toneConfig.Enabled = UseToneInput.IsChecked == true;
    }

    private void RefreshDisplayBitmap(bool resetView = false)
    {
        if (_currentDisplayImage == null) return;
        try
        {
            BitmapSource displayBmp;
            if (_toneConfig.IsNeutral)
            {
                displayBmp = _currentDisplayImage.Bitmap;
            }
            else
            {
                _currentDisplayToneMat ??= ImageProcessingService.BitmapSourceToBgrMat(_currentDisplayImage.Bitmap);
                displayBmp = ImageProcessingService.RenderDisplayBitmap(_currentDisplayToneMat, _toneConfig);
            }

            if (resetView)
                View.SetImage(displayBmp, _currentDisplayImage.OriginalWidth, _currentDisplayImage.OriginalHeight, resetView: true);
            else
                View.UpdateDisplayBitmap(displayBmp);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi cập nhật hiển thị ảnh: {ex.Message}");
        }
    }

    // =========================================================================
    // EXPORT MODE & SINGLE EXPORT ACTION
    // =========================================================================

    private void ExportMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        if (sender is not RadioButton rb || rb.Tag is not string tag) return;
        if (!Enum.TryParse<ExportMode>(tag, ignoreCase: true, out var newMode)) return;
        if (newMode == _exportMode) return;

        // Flush unsaved changes in previous mode before switching
        FlushBeforeLeavingCurrentImage();

        _exportMode = newMode;
        SaveSettings();
        UpdateExportModeUi();

        // If images are loaded and currently have zero annotations in memory, try loading labels in the newly selected mode
        if (_images.Count > 0 && _images.All(i => i.Annotations.Count == 0))
        {
            var cocoCache = new Dictionary<string, JsonDocument?>(StringComparer.OrdinalIgnoreCase);
            int loaded = 0;
            try
            {
                foreach (var img in _images)
                {
                    if (LabelFileService.LoadImageLabels(img, _exportMode, (n, id) => EnsureClassExists(n, id), _classes, cocoCache))
                        loaded++;
                }
            }
            finally
            {
                foreach (var d in cocoCache.Values) d?.Dispose();
            }

            if (loaded > 0)
            {
                if (ActiveClassCombo.SelectedItem == null && _classes.Count > 0)
                    ActiveClassCombo.SelectedIndex = 0;
                SyncActiveClassToCanvas();
                if (_currentImage != null)
                {
                    View.Annotations = _currentImage.Annotations;
                    RecalculateOverlapWarnings();
                    RefreshLabelList();
                    View.InvalidateVisual();
                }
                RefreshVisibleImages();
                UpdateUiState();
                SetStatus($"Mode xuất: {LabelFileService.GetModeDisplayName(_exportMode)} (đã nạp sẵn nhãn {loaded} ảnh).");
                return;
            }
        }

        string sidecarNote = _exportMode switch
        {
            ExportMode.Labelme => "<tên ảnh>.json cạnh ảnh",
            ExportMode.Yolo => "<tên ảnh>.txt + classes.txt cạnh ảnh",
            ExportMode.Coco => "annotations_coco.json cạnh thư mục ảnh",
            _ => string.Empty
        };
        SetStatus($"Đã chọn mode xuất: {LabelFileService.GetModeDisplayName(_exportMode)} (tự lưu & Ctrl+S ghi {sidecarNote}).");
    }

    private void UpdateExportModeUi()
    {
        string modeName = LabelFileService.GetModeDisplayName(_exportMode);
        string sidecarPattern = _exportMode switch
        {
            ExportMode.Labelme => "<tên ảnh>.json cạnh ảnh",
            ExportMode.Yolo => "<tên ảnh>.txt (+ classes.txt) cạnh ảnh",
            ExportMode.Coco => "annotations_coco.json cạnh thư mục ảnh",
            _ => string.Empty
        };

        ExportButton.ToolTip = $"Xuất toàn bộ nhãn theo mode đang chọn ({modeName})";
        AutoSaveInput.ToolTip = $"Tự động lưu file nhãn theo mode {modeName} ({sidecarPattern}) khi sửa hoặc chuyển ảnh";
        DeleteLabelFileButton.ToolTip =
            $"Xóa file nhãn của ảnh hiện tại theo mode {modeName} ({sidecarPattern}) và xóa toàn bộ nhãn trên ảnh. Không xóa file ảnh. Lưu ý: Undo không khôi phục file đã xóa trên ổ đĩa.";
        SaveLabelsButton.ToolTip =
            $"Lưu file nhãn ảnh hiện tại theo mode {modeName} ({sidecarPattern}) ({ShortcutService.GetDisplayText(_shortcuts, ShortcutAction.SaveLabels)})";
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_images.Count == 0)
        {
            MessageBox.Show("Chưa có ảnh nào để xuất nhãn.", "LabelDesk", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (View.HasBrushMask)
            View.CommitBrushMask();
        bool reviewedOnly = ReviewedOnlyInput.IsChecked == true;

        try
        {
            ExportSummary summary;

            if (_exportMode == ExportMode.Coco)
            {
                var dlg = new SaveFileDialog
                {
                    Title = "Xuất COCO JSON",
                    Filter = "COCO JSON (*.json)|*.json",
                    FileName = "annotations_coco.json",
                    InitialDirectory = _currentFolderPath ?? string.Empty
                };
                if (dlg.ShowDialog(this) != true) return;

                summary = ExportService.ExportCoco(dlg.FileName, _images.ToList(), _classes.ToList(), reviewedOnly);
                SetStatus($"Đã xuất COCO JSON ({summary.ImagesExported} ảnh, {summary.AnnotationsExported} nhãn).");
            }
            else
            {
                var dlg = new OpenFolderDialog
                {
                    Title = _exportMode == ExportMode.Yolo ? "Chọn thư mục xuất YOLO TXT" : "Chọn thư mục xuất Labelme JSON"
                };
                if (!string.IsNullOrEmpty(_currentFolderPath) && Directory.Exists(_currentFolderPath))
                    dlg.InitialDirectory = _currentFolderPath;
                if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;

                if (_exportMode == ExportMode.Yolo)
                {
                    summary = ExportService.ExportYolo(dlg.FolderName, _images.ToList(), _classes.ToList(), reviewedOnly);
                    SetStatus($"Đã xuất YOLO TXT ({summary.ImagesExported} ảnh, {summary.AnnotationsExported} nhãn + classes.txt + data.yaml).");
                }
                else
                {
                    summary = ExportService.ExportLabelme(dlg.FolderName, _images.ToList(), reviewedOnly);
                    SetStatus($"Đã xuất Labelme JSON ({summary.ImagesExported} ảnh, {summary.AnnotationsExported} nhãn).");
                }
            }

            string extra = summary.FallbackBboxCount > 0
                ? $"\n(Ghi chú: {summary.FallbackBboxCount} nhãn Polygon/Đường/Điểm được quy đổi sang bbox bao — xem README.txt.)"
                : string.Empty;

            MessageBox.Show(
                $"Xuất ({LabelFileService.GetModeDisplayName(_exportMode)}) thành công!\n\nSố ảnh: {summary.ImagesExported}\nSố nhãn: {summary.AnnotationsExported}\nĐích: {summary.OutputPath}{extra}",
                "Xuất nhãn hoàn tất",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Lỗi khi xuất nhãn:\n{ex.Message}", "Lỗi xuất", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // =========================================================================
    // THEME SWITCHING
    // =========================================================================

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        bool nextLight = !App.IsLightTheme;
        App.ApplyTheme(nextLight);
        ThemeButton.Content = nextLight ? "☀  Sáng" : "☾  Tối";
        SaveSettings();
        SetStatus(nextLight ? "Đã chuyển sang giao diện Sáng." : "Đã chuyển sang giao diện Tối.");
    }

    // =========================================================================
    // KEYBOARD SHORTCUTS (CUSTOMIZABLE + PERSISTENT)
    // =========================================================================

    private static bool IsTextInputFocused(object? originalSource = null)
    {
        return IsTextInputElement(Keyboard.FocusedElement) || IsTextInputElement(originalSource);
    }

    private static bool IsTextInputElement(object? element)
    {
        if (element is TextBoxBase or PasswordBox)
            return true;

        if (element is DependencyObject dep)
        {
            while (dep != null)
            {
                if (dep is TextBoxBase or PasswordBox)
                    return true;
                dep = dep is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                    ? System.Windows.Media.VisualTreeHelper.GetParent(dep)
                    : LogicalTreeHelper.GetParent(dep);
            }
        }
        return false;
    }

    private void RefreshShortcutTooltips()
    {
        string K(ShortcutAction a) => ShortcutService.GetDisplayText(_shortcuts, a);

        foreach (var child in ToolRail.Children)
        {
            if (child is Button b && b.Tag is string tag)
            {
                b.ToolTip = tag switch
                {
                    "Select" => $"Chọn / sửa đối tượng ({K(ShortcutAction.ToolSelect)}) · Bấm cạnh thêm đỉnh, kéo đỉnh sửa, Delete/chuột phải xóa đỉnh",
                    "Pan" => $"Di chuyển ảnh ({K(ShortcutAction.ToolPan)} / Space + kéo)",
                    "Rect" => $"Vẽ Box ({K(ShortcutAction.ToolRect)})",
                    "Obb" => $"Vẽ Box xoay OBB ({K(ShortcutAction.ToolObb)})",
                    "Polygon" => $"Vẽ Polygon ({K(ShortcutAction.ToolPolygon)}) · Bấm điểm đầu / Enter kết thúc, Esc hủy",
                    "Brush" => $"Cọ vẽ vùng -> Polygon ({K(ShortcutAction.ToolBrush)}) · Enter / double-click chốt, Esc hủy · {K(ShortcutAction.BrushSmaller)} / {K(ShortcutAction.BrushLarger)} chỉnh cỡ",
                    "Pen" => $"Bút vẽ tự do -> Polygon ({K(ShortcutAction.ToolPen)}) · Kéo vẽ viền kín, thả chuột tự tạo Polygon",
                    "Eraser" => $"Tẩy vùng cọ / tẩy cắt Polygon ({K(ShortcutAction.ToolEraser)}) · {K(ShortcutAction.BrushSmaller)} / {K(ShortcutAction.BrushLarger)} chỉnh cỡ",
                    "Point" => $"Đánh dấu điểm ({K(ShortcutAction.ToolPoint)})",
                    "Line" => $"Vẽ đường Polyline ({K(ShortcutAction.ToolLine)}) · Enter kết thúc",
                    "Region" => $"Vẽ Vùng Predict ROI ({K(ShortcutAction.ToolRegion)})",
                    _ => b.ToolTip
                };
            }
        }

        UndoButton.ToolTip = $"Hoàn tác ({K(ShortcutAction.Undo)})";
        RedoButton.ToolTip = $"Làm lại ({K(ShortcutAction.Redo)})";
        ShortcutsButton.ToolTip = $"Cài đặt & bảng phím tắt ({K(ShortcutAction.OpenShortcuts)})";
        PrevImageButton.ToolTip = $"Ảnh trước ({K(ShortcutAction.PrevImage)} / ←)";
        NextImageButton.ToolTip = $"Ảnh tiếp theo ({K(ShortcutAction.NextImage)} / →)";
        NextUnlabeledButton.ToolTip = $"Nhảy nhanh tới ảnh chưa có nhãn tiếp theo ({K(ShortcutAction.NextUnlabeledImage)})";
        SelectAllButton.ToolTip = $"Chọn tất cả nhãn của ảnh hiện tại ({K(ShortcutAction.SelectAll)})";
        DuplicateButton.ToolTip = $"Nhân bản nhãn đang chọn ({K(ShortcutAction.Duplicate)})";
        DeleteButton.ToolTip = $"Xóa nhãn đang chọn ({K(ShortcutAction.Delete)}) · Hỏi xác nhận khi xóa nhiều nhãn";
        Rows.ToolTip = $"Ctrl+click chọn lẻ · Shift+click / kéo chọn dải · {K(ShortcutAction.SelectAll)} chọn tất cả · {K(ShortcutAction.Delete)} xóa đã chọn · Double-click đổi nhãn";
        LockClassInput.ToolTip = $"Khóa lớp hiện tại để vẽ liên tục không hỏi lại ({K(ShortcutAction.ToggleLockClass)})";
        ZoomLabelButton.ToolTip = $"Phóng to vào nhãn đang chọn ({K(ShortcutAction.ZoomToLabel)})";
        FitButton.ToolTip = $"Vừa khung nhìn ({K(ShortcutAction.FitView)})";
        ActualPixelsButton.ToolTip = $"Kích thước thật 100% ({K(ShortcutAction.ActualPixels)})";
        UpdateExportModeUi();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Never hijack typing, Ctrl+A, Ctrl+C / Ctrl+V, or Delete inside text inputs
        if (IsTextInputFocused(e.OriginalSource))
            return;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys mods = ShortcutBinding.NormalizeModifiers(Keyboard.Modifiers);

        if (key == Key.Space && mods == ModifierKeys.None)
        {
            View.SetSpaceHeld(true);
            return;
        }

        // Fixed canvas editing keys (Enter, Esc, Backspace)
        if (mods == ModifierKeys.None)
        {
            if (key == Key.Enter)
            {
                if (View.HasBrushMask)
                {
                    View.CommitBrushMask();
                    e.Handled = true;
                }
                else if (View.HasActiveDraft && View.FinishPolygonOrLine())
                {
                    e.Handled = true;
                }
                return;
            }

            if (key == Key.Escape)
            {
                if (View.HasBrushMask)
                {
                    View.CancelBrushMask();
                    SetStatus("Đã hủy vùng tô cọ.");
                    e.Handled = true;
                }
                else if (View.HasActiveDraft)
                {
                    View.CancelDraft();
                    SetStatus("Đã hủy nét vẽ đang dở.");
                    e.Handled = true;
                }
                else
                {
                    ClearSelection_Click(this, new RoutedEventArgs());
                    SelectTool(CanvasTool.Select);
                }
                return;
            }

            if (key == Key.Back && View.HasActiveDraft && View.PopLastDraftVertex())
            {
                e.Handled = true;
                return;
            }
        }

        // Custom shortcut dispatch
        if (ShortcutService.TryMatch(_shortcuts, key, mods, out var action))
        {
            e.Handled = true;
            if (e.IsRepeat && action is ShortcutAction.Delete or ShortcutAction.SelectAll or ShortcutAction.Rename or ShortcutAction.OpenShortcuts or ShortcutAction.SaveLabels)
                return;
            ExecuteShortcutAction(action);
            return;
        }

        // Fallback fixed conveniences when not overridden by custom shortcuts
        if (mods == ModifierKeys.None)
        {
            if (key == Key.Left)
            {
                PrevImage_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (key == Key.Right)
            {
                NextImage_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }

            // Number keys 1..9 select classes 0..8 quickly
            if (key is >= Key.D1 and <= Key.D9)
            {
                int idx = key - Key.D1;
                if (idx < _classes.Count)
                {
                    ActiveClassCombo.SelectedIndex = idx;
                    SyncActiveClassToCanvas();
                    SetStatus($"Đã chọn lớp [{_classes[idx].Id}] {_classes[idx].Name}");
                    e.Handled = true;
                }
            }
        }
    }

    private void ExecuteShortcutAction(ShortcutAction action)
    {
        switch (action)
        {
            case ShortcutAction.ToolSelect: SelectTool(CanvasTool.Select); break;
            case ShortcutAction.ToolPan: SelectTool(CanvasTool.Pan); break;
            case ShortcutAction.ToolRect: SelectTool(CanvasTool.Rect); break;
            case ShortcutAction.ToolObb: SelectTool(CanvasTool.Obb); break;
            case ShortcutAction.ToolPolygon: SelectTool(CanvasTool.Polygon); break;
            case ShortcutAction.ToolBrush: SelectTool(CanvasTool.Brush); break;
            case ShortcutAction.ToolPen: SelectTool(CanvasTool.Pen); break;
            case ShortcutAction.ToolEraser: SelectTool(CanvasTool.Eraser); break;
            case ShortcutAction.ToolLine: SelectTool(CanvasTool.Line); break;
            case ShortcutAction.ToolPoint: SelectTool(CanvasTool.Point); break;
            case ShortcutAction.ToolRegion: SelectTool(CanvasTool.Region); break;
            case ShortcutAction.BrushSmaller: AdjustBrushSize(-1); break;
            case ShortcutAction.BrushLarger: AdjustBrushSize(1); break;

            case ShortcutAction.SaveLabels: SaveCurrentImageManual(); break;
            case ShortcutAction.Undo: Undo_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.Redo: Redo_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.Copy: CopySelectedAnnotations(); break;
            case ShortcutAction.Paste: PasteClipboardAnnotations(); break;
            case ShortcutAction.Duplicate: Duplicate_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.SelectAll:
                SelectAllLabels(preferFilteredList: Rows.IsKeyboardFocusWithin);
                break;
            case ShortcutAction.Delete:
                if (!Rows.IsKeyboardFocusWithin && View.HasSelectedVertex && View.DeleteSelectedVertex())
                    break;
                Delete_Click(this, new RoutedEventArgs());
                break;
            case ShortcutAction.Rename: Rename_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ToggleReview: Review_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ToggleHideSelected: ToggleSelectedVisibility(); break;
            case ShortcutAction.ToggleLockClass:
                LockClassInput.IsChecked = LockClassInput.IsChecked != true;
                LockClass_Click(this, new RoutedEventArgs());
                break;

            case ShortcutAction.PrevImage: PrevImage_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.NextImage: NextImage_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.NextUnlabeledImage: NextUnlabeled_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.MarkDone: MarkDone_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.FitView: Fit_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ActualPixels: ActualPixels_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.ZoomToLabel: ZoomLabel_Click(this, new RoutedEventArgs()); break;
            case ShortcutAction.OpenShortcuts: Shortcuts_Click(this, new RoutedEventArgs()); break;
        }
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
            View.SetSpaceHeld(false);
    }

    // =========================================================================
    // UI STATE & CLEANUP
    // =========================================================================

    private void UpdateSelectionSummary()
    {
        var sel = GetSelectedAnnotations();
        bool hasSel = sel.Count > 0;

        EditButton.IsEnabled = hasSel;
        RenameButton.IsEnabled = hasSel;
        ReviewButton.IsEnabled = hasSel;
        DeleteButton.IsEnabled = hasSel;
        DeleteButton.Content = sel.Count > 1 ? $"Xóa đã chọn ({sel.Count})" : "Xóa đã chọn";
        DuplicateButton.IsEnabled = hasSel;

        if (!hasSel)
        {
            SelectionText.Text = "Chưa chọn nhãn";
        }
        else if (sel.Count == 1)
        {
            var a = sel[0];
            var (_, _, bw, bh) = a.GetBoundingBox();
            SelectionText.Text = $"{a.DisplayName} · {a.KindName} · {bw:0}×{bh:0} px";
        }
        else
        {
            SelectionText.Text = $"Đang chọn {sel.Count} nhãn";
        }
    }

    private void UpdateUiState()
    {
        bool hasImage = _currentImage != null && !_isLoadingImage;
        bool hasModel = _onnxService.IsLoaded;

        UndoButton.IsEnabled = hasImage && _undoManager.CanUndo;
        RedoButton.IsEnabled = hasImage && _undoManager.CanRedo;
        SaveLabelsButton.IsEnabled = hasImage;
        DeleteLabelFileButton.IsEnabled = hasImage;
        MarkDoneButton.IsEnabled = hasImage;
        ExportButton.IsEnabled = _images.Count > 0;

        TileInput.IsEnabled = hasModel && !_isPredicting;
        PredictSettingsButton.IsEnabled = hasModel && !_isPredicting;
        RegionInput.IsEnabled = hasImage && !_isPredicting;
        PredictButton.IsEnabled = hasModel && hasImage && !_isPredicting;
        BatchPredictButton.IsEnabled = hasModel && _images.Count > 0 && !_isPredicting;
        CancelButton.IsEnabled = _isPredicting;
        ImportButton.IsEnabled = !_isPredicting;

        var navList = _visibleImages.Count > 0 ? _visibleImages : _images;
        var navAnchor = _selectedNavImage ?? _currentImage;
        int idx = navAnchor != null ? navList.IndexOf(navAnchor) : -1;
        PrevImageButton.IsEnabled = idx > 0;
        NextImageButton.IsEnabled = idx >= 0 && idx < navList.Count - 1;
        NextUnlabeledButton.IsEnabled = _images.Any(i => i.AnnotationCount == 0);

        int doneCount = _images.Count(i => i.Completed);
        int labeledCount = _images.Count(i => i.AnnotationCount > 0);
        FolderText.Text = _images.Count > 0
            ? $"ẢNH ({labeledCount}/{_images.Count} NHÃN · {doneCount} XONG)"
            : "ẢNH TRONG THƯ MỤC";

        if (_currentImage != null)
        {
            MarkDoneButton.Content = _currentImage.Completed
                ? "↺  Bỏ đánh dấu xong"
                : "✓  Đánh dấu xong";
        }

        UpdateSelectionSummary();
    }

    private void SetStatus(string message)
    {
        StatusText.Text = message;
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isPredicting)
        {
            _predictCts?.Cancel();
        }

        if (View.HasBrushMask)
            View.CommitBrushMask();

        if (_currentImage != null && AutoSaveInput.IsChecked == true)
        {
            FlushBeforeLeavingCurrentImage();
        }
        else if (_currentImage != null && _currentImageDirty)
        {
            var res = MessageBox.Show(
                $"Ảnh \"{_currentImage.FileName}\" có thay đổi chưa lưu theo mode {LabelFileService.GetModeDisplayName(_exportMode)}. Bạn có muốn lưu file nhãn trước khi thoát?",
                "LabelDesk",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }
            if (res == MessageBoxResult.Yes)
                SaveCurrentImageManual();
        }

        SaveSettings();
        View.DisposeResources();
        _imageLoadCts?.Cancel();
        _imageLoadCts?.Dispose();
        _imageCache.Dispose();
        _predictCts?.Dispose();
        _currentDisplayToneMat?.Dispose();
        _onnxService.Dispose();
    }
}
