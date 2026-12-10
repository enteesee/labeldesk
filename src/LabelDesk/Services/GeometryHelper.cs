using System;
using System.Collections.Generic;
using System.Linq;
using LabelDesk.Models;

namespace LabelDesk.Services;

public static class GeometryHelper
{
    public static double ComputeIoU(
        (double X, double Y, double Width, double Height) a,
        (double X, double Y, double Width, double Height) b)
    {
        double ax1 = a.X, ay1 = a.Y, ax2 = a.X + a.Width, ay2 = a.Y + a.Height;
        double bx1 = b.X, by1 = b.Y, bx2 = b.X + b.Width, by2 = b.Y + b.Height;

        double ix1 = Math.Max(ax1, bx1);
        double iy1 = Math.Max(ay1, by1);
        double ix2 = Math.Min(ax2, bx2);
        double iy2 = Math.Min(ay2, by2);

        double iw = Math.Max(0, ix2 - ix1);
        double ih = Math.Max(0, iy2 - iy1);
        double inter = iw * ih;
        if (inter <= 0) return 0;

        double areaA = Math.Max(0, a.Width) * Math.Max(0, a.Height);
        double areaB = Math.Max(0, b.Width) * Math.Max(0, b.Height);
        double union = areaA + areaB - inter;
        return union > 1e-9 ? inter / union : 0;
    }

    /// <summary>
    /// Evaluates all annotations in an image and flags pairs with high IoU overlap (default >= 0.80).
    /// Returns the number of annotations flagged with an overlap warning.
    /// </summary>
    public static int EvaluateOverlapWarnings(IList<AnnotationItem> annotations, double iouThreshold = 0.80)
    {
        for (int i = 0; i < annotations.Count; i++)
        {
            annotations[i].OverlapWarning = false;
            annotations[i].MaxOverlapIoU = 0;
            annotations[i].QualityWarning = EvaluateSingleAnnotationQuality(annotations[i]);
        }

        var boxes = new (double X, double Y, double W, double H)[annotations.Count];
        for (int i = 0; i < annotations.Count; i++)
            boxes[i] = annotations[i].GetBoundingBox();

        for (int i = 0; i < annotations.Count; i++)
        {
            if (annotations[i].Kind == AnnotationKind.Point) continue;
            if (boxes[i].W <= 1 || boxes[i].H <= 1) continue;

            for (int j = i + 1; j < annotations.Count; j++)
            {
                if (annotations[j].Kind == AnnotationKind.Point) continue;
                if (boxes[j].W <= 1 || boxes[j].H <= 1) continue;

                double iou = ComputeIoU(boxes[i], boxes[j]);
                if (iou >= iouThreshold)
                {
                    annotations[i].OverlapWarning = true;
                    annotations[j].OverlapWarning = true;
                    if (iou > annotations[i].MaxOverlapIoU) annotations[i].MaxOverlapIoU = iou;
                    if (iou > annotations[j].MaxOverlapIoU) annotations[j].MaxOverlapIoU = iou;
                }
            }
        }

        return annotations.Count(a => a.OverlapWarning);
    }

    public static int EvaluateQualityIssues(IList<AnnotationItem> annotations, out int tinyCount, out int selfIntersectCount)
    {
        tinyCount = 0;
        selfIntersectCount = 0;
        foreach (var ann in annotations)
        {
            string warn = EvaluateSingleAnnotationQuality(ann);
            ann.QualityWarning = warn;
            if (warn.Contains("tự cắt", StringComparison.Ordinal))
                selfIntersectCount++;
            if (warn.Contains("quá nhỏ", StringComparison.Ordinal))
                tinyCount++;
        }
        return annotations.Count(a => !string.IsNullOrEmpty(a.QualityWarning));
    }

    public static string EvaluateSingleAnnotationQuality(AnnotationItem ann)
    {
        switch (ann.Kind)
        {
            case AnnotationKind.Rect:
            case AnnotationKind.Obb:
                if (ann.Width < 6 || ann.Height < 6 || ann.Width * ann.Height < 25)
                    return "Box quá nhỏ";
                return string.Empty;

            case AnnotationKind.Polygon:
            {
                var issues = new List<string>(2);
                if (ann.Points.Count < 3 || PolygonArea(ann.Points) < 25)
                    issues.Add("Polygon quá nhỏ");
                if (IsPolygonSelfIntersecting(ann.Points))
                    issues.Add("Polygon tự cắt");
                return string.Join(", ", issues);
            }

            default:
                return string.Empty;
        }
    }

