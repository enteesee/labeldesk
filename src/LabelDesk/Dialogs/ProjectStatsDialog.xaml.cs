using System.Collections.Generic;
using System.Linq;
using System.Windows;
using LabelDesk.Models;
using LabelDesk.Services;

namespace LabelDesk.Dialogs;

public sealed record ClassStatRow(int Id, string Name, string ColorHex, int Count, double Percentage)
{
    public string CountText => $"{Count} ({Percentage:0.0}%)";
}

public partial class ProjectStatsDialog : Window
{
    public ProjectStatsDialog(IReadOnlyList<ImageEntry> images, IReadOnlyList<LabelClass> classes)
    {
        InitializeComponent();

        int totalImages = images.Count;
        int completedImages = images.Count(i => i.Completed);
        var allAnns = images.SelectMany(i => i.Annotations).ToList();
        int totalLabels = allAnns.Count;
        int reviewedLabels = allAnns.Count(a => a.Reviewed);
        int predictedLabels = allAnns.Count(a => a.Source == AnnotationSource.Predicted);
        int manualLabels = totalLabels - predictedLabels;

        int overlapCount = 0;
        int tinyCount = 0;
        int selfIntersectCount = 0;
        foreach (var img in images)
        {
            overlapCount += GeometryHelper.EvaluateOverlapWarnings(img.Annotations);
            GeometryHelper.EvaluateQualityIssues(img.Annotations, out int t, out int si);
            tinyCount += t;
            selfIntersectCount += si;
        }

        double compPct = totalImages > 0 ? completedImages * 100.0 / totalImages : 0;
        double revPct = totalLabels > 0 ? reviewedLabels * 100.0 / totalLabels : 0;

        TotalImagesText.Text = totalImages.ToString();
        CompletedPctText.Text = $"{compPct:0}%";
        TotalLabelsText.Text = totalLabels.ToString();
        ReviewedPctText.Text = $"{revPct:0}%";
        CompletedProgress.Value = compPct;

        DetailSummaryText.Text =
            $"Ảnh hoàn thành: {completedImages}/{totalImages}  ·  " +
            $"Thủ công: {manualLabels}  ·  AI Predict: {predictedLabels}  ·  " +
            $"Trùng IoU ≥80%: {overlapCount}  ·  Quá nhỏ: {tinyCount}  ·  Polygon tự cắt: {selfIntersectCount}";

        var classMap = classes.ToDictionary(c => c.Id, c => c);
        var rows = allAnns
            .GroupBy(a => a.ClassId)
            .Select(g =>
            {
                int count = g.Count();
                double pct = totalLabels > 0 ? count * 100.0 / totalLabels : 0;
                string name = classMap.TryGetValue(g.Key, out var cls) ? cls.Name : g.First().DisplayName;
                string hex = classMap.TryGetValue(g.Key, out var cls2) ? cls2.ColorHex : PaletteService.GetDefaultHex(g.Key);
                return new ClassStatRow(g.Key, $"[{g.Key}] {name}", hex, count, pct);
            })
            .OrderByDescending(r => r.Count)
            .ToList();

        // Include classes with 0 labels so user sees full roster
        foreach (var cls in classes.OrderBy(c => c.Id))
        {
            if (rows.All(r => r.Id != cls.Id))
                rows.Add(new ClassStatRow(cls.Id, $"[{cls.Id}] {cls.Name}", cls.ColorHex, 0, 0));
        }

        ClassBreakdownList.ItemsSource = rows;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
