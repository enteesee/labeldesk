using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using LabelDesk.Models;
using OpenCvSharp;

namespace LabelDesk.Services;

public readonly record struct StrokeSegment(ImagePoint From, ImagePoint To, double DiameterPx);

public sealed record PolygonEraseResult(bool Modified, List<List<ImagePoint>> Polygons);

/// <summary>
/// Pure OpenCvSharp mask-to-polygon contour extraction and raster editing service.
/// Intentionally free of WPF dependencies so it can be unit-tested headless.
/// </summary>
public static class MaskPolygonService
{
    public const double DefaultEpsilonRatio = 0.004;
    public const double DefaultMinAreaPx = 30.0;
    public const int DefaultMaxPointsPerPolygon = 256;
    private const long MaxRoiMaskPixels = 16_000_000; // 16 MB safety ceiling for huge (>50,000px) images

    /// <summary>
    /// Creates an empty single-channel binary mask (CV_8UC1) initialized to 0.
    /// </summary>
    public static Mat CreateEmptyMask(int width, int height)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        return new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));
    }

    /// <summary>
    /// Paints or erases a round stroke segment onto a CV_8UC1 mask and returns the affected pixel bounds.
    /// </summary>
    public static Rect PaintStrokeSegment(
        Mat mask,
        ImagePoint from,
        ImagePoint to,
        double diameterPx,
        byte value)
    {
        if (mask == null || mask.Empty())
            return default;

        double clampedDiameter = Math.Clamp(diameterPx, 1.0, 1000.0);
        int thickness = Math.Max(1, (int)Math.Round(clampedDiameter));
        int radius = Math.Max(1, (int)Math.Round(clampedDiameter * 0.5));

        var p1 = new Point((int)Math.Round(from.X), (int)Math.Round(from.Y));
        var p2 = new Point((int)Math.Round(to.X), (int)Math.Round(to.Y));
        var color = Scalar.All(value);

        if (p1 == p2)
        {
            if (thickness <= 1)
            {
                if (p1.X >= 0 && p1.X < mask.Cols && p1.Y >= 0 && p1.Y < mask.Rows)
                    mask.Set(p1.Y, p1.X, value);
            }
            else
            {
                Cv2.Circle(mask, p1, radius, color, -1, LineTypes.Link8);
            }
        }
        else
        {
            Cv2.Line(mask, p1, p2, color, thickness, LineTypes.Link8);
            if (thickness > 1)
            {
                Cv2.Circle(mask, p1, radius, color, -1, LineTypes.Link8);
                Cv2.Circle(mask, p2, radius, color, -1, LineTypes.Link8);
            }
        }

        int pad = Math.Max(radius, (thickness + 1) / 2) + 2;
        int minX = Math.Clamp(Math.Min(p1.X, p2.X) - pad, 0, mask.Cols);
        int minY = Math.Clamp(Math.Min(p1.Y, p2.Y) - pad, 0, mask.Rows);
        int maxX = Math.Clamp(Math.Max(p1.X, p2.X) + pad + 1, 0, mask.Cols);
        int maxY = Math.Clamp(Math.Max(p1.Y, p2.Y) + pad + 1, 0, mask.Rows);

        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    /// <summary>
    /// Checks whether a binary mask contains any non-zero pixels.
    /// </summary>
    public static bool HasNonZeroPixels(Mat? binaryMask)
    {
        return binaryMask != null && !binaryMask.Empty() && Cv2.CountNonZero(binaryMask) > 0;
    }

    /// <summary>
    /// Extracts simplified outer polygons (image coordinates) from a raw byte[] binary mask.
    /// Inner holes are ignored (RetrievalModes.External).
    /// </summary>
    public static List<List<ImagePoint>> ExtractPolygonsFromMask(
        byte[] maskData,
        int width,
        int height,
        double epsilonRatio = DefaultEpsilonRatio,
        double minAreaPx = DefaultMinAreaPx,
        int maxPointsPerPolygon = DefaultMaxPointsPerPolygon)
    {
        if (maskData == null || width <= 0 || height <= 0 || maskData.Length < width * height)
            return new List<List<ImagePoint>>();

        using var mask = new Mat(height, width, MatType.CV_8UC1);
        Marshal.Copy(maskData, 0, mask.Data, width * height);
        return ExtractPolygonsFromMask(mask, epsilonRatio, minAreaPx, maxPointsPerPolygon);
    }

    /// <summary>
    /// Extracts simplified outer polygons (image coordinates) from a CV_8UC1 binary mask.
    /// Inner holes are ignored (RetrievalModes.External), tiny regions below minAreaPx are filtered,
    /// and vertex counts are capped at maxPointsPerPolygon. Results are sorted by area descending.
    /// </summary>
    public static List<List<ImagePoint>> ExtractPolygonsFromMask(
        Mat binaryMask,
        double epsilonRatio = DefaultEpsilonRatio,
        double minAreaPx = DefaultMinAreaPx,
        int maxPointsPerPolygon = DefaultMaxPointsPerPolygon)
    {
        var results = new List<(double Area, List<ImagePoint> Points)>();
        if (binaryMask == null || binaryMask.Empty())
            return new List<List<ImagePoint>>();

        int width = binaryMask.Cols;
        int height = binaryMask.Rows;
        double safeEpsRatio = Math.Clamp(epsilonRatio, 0.0005, 0.1);
        double safeMinArea = Math.Max(1.0, minAreaPx);
        int safeMaxPts = Math.Max(3, maxPointsPerPolygon);

        using var gray = binaryMask.Channels() == 1 ? binaryMask.Clone() : new Mat();
        if (binaryMask.Channels() > 1)
            Cv2.CvtColor(binaryMask, gray, ColorConversionCodes.BGR2GRAY);

        using var work = new Mat();
        Cv2.Threshold(gray, work, 0, 255, ThresholdTypes.Binary);

        Cv2.FindContours(
            work,
            out Point[][] contours,
            out _,
            RetrievalModes.External,
            ContourApproximationModes.ApproxSimple);

        foreach (var contour in contours)
        {
            if (contour.Length < 3)
                continue;

            double area = Cv2.ContourArea(contour);
            if (area < safeMinArea)
                continue;

            double perimeter = Cv2.ArcLength(contour, closed: true);
            if (perimeter <= 0)
                continue;

            double eps = Math.Max(0.5, perimeter * safeEpsRatio);
            Point[] approx = Cv2.ApproxPolyDP(contour, eps, closed: true);

            if (approx.Length < 3)
                approx = Cv2.ApproxPolyDP(contour, Math.Max(0.1, perimeter * 0.001), closed: true);

            if (approx.Length < 3)
                continue;

            // Increase epsilon progressively if vertex count exceeds cap
            int guard = 0;
            while (approx.Length > safeMaxPts && guard < 12)
            {
                eps *= 1.35;
                var simplified = Cv2.ApproxPolyDP(contour, eps, closed: true);
                if (simplified.Length < 3)
                    break;
                approx = simplified;
                guard++;
            }

            if (approx.Length > safeMaxPts)
                approx = UniformSubsample(approx, safeMaxPts);

            var poly = new List<ImagePoint>(approx.Length);
            for (int i = 0; i < approx.Length; i++)
            {
                double px = Math.Clamp(approx[i].X, 0, width);
                double py = Math.Clamp(approx[i].Y, 0, height);
                poly.Add(new ImagePoint(px, py));
            }

            if (poly.Count >= 3 && GeometryHelper.PolygonArea(poly) >= safeMinArea * 0.5)
                results.Add((area, poly));
        }

        return results
            .OrderByDescending(r => r.Area)
            .Select(r => r.Points)
            .ToList();
    }

    /// <summary>
    /// Rasterizes a closed freehand Pen path onto a tight ROI mask and extracts clean outer polygon(s).
    /// Handles self-intersecting strokes safely by reusing the same mask-to-contour pipeline as Brush.
    /// </summary>
    public static List<List<ImagePoint>> ExtractPolygonsFromFreehandPath(
        IReadOnlyList<ImagePoint> pathPoints,
        int imageWidth,
        int imageHeight,
        double epsilonRatio = DefaultEpsilonRatio,
        double minAreaPx = DefaultMinAreaPx,
        int maxPointsPerPolygon = DefaultMaxPointsPerPolygon)
    {
        if (pathPoints == null || pathPoints.Count < 3 || imageWidth <= 0 || imageHeight <= 0)
            return new List<List<ImagePoint>>();

        var (roiX, roiY, roiW, roiH) = ComputePaddedRoi(pathPoints, imageWidth, imageHeight, padPx: 4);
        if (roiW < 2 || roiH < 2)
            return new List<List<ImagePoint>>();

        double roiScale = ComputeRoiScale(roiW, roiH);
        int maskW = Math.Max(2, (int)Math.Round(roiW * roiScale));
        int maskH = Math.Max(2, (int)Math.Round(roiH * roiScale));
        var localPts = ToLocalCvPoints(pathPoints, roiX, roiY, maskW, maskH, roiScale);

        using var roiMask = CreateEmptyMask(maskW, maskH);
        Cv2.FillPoly(roiMask, new[] { localPts }, Scalar.All(255), LineTypes.Link8);
        Cv2.Polylines(roiMask, new[] { localPts }, isClosed: true, Scalar.All(255), thickness: 1, LineTypes.Link8);

        double scaledMinArea = Math.Max(4.0, minAreaPx * roiScale * roiScale);
        var localPolys = ExtractPolygonsFromMask(roiMask, epsilonRatio, scaledMinArea, maxPointsPerPolygon);
        return OffsetPolygons(localPolys, roiX, roiY, roiScale, imageWidth, imageHeight);
    }

    /// <summary>
    /// Rasterizes an existing polygon into a tight ROI mask, subtracts round eraser strokes,
    /// and re-extracts outer contour polygon(s). Returns Modified=false if no pixels of the polygon were touched.
    /// </summary>
    public static PolygonEraseResult EraseFromPolygon(
        IReadOnlyList<ImagePoint> polygonPoints,
        IReadOnlyList<StrokeSegment> eraserStrokes,
        int imageWidth,
        int imageHeight,
        double epsilonRatio = DefaultEpsilonRatio,
        double minAreaPx = DefaultMinAreaPx,
        int maxPointsPerPolygon = DefaultMaxPointsPerPolygon)
    {
        if (polygonPoints == null || polygonPoints.Count < 3 ||
            eraserStrokes == null || eraserStrokes.Count == 0 ||
            imageWidth <= 0 || imageHeight <= 0)
        {
            return new PolygonEraseResult(false, new List<List<ImagePoint>>());
        }

        var (roiX, roiY, roiW, roiH) = ComputePaddedRoi(polygonPoints, imageWidth, imageHeight, padPx: 4);
        if (roiW < 2 || roiH < 2)
            return new PolygonEraseResult(false, new List<List<ImagePoint>>());

        // Fast bbox reject before allocating Mat
        bool anyStrokeNearRoi = false;
        foreach (var seg in eraserStrokes)
        {
            double r = Math.Max(1.0, seg.DiameterPx * 0.5) + 2.0;
            double sx1 = Math.Min(seg.From.X, seg.To.X) - r;
            double sy1 = Math.Min(seg.From.Y, seg.To.Y) - r;
            double sx2 = Math.Max(seg.From.X, seg.To.X) + r;
            double sy2 = Math.Max(seg.From.Y, seg.To.Y) + r;

            if (sx2 >= roiX && sx1 <= roiX + roiW && sy2 >= roiY && sy1 <= roiY + roiH)
            {
                anyStrokeNearRoi = true;
                break;
            }
        }

        if (!anyStrokeNearRoi)
            return new PolygonEraseResult(false, new List<List<ImagePoint>>());

        double roiScale = ComputeRoiScale(roiW, roiH);
        int maskW = Math.Max(2, (int)Math.Round(roiW * roiScale));
        int maskH = Math.Max(2, (int)Math.Round(roiH * roiScale));

        var localPts = ToLocalCvPoints(polygonPoints, roiX, roiY, maskW, maskH, roiScale);
        using var roiMask = CreateEmptyMask(maskW, maskH);
        Cv2.FillPoly(roiMask, new[] { localPts }, Scalar.All(255), LineTypes.Link8);

        int beforeCount = Cv2.CountNonZero(roiMask);
        if (beforeCount == 0)
            return new PolygonEraseResult(false, new List<List<ImagePoint>>());

        foreach (var seg in eraserStrokes)
        {
            var localFrom = new ImagePoint((seg.From.X - roiX) * roiScale, (seg.From.Y - roiY) * roiScale);
            var localTo = new ImagePoint((seg.To.X - roiX) * roiScale, (seg.To.Y - roiY) * roiScale);
            double scaledDiam = Math.Max(1.0, seg.DiameterPx * roiScale);
            PaintStrokeSegment(roiMask, localFrom, localTo, scaledDiam, value: 0);
        }

        int afterCount = Cv2.CountNonZero(roiMask);
        if (afterCount == beforeCount)
            return new PolygonEraseResult(false, new List<List<ImagePoint>>());

        if (afterCount == 0)
            return new PolygonEraseResult(true, new List<List<ImagePoint>>());

        double scaledMinArea = Math.Max(4.0, minAreaPx * roiScale * roiScale);
        var localPolys = ExtractPolygonsFromMask(roiMask, epsilonRatio, scaledMinArea, maxPointsPerPolygon);
        var worldPolys = OffsetPolygons(localPolys, roiX, roiY, roiScale, imageWidth, imageHeight);
        return new PolygonEraseResult(true, worldPolys);
    }

    private static (int X, int Y, int W, int H) ComputePaddedRoi(
        IReadOnlyList<ImagePoint> pts,
        int imageWidth,
        int imageHeight,
        int padPx)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }

        int x1 = Math.Clamp((int)Math.Floor(minX) - padPx, 0, Math.Max(0, imageWidth - 1));
        int y1 = Math.Clamp((int)Math.Floor(minY) - padPx, 0, Math.Max(0, imageHeight - 1));
        int x2 = Math.Clamp((int)Math.Ceiling(maxX) + padPx + 1, x1, imageWidth);
        int y2 = Math.Clamp((int)Math.Ceiling(maxY) + padPx + 1, y1, imageHeight);

        return (x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1));
    }

    private static double ComputeRoiScale(int roiW, int roiH)
    {
        long pixels = (long)roiW * roiH;
        return pixels > MaxRoiMaskPixels
            ? Math.Sqrt((double)MaxRoiMaskPixels / pixels)
            : 1.0;
    }

    private static Point[] ToLocalCvPoints(
        IReadOnlyList<ImagePoint> pts,
        int roiX,
        int roiY,
        int maskW,
        int maskH,
        double scale)
    {
        var arr = new Point[pts.Count];
        for (int i = 0; i < pts.Count; i++)
        {
            int lx = Math.Clamp((int)Math.Round((pts[i].X - roiX) * scale), 0, maskW - 1);
            int ly = Math.Clamp((int)Math.Round((pts[i].Y - roiY) * scale), 0, maskH - 1);
            arr[i] = new Point(lx, ly);
        }
        return arr;
    }

    private static List<List<ImagePoint>> OffsetPolygons(
        List<List<ImagePoint>> localPolys,
        int offsetX,
        int offsetY,
        double scale,
        int imageWidth,
        int imageHeight)
    {
        double invScale = scale > 1e-9 ? 1.0 / scale : 1.0;
        var worldPolys = new List<List<ImagePoint>>(localPolys.Count);
        foreach (var poly in localPolys)
        {
            var shifted = new List<ImagePoint>(poly.Count);
            foreach (var p in poly)
            {
                shifted.Add(new ImagePoint(
                    Math.Clamp(p.X * invScale + offsetX, 0, imageWidth),
                    Math.Clamp(p.Y * invScale + offsetY, 0, imageHeight)));
            }
            worldPolys.Add(shifted);
        }
        return worldPolys;
    }

    private static Point[] UniformSubsample(Point[] pts, int targetCount)
    {
        if (pts.Length <= targetCount)
            return pts;

        var result = new Point[targetCount];
        double step = (double)pts.Length / targetCount;
        for (int i = 0; i < targetCount; i++)
        {
            int idx = Math.Clamp((int)Math.Floor(i * step), 0, pts.Length - 1);
            result[i] = pts[idx];
        }
        return result;
    }
}
