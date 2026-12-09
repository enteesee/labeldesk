using System;
using System.Windows;
using LabelDesk.Models;
using LabelDesk.Services;

namespace LabelDesk.Dialogs;

public partial class PredictSettingsDialog : Window
{
    public PredictConfig ResultConfig { get; private set; }
    public bool RequestDrawRegion { get; private set; }
    public bool RequestBatchPredict { get; private set; }

    public PredictSettingsDialog(PredictConfig current, OnnxModelInfo? modelInfo, bool hasFolder)
    {
        InitializeComponent();
        ResultConfig = current.Clone();

        ModelInfoText.Text = modelInfo != null
            ? $"{modelInfo.ModelName}\nLayout: {modelInfo.LayoutText} · Input: {modelInfo.InputHeight}×{modelInfo.InputWidth} · Số lớp: {modelInfo.ClassNames.Count}"
            : "Chưa nạp model ONNX.";

        ConfSlider.Value = current.ConfidenceThreshold;
        IouSlider.Value = current.IouThreshold;
        AppendCheck.IsChecked = current.AppendPredictions;
        UseTileCheck.IsChecked = current.UseTile;
        TileSizeInput.Text = current.TileSize.ToString();
        OverlapSlider.Value = current.TileOverlap;
        UseRegionCheck.IsChecked = current.UseRegion;
        BatchPredictButton.IsEnabled = hasFolder && modelInfo != null;

        UpdateRegionText();
    }

    private void UpdateRegionText()
    {
        if (ResultConfig.Region != null && ResultConfig.Region.IsValid)
        {
            var r = ResultConfig.Region;
            RegionSummaryText.Text = $"Vùng hiện tại: X={r.X:0}, Y={r.Y:0}, W={r.Width:0}, H={r.Height:0}";
        }
        else
        {
            RegionSummaryText.Text = "Chưa đặt vùng predict (mặc định chạy trên toàn ảnh).";
        }
    }

    private void ApplyInputs()
    {
        ResultConfig.ConfidenceThreshold = (float)Math.Clamp(ConfSlider.Value, 0.01, 0.99);
        ResultConfig.IouThreshold = (float)Math.Clamp(IouSlider.Value, 0.05, 0.99);
        ResultConfig.AppendPredictions = AppendCheck.IsChecked == true;
        ResultConfig.UseTile = UseTileCheck.IsChecked == true;
        if (int.TryParse(TileSizeInput.Text.Trim(), out int ts))
            ResultConfig.TileSize = Math.Clamp(ts, 128, 4096);
        ResultConfig.TileOverlap = (float)Math.Clamp(OverlapSlider.Value, 0.0, 0.75);
        ResultConfig.UseRegion = UseRegionCheck.IsChecked == true && ResultConfig.Region != null && ResultConfig.Region.IsValid;
    }

    private void DrawRegion_Click(object sender, RoutedEventArgs e)
    {
        ApplyInputs();
        ResultConfig.UseRegion = true;
        ResultConfig.ShowRegion = true;
        RequestDrawRegion = true;
        DialogResult = true;
        Close();
    }

    private void ClearRegion_Click(object sender, RoutedEventArgs e)
    {
        ResultConfig.Region = null;
        ResultConfig.UseRegion = false;
        UseRegionCheck.IsChecked = false;
        UpdateRegionText();
    }

    private void BatchPredict_Click(object sender, RoutedEventArgs e)
    {
        ApplyInputs();
        RequestBatchPredict = true;
        DialogResult = true;
        Close();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ApplyInputs();
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