    public static bool IsPolygonSelfIntersecting(IReadOnlyList<ImagePoint> pts)
    {
        int n = pts.Count;
        if (n < 4) return false;

        for (int i = 0; i < n; i++)
        {
            var a1 = pts[i];
            var a2 = pts[(i + 1) % n];

            for (int j = i + 2; j < n; j++)
            {
                // Adjacent closing edge shares vertex 0 with edge 0
                if (i == 0 && j == n - 1) continue;

                var b1 = pts[j];
                var b2 = pts[(j + 1) % n];

                if (SegmentsProperlyIntersect(a1, a2, b1, b2))
                    return true;
            }
        }
        return false;
    }

    private static bool SegmentsProperlyIntersect(ImagePoint a, ImagePoint b, ImagePoint c, ImagePoint d)
    {
        double o1 = Cross(a, b, c);
        double o2 = Cross(a, b, d);
        double o3 = Cross(c, d, a);
        double o4 = Cross(c, d, b);

        return ((o1 > 1e-6 && o2 < -1e-6) || (o1 < -1e-6 && o2 > 1e-6)) &&
               ((o3 > 1e-6 && o4 < -1e-6) || (o3 < -1e-6 && o4 > 1e-6));
    }

    private static double Cross(ImagePoint o, ImagePoint a, ImagePoint b)
        => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    public static (double Dist, double ProjX, double ProjY) ProjectPointToSegment(
        double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-12)
            return (double.Hypot(px - x1, py - y1), x1, y1);

        double t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lenSq, 0.0, 1.0);
        double projX = x1 + t * dx;
        double projY = y1 + t * dy;
        return (double.Hypot(px - projX, py - projY), projX, projY);
    }

    public static bool PointInPolygon(double px, double py, IReadOnlyList<ImagePoint> poly)
    {
        if (poly.Count < 3) return false;
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            double xi = poly[i].X, yi = poly[i].Y;
            double xj = poly[j].X, yj = poly[j].Y;
            bool intersect = ((yi > py) != (yj > py)) &&
                             (px < (xj - xi) * (py - yi) / (yj - yi + 1e-12) + xi);
            if (intersect) inside = !inside;
        }
        return inside;
    }

    public static double DistancePointToSegment(double px, double py, double x1, double y1, double x2, double y2)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-12)
            return double.Hypot(px - x1, py - y1);

        double t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lenSq, 0.0, 1.0);
        double projX = x1 + t * dx;
        double projY = y1 + t * dy;
        return double.Hypot(px - projX, py - projY);
    }

    public static bool PointInObb(double px, double py, AnnotationItem obb, double margin = 0)
    {
        var (lx, ly) = WorldToObbLocal(px, py, obb);
        return Math.Abs(lx) <= obb.Width / 2.0 + margin && Math.Abs(ly) <= obb.Height / 2.0 + margin;
    }

    public static (double Lx, double Ly) WorldToObbLocal(double px, double py, AnnotationItem obb)
    {
        double rad = -obb.AngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double dx = px - obb.X;
        double dy = py - obb.Y;
        return (dx * cos - dy * sin, dx * sin + dy * cos);
    }

    public static (double Wx, double Wy) ObbLocalToWorld(double lx, double ly, AnnotationItem obb)
    {
        double rad = obb.AngleDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        return (obb.X + lx * cos - ly * sin, obb.Y + lx * sin + ly * cos);
    }

    public static double SnapToImageEdge(double value, double maxVal, double snapThresholdImgPx, bool enabled)
    {
        if (!enabled) return Math.Clamp(value, 0, maxVal);
        if (Math.Abs(value) <= snapThresholdImgPx) return 0;
        if (Math.Abs(maxVal - value) <= snapThresholdImgPx) return maxVal;
        return Math.Clamp(value, 0, maxVal);
    }

    public static double PolygonArea(IReadOnlyList<ImagePoint> pts)
    {
        if (pts.Count < 3) return 0;
        double area = 0;
        for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
        {
            area += (pts[j].X + pts[i].X) * (pts[j].Y - pts[i].Y);
        }
        return Math.Abs(area) * 0.5;
    }

    public static double NormalizeAngle(double deg)
    {
        deg %= 360.0;
        if (deg > 180.0) deg -= 360.0;
        if (deg <= -180.0) deg += 360.0;
        return deg;
    }
}
