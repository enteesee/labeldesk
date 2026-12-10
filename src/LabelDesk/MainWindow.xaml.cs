using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
    private readonly ObservableCollection<AnnotationItem> _visibleRows = new();
    private readonly UndoManager _undoManager = new();
    private readonly OnnxInferenceService _onnxService = new();

    private ImageEntry? _currentImage;
    private CvMat? _currentMat;
    private string? _projectFilePath;
    private string? _currentFolderPath;
    private int _nextClassId;

    private PredictConfig _predictConfig = new();
    private readonly ToneConfig _toneConfig = new();

    private CancellationTokenSource? _predictCts;
    private bool _isPredicting;
    private bool _isReady;
    private bool _syncingSelection;
    private bool _syncingScroll;
    private bool _syncingFolderSelection;
    private bool _isDirty;

    public MainWindow()
    {
        InitializeComponent();

        // Default initial class
        EnsureClassExists("object");
        ActiveClassCombo.ItemsSource = _classes;
        ActiveClassCombo.SelectedIndex = 0;

        FolderImages.ItemsSource = _images;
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

        View.BrushSize = BrushSizeSlider.Value;
        BrushSizeText.Text = $"{BrushSizeSlider.Value:0} px";

        _isReady = true;

        SelectTool(CanvasTool.Select);
        SyncActiveClassToCanvas();
        UpdateUiState();
    }

    // =========================================================================
    // FILE / FOLDER / PROJECT ACTIONS
    // =========================================================================

    private void OpenImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Mở ảnh",
            Filter = "Tệp ảnh|*.jpg;*.jpeg;*.png;*.bmp;*.webp;*.tif;*.tiff|Tất cả tệp|*.*",
            Multiselect = true
        };

        if (dlg.ShowDialog(this) != true || dlg.FileNames.Length == 0)
            return;

        if (View.HasBrushMask)
            View.CommitBrushMask();
        SaveCurrentImageSidecarIfAutoSave();

        _currentFolderPath = Path.GetDirectoryName(dlg.FileNames[0]);
        _projectFilePath = null;
        _images.Clear();

        foreach (string path in dlg.FileNames.OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
        {
            _images.Add(CreateImageEntryWithSidecar(path));
        }

        FolderPanel.Visibility = _images.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LoadImageAtIndex(0);
        SetStatus($"Đã mở {_images.Count} ảnh.");
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Chọn thư mục chứa ảnh"
        };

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

        if (View.HasBrushMask)
            View.CommitBrushMask();
        SaveCurrentImageSidecarIfAutoSave();

        _currentFolderPath = folderPath;
        _projectFilePath = null;
        _images.Clear();

        foreach (string path in files)
            _images.Add(CreateImageEntryWithSidecar(path));

        FolderPanel.Visibility = Visibility.Visible;
        LoadImageAtIndex(0);
        SetStatus($"Đã mở thư mục ({_images.Count} ảnh): {folderPath}");
    }

    private ImageEntry CreateImageEntryWithSidecar(string imagePath)
    {
        var entry = new ImageEntry { FilePath = imagePath };
        var sidecar = ProjectStorageService.LoadSidecar(imagePath);
        if (sidecar != null)
        {
            entry.Width = sidecar.Width;
            entry.Height = sidecar.Height;
            entry.Completed = sidecar.Completed;
            MergeClassesFromList(sidecar.Classes);
            entry.Annotations = sidecar.Annotations ?? new List<AnnotationItem>();
            foreach (var ann in entry.Annotations)
                EnsureClassByIdOrName(ann.ClassId, ann.ClassName);
            entry.RefreshCaption();
        }
        return entry;
    }

    private void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Mở file Project LabelDesk",
            Filter = "LabelDesk Project (*.json)|*.json|Tất cả tệp|*.*"
        };

        if (dlg.ShowDialog(this) != true)
            return;

        try
        {
            var data = ProjectStorageService.LoadProject(dlg.FileName);
            _projectFilePath = dlg.FileName;
            _currentFolderPath = data.FolderPath;

            _classes.Clear();
            _nextClassId = Math.Max(0, data.NextClassId);
            foreach (var cls in data.Classes.OrderBy(c => c.Id))
            {
                _classes.Add(cls);
                if (cls.Id >= _nextClassId)
                    _nextClassId = cls.Id + 1;
            }
            if (_classes.Count == 0)
                EnsureClassExists("object");

            PaletteService.SyncClasses(_classes);
            if (ActiveClassCombo.SelectedItem == null && _classes.Count > 0)
                ActiveClassCombo.SelectedIndex = 0;

            _images.Clear();
            foreach (var img in data.Images)
            {
                img.Annotations ??= new List<AnnotationItem>();
                img.RefreshCaption();
                _images.Add(img);
            }

            if (data.PredictSettings != null)
                _predictConfig = data.PredictSettings;

            if (data.ToneSettings != null)
            {
                _isReady = false;
                BrightnessInput.Value = Math.Clamp(data.ToneSettings.Brightness, -100, 100);
                ContrastInput.Value = Math.Clamp(data.ToneSettings.Contrast, 25, 300);
                GammaInput.Value = Math.Clamp(data.ToneSettings.Gamma, 0.25, 3.0);
                UseToneInput.IsChecked = data.ToneSettings.Enabled;
                SyncToneConfigFromSliders();
                _isReady = true;
            }

            // Re-load saved model if still present
            if (!string.IsNullOrWhiteSpace(data.ModelPath) && File.Exists(data.ModelPath))
            {
                try
                {
                    var info = _onnxService.LoadModel(data.ModelPath, _predictConfig.InputSizeOverride);
                    ModelText.Text = info.Summary;
                    ModelText.Foreground = (System.Windows.Media.Brush)FindResource("TextMain");
                }
                catch
                {
                    // Ignore missing/incompatible model on project load
                }
            }

            FolderPanel.Visibility = _images.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            int activeIdx = 0;
            if (!string.IsNullOrWhiteSpace(data.ActiveImagePath))
            {
                int found = _images.ToList().FindIndex(i =>
                    string.Equals(i.FilePath, data.ActiveImagePath, StringComparison.OrdinalIgnoreCase));
                if (found >= 0) activeIdx = found;
            }

            if (_images.Count > 0)
                LoadImageAtIndex(activeIdx);
            else
                UnloadCurrentImage();

            SyncPredictUiFromConfig();
            _isDirty = false;
            SetStatus($"Đã mở project: {Path.GetFileName(dlg.FileName)} ({_images.Count} ảnh, {_classes.Count} lớp).");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể mở project:\n{ex.Message}", "Lỗi mở project", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveProject(forcePromptPath: string.IsNullOrWhiteSpace(_projectFilePath));
    }

    private void SaveProject(bool forcePromptPath)
    {
        if (_images.Count == 0)
        {
            SetStatus("Chưa có ảnh nào để lưu.");
            return;
        }

        string? targetPath = _projectFilePath;
        if (forcePromptPath || string.IsNullOrWhiteSpace(targetPath))
        {
            var dlg = new SaveFileDialog
            {
                Title = "Lưu Project LabelDesk",
                Filter = "LabelDesk Project (*.labeldesk.json)|*.labeldesk.json|JSON (*.json)|*.json",
                FileName = "project.labeldesk.json",
                InitialDirectory = _currentFolderPath ?? string.Empty
            };

            if (dlg.ShowDialog(this) != true)
                return;

            targetPath = dlg.FileName;
        }

        try
        {
            if (View.HasBrushMask)
                View.CommitBrushMask();
            SyncToneConfigFromSliders();
            var data = new ProjectData
            {
                Version = 1,
                FolderPath = _currentFolderPath,
                ActiveImagePath = _currentImage?.FilePath,
                ModelPath = _onnxService.ModelInfo?.ModelPath,
                NextClassId = _nextClassId,
                Classes = _classes.Select(c => c.Clone()).ToList(),
                Images = _images.ToList(),
                PredictSettings = _predictConfig.Clone(),
                ToneSettings = new ToneConfig
                {
                    Brightness = _toneConfig.Brightness,
                    Contrast = _toneConfig.Contrast,
                    Gamma = _toneConfig.Gamma,
                    Enabled = _toneConfig.Enabled
                }
            };

            ProjectStorageService.SaveProject(targetPath, data);
            _projectFilePath = targetPath;

            if (_currentImage != null && AutoSaveInput.IsChecked == true)
                ProjectStorageService.SaveSidecar(_currentImage, _classes);

            _isDirty = false;
            SetStatus($"Đã lưu project: {Path.GetFileName(targetPath)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Lỗi khi lưu project:\n{ex.Message}", "Lỗi lưu", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveCurrentImageSidecarIfAutoSave()
    {
        if (_currentImage == null || AutoSaveInput.IsChecked != true) return;
        try
        {
            ProjectStorageService.SaveSidecar(_currentImage, _classes);
        }
        catch (Exception ex)
        {
            SetStatus($"Cảnh báo tự lưu thất bại: {ex.Message}");
        }
    }

    private void AutoSave_Click(object sender, RoutedEventArgs e)
    {
        if (AutoSaveInput.IsChecked == true && _currentImage != null)
        {
            SaveCurrentImageSidecarIfAutoSave();
            SetStatus("Đã bật Tự lưu (.labeldesk.json cạnh ảnh).");
        }
        else
        {
            SetStatus("Đã tắt Tự lưu.");
        }
    }

    // =========================================================================
    // IMAGE LOADING & NAVIGATION
    // =========================================================================

    private void LoadImageAtIndex(int index)
    {
        if (index < 0 || index >= _images.Count) return;

        var prevImage = _currentImage;
        if (prevImage != null && prevImage != _images[index])
        {
            if (View.HasBrushMask)
                View.CommitBrushMask();
            SaveCurrentImageSidecarIfAutoSave();
        }

        var target = _images[index];
        if (!File.Exists(target.FilePath))
        {
            MessageBox.Show($"Không tìm thấy tệp ảnh:\n{target.FilePath}", "Thiếu tệp", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var newMat = ImageProcessingService.LoadImageBgr(target.FilePath);
            _currentMat?.Dispose();
            _currentMat = newMat;

            target.Width = newMat.Cols;
            target.Height = newMat.Rows;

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
                    ClampAnnotationToImage(copied, target.Width, target.Height);
                    target.Annotations.Add(copied);
                }
                target.RefreshCaption();
            }

            _currentImage = target;
            _undoManager.Clear();

            _syncingFolderSelection = true;
            FolderImages.SelectedIndex = index;
            FolderImages.ScrollIntoView(target);
            _syncingFolderSelection = false;

            EmptyState.Visibility = Visibility.Collapsed;
            TonePanel.IsEnabled = true;

            View.Annotations = target.Annotations;
            View.SetSelection(Array.Empty<string>());
            RefreshDisplayBitmap();
            View.FitToView();

            RecalculateOverlapWarnings();
            RefreshLabelList();
            UpdateUiState();
            Title = $"LabelDesk — {target.FileName}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Không thể mở ảnh:\n{ex.Message}", "Lỗi đọc ảnh", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UnloadCurrentImage()
    {
        _currentMat?.Dispose();
        _currentMat = null;
        _currentImage = null;
        View.ImageSource = null;
        View.Annotations = new List<AnnotationItem>();
        _visibleRows.Clear();
        EmptyState.Visibility = Visibility.Visible;
        TonePanel.IsEnabled = false;
        OverlapBanner.Visibility = Visibility.Collapsed;
        Title = "LabelDesk";
        UpdateUiState();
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

    private void FolderImages_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _syncingFolderSelection) return;
        if (FolderImages.SelectedIndex >= 0)
            LoadImageAtIndex(FolderImages.SelectedIndex);
    }

    private void PrevImage_Click(object sender, RoutedEventArgs e)
    {
        if (_images.Count <= 1) return;
        int idx = FolderImages.SelectedIndex;
        if (idx > 0)
            LoadImageAtIndex(idx - 1);
    }

    private void NextImage_Click(object sender, RoutedEventArgs e)
    {
        if (_images.Count <= 1) return;
        int idx = FolderImages.SelectedIndex;
        if (idx >= 0 && idx < _images.Count - 1)
            LoadImageAtIndex(idx + 1);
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
        _isDirty = true;
        SaveCurrentImageSidecarIfAutoSave();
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

        ZoomText.Text = $"{View.Zoom * 100:0}%";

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
        foreach (var row in _visibleRows)
        {
            if (idSet.Contains(row.Id))
                Rows.SelectedItems.Add(row);
        }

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

        RecordUndoSnapshot();
        var createdIds = new List<string>(items.Count);
        foreach (var item in items)
        {
            _currentImage.Annotations.Add(item);
            createdIds.Add(item.Id);
        }
        _currentImage.RefreshCaption();
        _isDirty = true;

        RecalculateOverlapWarnings();
        RefreshLabelList();
        SelectAnnotationsByIds(createdIds);

        // For OBB, immediately switch to Select so user can rotate via handle if desired
        if (items.Count == 1 && items[0].Kind == AnnotationKind.Obb)
            SelectTool(CanvasTool.Select);

        SaveCurrentImageSidecarIfAutoSave();
        UpdateUiState();
        SetStatus(items.Count == 1
            ? $"Đã tạo nhãn {items[0].KindName}: {items[0].DisplayName}"
            : $"Đã tạo {items.Count} nhãn Polygon: {items[0].DisplayName}");
    }

    private void OnCanvasAnnotationEditStarted()
    {
        RecordUndoSnapshot();
    }

    private void OnCanvasAnnotationModified()
    {
        if (_currentImage == null) return;
        _currentImage.RefreshCaption();
        _isDirty = true;
        RecalculateOverlapWarnings();
        RefreshLabelList();
        View.InvalidateVisual();
        SaveCurrentImageSidecarIfAutoSave();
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

            int reviewedCount = _currentImage.Annotations.Count(a => a.Reviewed);
            RowsTitle.Text = $"NHÃN {reviewedCount}/{_currentImage.Annotations.Count}";
        }
        else
        {
            RowsTitle.Text = "NHÃN 0/0";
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
        if (warnCount > 0)
        {
            OverlapBannerText.Text = $"⚠ {warnCount} nhãn trùng IoU ≥ 80%";
            OverlapBanner.Visibility = Visibility.Visible;
        }
        else
        {
            OverlapBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null || _visibleRows.Count == 0) return;
        SelectAnnotationsByIds(_visibleRows.Select(r => r.Id));
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        SelectAnnotationsByIds(Array.Empty<string>());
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
            copy.Translate(16, 16, _currentImage.Width, _currentImage.Height);
            _currentImage.Annotations.Add(copy);
            newIds.Add(copy.Id);
        }

        _currentImage.RefreshCaption();
        _isDirty = true;
        RecalculateOverlapWarnings();
        RefreshLabelList();
        SelectAnnotationsByIds(newIds);
        View.InvalidateVisual();
        SaveCurrentImageSidecarIfAutoSave();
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

        _isDirty = true;
        RefreshLabelList();
        View.InvalidateVisual();
        SaveCurrentImageSidecarIfAutoSave();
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

        _isDirty = true;
        RefreshLabelList();
        View.InvalidateVisual();
        SaveCurrentImageSidecarIfAutoSave();
        SetStatus(markReviewed
            ? $"Đã duyệt {selected.Count} nhãn."
            : $"Đã bỏ duyệt {selected.Count} nhãn.");
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_currentImage == null) return;
        var selected = GetSelectedAnnotations();
        if (selected.Count == 0) return;

        RecordUndoSnapshot();
        var toRemove = new HashSet<string>(selected.Select(a => a.Id));
        _currentImage.Annotations.RemoveAll(a => toRemove.Contains(a.Id));
        _currentImage.RefreshCaption();
        _isDirty = true;

        RecalculateOverlapWarnings();
        SelectAnnotationsByIds(Array.Empty<string>());
        RefreshLabelList();
        View.InvalidateVisual();
        SaveCurrentImageSidecarIfAutoSave();
        UpdateUiState();
        SetStatus($"Đã xóa {toRemove.Count} nhãn.");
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
        _isDirty = true;

        RecalculateOverlapWarnings();
        RefreshLabelList();
        SelectAnnotationsByIds(snap.SelectedIds);
        View.InvalidateVisual();
        SaveCurrentImageSidecarIfAutoSave();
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
            CanvasTool.Select => "Chọn & sửa · Kéo góc + Shift khóa tỉ lệ · Double-click cạnh thêm đỉnh",
            CanvasTool.Pan => "Di chuyển ảnh · Kéo chuột trái hoặc giữ Space",
            CanvasTool.Rect => "Vẽ Box · Kéo để tạo hộp chữ nhật (+ Shift hình vuông)",
            CanvasTool.Obb => "Vẽ Box xoay (OBB) · Kéo tạo hộp rồi kéo tay cầm tròn để xoay",
            CanvasTool.Polygon => "Vẽ Polygon · Click thêm đỉnh, Enter / double-click kết thúc, Esc hủy",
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
    }

    private void ShowLabels_Click(object sender, RoutedEventArgs e)
    {
        View.ShowLabels = ShowLabelsInput.IsChecked == true;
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
        var dlg = new ShortcutsDialog { Owner = this };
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
                _isDirty = true;
            },
            onDeleted: _ => { _isDirty = true; })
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
        string clean = string.IsNullOrWhiteSpace(name) ? "object" : name.Trim();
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

    private void EnsureClassByIdOrName(int classId, string className)
    {
        if (_classes.Any(c => c.Id == classId)) return;
        EnsureClassExists(string.IsNullOrWhiteSpace(className) ? $"class_{classId}" : className, classId);
    }

    private void MergeClassesFromList(IEnumerable<LabelClass>? list)
    {
        if (list == null) return;
        foreach (var c in list)
        {
            if (_classes.All(x => x.Id != c.Id && !string.Equals(x.Name, c.Name, StringComparison.OrdinalIgnoreCase)))
            {
                _classes.Add(c.Clone());
                if (c.Id >= _nextClassId) _nextClassId = c.Id + 1;
            }
        }
        PaletteService.SyncClasses(_classes);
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
        if (!_onnxService.IsLoaded || _currentImage == null || _currentMat == null || _isPredicting)
            return;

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
            // Clone source Mat for thread safety on background task
            using CvMat matCopy = _currentMat.Clone();
            var configSnap = _predictConfig.Clone();
            var detections = await _onnxService.PredictAsync(matCopy, configSnap, ct);

            ApplyDetectionsToImage(_currentImage, detections, configSnap.AppendPredictions, recordUndo: true);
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
                    try { ProjectStorageService.SaveSidecar(entry, _classes); }
                    catch { /* ignore individual sidecar write error */ }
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
        _isDirty = true;

        if (entry == _currentImage)
        {
            RecalculateOverlapWarnings();
            RefreshLabelList();
            View.InvalidateVisual();
            SaveCurrentImageSidecarIfAutoSave();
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

    private void RefreshDisplayBitmap()
    {
        if (_currentMat == null || _currentMat.Empty()) return;
        try
        {
            View.ImageSource = ImageProcessingService.RenderDisplayBitmap(_currentMat, _toneConfig);
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi cập nhật hiển thị ảnh: {ex.Message}");
        }
    }

    // =========================================================================
    // EXPORT (YOLO TXT + classes.txt + data.yaml / LABELME JSON / COCO JSON)
    // =========================================================================

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_images.Count == 0)
        {
            MessageBox.Show("Chưa có ảnh nào để xuất nhãn.", "LabelDesk", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (sender is not Button btn || btn.Tag is not string format) return;
        if (View.HasBrushMask)
            View.CommitBrushMask();
        bool reviewedOnly = ReviewedOnlyInput.IsChecked == true;

        try
        {
            ExportSummary summary;

            if (string.Equals(format, "coco", StringComparison.OrdinalIgnoreCase))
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
                    Title = format == "yolo" ? "Chọn thư mục xuất YOLO TXT" : "Chọn thư mục xuất Labelme JSON"
                };
                if (!string.IsNullOrEmpty(_currentFolderPath) && Directory.Exists(_currentFolderPath))
                    dlg.InitialDirectory = _currentFolderPath;
                if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;

                if (string.Equals(format, "yolo", StringComparison.OrdinalIgnoreCase))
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
                $"Xuất thành công!\n\nSố ảnh: {summary.ImagesExported}\nSố nhãn: {summary.AnnotationsExported}\nĐích: {summary.OutputPath}{extra}",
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
        SetStatus(nextLight ? "Đã chuyển sang giao diện Sáng." : "Đã chuyển sang giao diện Tối.");
    }

    // =========================================================================
    // KEYBOARD SHORTCUTS
    // =========================================================================

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Don't hijack typing inside TextBox
        if (Keyboard.FocusedElement is TextBox)
            return;

        if (e.Key == Key.Space)
        {
            View.SetSpaceHeld(true);
            return;
        }

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.S:
                    Save_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                case Key.Z:
                    Undo_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                case Key.Y:
                    Redo_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                case Key.A:
                    SelectAll_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
                case Key.D:
                    Duplicate_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    return;
            }
            return;
        }

        // Number keys 1..9 select classes 0..8 quickly
        if (e.Key is >= Key.D1 and <= Key.D9)
        {
            int idx = e.Key - Key.D1;
            if (idx < _classes.Count)
            {
                ActiveClassCombo.SelectedIndex = idx;
                SyncActiveClassToCanvas();
                SetStatus($"Đã chọn lớp [{_classes[idx].Id}] {_classes[idx].Name}");
                e.Handled = true;
                return;
            }
        }

        switch (e.Key)
        {
            case Key.Enter:
                if (View.HasBrushMask)
                {
                    View.CommitBrushMask();
                    e.Handled = true;
                }
                else if (View.HasActiveDraft && View.FinishPolygonOrLine())
                {
                    e.Handled = true;
                }
                break;

            case Key.Escape:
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
                break;

            case Key.Back:
                if (View.HasActiveDraft && View.PopLastDraftVertex())
                    e.Handled = true;
                break;

            case Key.Delete:
                Delete_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.F1:
                Shortcuts_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.F2:
                Rename_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.V: SelectTool(CanvasTool.Select); e.Handled = true; break;
            case Key.H: SelectTool(CanvasTool.Pan); e.Handled = true; break;
            case Key.W: SelectTool(CanvasTool.Rect); e.Handled = true; break;
            case Key.R: SelectTool(CanvasTool.Obb); e.Handled = true; break;
            case Key.P: SelectTool(CanvasTool.Polygon); e.Handled = true; break;
            case Key.B: SelectTool(CanvasTool.Brush); e.Handled = true; break;
            case Key.N: SelectTool(CanvasTool.Pen); e.Handled = true; break;
            case Key.E: SelectTool(CanvasTool.Eraser); e.Handled = true; break;
            case Key.L: SelectTool(CanvasTool.Line); e.Handled = true; break;
            case Key.K: SelectTool(CanvasTool.Point); e.Handled = true; break;
            case Key.G: SelectTool(CanvasTool.Region); e.Handled = true; break;

            case Key.OemOpenBrackets:
                AdjustBrushSize(-1);
                e.Handled = true;
                break;

            case Key.OemCloseBrackets:
                AdjustBrushSize(1);
                e.Handled = true;
                break;

            case Key.A:
            case Key.Left:
                PrevImage_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.D:
            case Key.Right:
                NextImage_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.F:
                Fit_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.D0:
            case Key.NumPad0:
                ActualPixels_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.Z:
                ZoomLabel_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.M:
                Review_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;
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
        bool hasImage = _currentImage != null;
        bool hasModel = _onnxService.IsLoaded;

        UndoButton.IsEnabled = hasImage && _undoManager.CanUndo;
        RedoButton.IsEnabled = hasImage && _undoManager.CanRedo;

        TileInput.IsEnabled = hasModel && !_isPredicting;
        PredictSettingsButton.IsEnabled = hasModel && !_isPredicting;
        RegionInput.IsEnabled = hasImage && !_isPredicting;
        PredictButton.IsEnabled = hasModel && hasImage && !_isPredicting;
        BatchPredictButton.IsEnabled = hasModel && _images.Count > 0 && !_isPredicting;
        CancelButton.IsEnabled = _isPredicting;
        ImportButton.IsEnabled = !_isPredicting;

        int idx = FolderImages.SelectedIndex;
        PrevImageButton.IsEnabled = idx > 0;
        NextImageButton.IsEnabled = idx >= 0 && idx < _images.Count - 1;

        int doneCount = _images.Count(i => i.Completed);
        FolderText.Text = _images.Count > 0
            ? $"ẢNH ({doneCount}/{_images.Count} XONG)"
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
            SaveCurrentImageSidecarIfAutoSave();
        }
        else if (_isDirty && _images.Count > 0)
        {
            var res = MessageBox.Show(
                "Có thay đổi chưa lưu vào project. Bạn có muốn lưu trước khi thoát?",
                "LabelDesk",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            if (res == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }
            if (res == MessageBoxResult.Yes)
                SaveProject(forcePromptPath: string.IsNullOrWhiteSpace(_projectFilePath));
        }

        View.DisposeResources();
        _predictCts?.Dispose();
        _currentMat?.Dispose();
        _onnxService.Dispose();
    }
}
