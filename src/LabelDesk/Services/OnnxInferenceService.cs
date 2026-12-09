using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LabelDesk.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace LabelDesk.Services;

public sealed class DetectionResult
{
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public int ClassId { get; init; }
    public string ClassName { get; init; } = string.Empty;
    public float Score { get; init; }
}

public sealed class OnnxModelInfo
{
    public string ModelPath { get; init; } = string.Empty;
    public string ModelName => Path.GetFileName(ModelPath);
    public string InputName { get; init; } = string.Empty;
    public string OutputName { get; init; } = string.Empty;
    public bool IsNhwc { get; init; } = true;
    public int InputWidth { get; init; } = 640;
    public int InputHeight { get; init; } = 640;
    public int[] RawInputDimensions { get; init; } = Array.Empty<int>();
    public int[] RawOutputDimensions { get; init; } = Array.Empty<int>();
    public Dictionary<int, string> ClassNames { get; init; } = new();

    public string LayoutText => IsNhwc ? "NHWC" : "NCHW";
    public string Summary => $"{ModelName} · {LayoutText} [{InputHeight}×{InputWidth}] · {ClassNames.Count} lớp";
}

public sealed class BatchPredictProgress
{
    public int Completed { get; init; }
    public int Total { get; init; }
    public string CurrentFileName { get; init; } = string.Empty;
    public int DetectionsAdded { get; init; }
}

public sealed class OnnxInferenceService : IDisposable
{
    private readonly object _lock = new();
    private InferenceSession? _session;
    private OnnxModelInfo? _modelInfo;
    private bool _disposed;

    public bool IsLoaded
    {
        get { lock (_lock) return _session != null && _modelInfo != null; }
    }

    public OnnxModelInfo? ModelInfo
    {
        get { lock (_lock) return _modelInfo; }
    }

    public OnnxModelInfo LoadModel(string modelPath, int? inputSizeOverride = null)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"Không tìm thấy file model: {modelPath}", modelPath);

        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };

        InferenceSession? newSession = null;
        try
        {
            newSession = new InferenceSession(modelPath, options);

            var inputKv = newSession.InputMetadata.First();
            string inputName = inputKv.Key;
            int[] rawInDims = inputKv.Value.Dimensions;

            var outputKv = newSession.OutputMetadata.First();
            string outputName = outputKv.Key;
            int[] rawOutDims = outputKv.Value.Dimensions;

            // Default NHWC [1, H, W, 3]; detect NCHW [1, 3, H, W] automatically
            bool isNhwc = true;
            int inH = inputSizeOverride ?? 640;
            int inW = inputSizeOverride ?? 640;

            if (rawInDims.Length == 4)
            {
                int d1 = rawInDims[1];
                int d2 = rawInDims[2];
                int d3 = rawInDims[3];

                if (d3 == 3)
                {
                    isNhwc = true;
                    inH = d1 > 0 ? d1 : (inputSizeOverride ?? 640);
                    inW = d2 > 0 ? d2 : (inputSizeOverride ?? 640);
                }
                else if (d1 == 3)
                {
                    isNhwc = false;
                    inH = d2 > 0 ? d2 : (inputSizeOverride ?? 640);
                    inW = d3 > 0 ? d3 : (inputSizeOverride ?? 640);
                }
                else
                {
                    // Ambiguous / fully dynamic -> default NHWC per spec
                    isNhwc = true;
                    inH = d1 > 0 ? d1 : (inputSizeOverride ?? 640);
                    inW = d2 > 0 ? d2 : (inputSizeOverride ?? 640);
                }

                // If user explicitly provided a size and dims are dynamic (<=0), override was applied above.
                // If user explicitly provided a size and model accepts dynamic dims, respect override.
                if (inputSizeOverride.HasValue)
                {
                    int fixedH = isNhwc ? d1 : d2;
                    int fixedW = isNhwc ? d2 : d3;
                    if (fixedH <= 0) inH = inputSizeOverride.Value;
                    if (fixedW <= 0) inW = inputSizeOverride.Value;
                }
            }

            var classNames = LoadClassNames(modelPath, newSession);

            var info = new OnnxModelInfo
            {
                ModelPath = modelPath,
                InputName = inputName,
                OutputName = outputName,
                IsNhwc = isNhwc,
                InputHeight = inH,
                InputWidth = inW,
                RawInputDimensions = rawInDims,
                RawOutputDimensions = rawOutDims,
                ClassNames = classNames
            };

            lock (_lock)
            {
                _session?.Dispose();
                _session = newSession;
                _modelInfo = info;
                newSession = null;
            }

            return info;
        }
        finally
        {
            options.Dispose();
            newSession?.Dispose();
        }
    }

    public Task<List<DetectionResult>> PredictAsync(
        Mat sourceBgr,
        PredictConfig config,
        CancellationToken ct = default)
    {
        return Task.Run(() => PredictInternal(sourceBgr, config, ct), ct);
    }

    public Task<List<DetectionResult>> PredictImageFileAsync(
        string imagePath,
        PredictConfig config,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using Mat mat = ImageProcessingService.LoadImageBgr(imagePath);
            return PredictInternal(mat, config, ct);
        }, ct);
    }

    private List<DetectionResult> PredictInternal(Mat sourceBgr, PredictConfig config, CancellationToken ct)
    {
        InferenceSession? session;
        OnnxModelInfo? info;
        lock (_lock)
        {
            session = _session;
            info = _modelInfo;
        }

        if (session == null || info == null)
            throw new InvalidOperationException("Chưa nạp model ONNX.");

        ct.ThrowIfCancellationRequested();

        int imgW = sourceBgr.Cols;
        int imgH = sourceBgr.Rows;

        // Determine active ROI (either user Region or full image)
        int roiX = 0, roiY = 0, roiW = imgW, roiH = imgH;
        if (config.UseRegion && config.Region != null && config.Region.IsValid)
        {
            roiX = Math.Clamp((int)Math.Floor(config.Region.X), 0, Math.Max(0, imgW - 1));
            roiY = Math.Clamp((int)Math.Floor(config.Region.Y), 0, Math.Max(0, imgH - 1));
            int rx2 = Math.Clamp((int)Math.Ceiling(config.Region.X + config.Region.Width), roiX + 1, imgW);
            int ry2 = Math.Clamp((int)Math.Ceiling(config.Region.Y + config.Region.Height), roiY + 1, imgH);
            roiW = rx2 - roiX;
            roiH = ry2 - roiY;
        }

        List<DetectionResult> allDets;
        if (config.UseTile)
        {
            allDets = PredictTiled(session, info, sourceBgr, roiX, roiY, roiW, roiH, config, ct);
        }
        else if (roiX == 0 && roiY == 0 && roiW == imgW && roiH == imgH)
        {
            allDets = RunSingleInference(session, info, sourceBgr, 0, 0, config, ct);
            allDets = ApplyClassAwareNms(allDets, config.IouThreshold);
        }
        else
        {
            using var roiMat = new Mat(sourceBgr, new OpenCvSharp.Rect(roiX, roiY, roiW, roiH));
            using var roiClone = roiMat.Clone();
            allDets = RunSingleInference(session, info, roiClone, roiX, roiY, config, ct);
            allDets = ApplyClassAwareNms(allDets, config.IouThreshold);
        }

        // Clamp final coordinates to image bounds
        var clamped = new List<DetectionResult>(allDets.Count);
        foreach (var d in allDets)
        {
            double x1 = Math.Clamp(d.X, 0, imgW);
            double y1 = Math.Clamp(d.Y, 0, imgH);
            double x2 = Math.Clamp(d.X + d.Width, 0, imgW);
            double y2 = Math.Clamp(d.Y + d.Height, 0, imgH);
            if (x2 - x1 >= 2 && y2 - y1 >= 2)
            {
                clamped.Add(new DetectionResult
                {
                    X = x1,
                    Y = y1,
                    Width = x2 - x1,
                    Height = y2 - y1,
                    ClassId = d.ClassId,
                    ClassName = d.ClassName,
                    Score = d.Score
                });
            }
        }

        return clamped;
    }

    private List<DetectionResult> PredictTiled(
        InferenceSession session,
        OnnxModelInfo info,
        Mat sourceBgr,
        int roiX, int roiY, int roiW, int roiH,
        PredictConfig config,
        CancellationToken ct)
    {
        int tileSize = Math.Clamp(config.TileSize, 128, 4096);
        float overlap = Math.Clamp(config.TileOverlap, 0.0f, 0.75f);
        int stride = Math.Max(32, (int)Math.Round(tileSize * (1.0f - overlap)));

        var xs = BuildTileStarts(roiX, roiX + roiW, tileSize, stride);
        var ys = BuildTileStarts(roiY, roiY + roiH, tileSize, stride);

        var merged = new List<DetectionResult>();

        foreach (int ty in ys)
        {
            int th = Math.Min(tileSize, roiY + roiH - ty);
            if (th < 8) continue;

            foreach (int tx in xs)
            {
                ct.ThrowIfCancellationRequested();
                int tw = Math.Min(tileSize, roiX + roiW - tx);
                if (tw < 8) continue;

                using var sub = new Mat(sourceBgr, new OpenCvSharp.Rect(tx, ty, tw, th));
                using var tileMat = sub.Clone();
                var tileDets = RunSingleInference(session, info, tileMat, tx, ty, config, ct);
                merged.AddRange(tileDets);
            }
        }

        return ApplyClassAwareNms(merged, config.IouThreshold);
    }

    private static List<int> BuildTileStarts(int start, int end, int tileSize, int stride)
    {
        var starts = new List<int>();
        int length = end - start;
        if (length <= tileSize)
        {
            starts.Add(start);
            return starts;
        }

        int pos = start;
        while (pos + tileSize < end)
        {
            starts.Add(pos);
            pos += stride;
        }
        int lastStart = Math.Max(start, end - tileSize);
        if (starts.Count == 0 || starts[^1] != lastStart)
            starts.Add(lastStart);
        return starts;
    }

    private List<DetectionResult> RunSingleInference(
        InferenceSession session,
        OnnxModelInfo info,
        Mat bgrMat,
        double offsetX,
        double offsetY,
        PredictConfig config,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var (tensorData, lb) = ImageProcessingService.PreprocessLetterbox(
            bgrMat,
            info.InputWidth,
            info.InputHeight,
            info.IsNhwc);

        int[] inputDims = info.IsNhwc
            ? new[] { 1, info.InputHeight, info.InputWidth, 3 }
            : new[] { 1, 3, info.InputHeight, info.InputWidth };

        var inputTensor = new DenseTensor<float>(tensorData, inputDims);
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(info.InputName, inputTensor)
        };

        ct.ThrowIfCancellationRequested();

        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(inputs);
        var outputVal = results.First();
        Tensor<float> outTensor = outputVal.AsTensor<float>();
        int[] outDims = outTensor.Dimensions.ToArray();
        float[] outData = outTensor is DenseTensor<float> dt ? dt.Buffer.ToArray() : outTensor.ToArray();

        return ParseYoloOutput(outData, outDims, lb, info, config.ConfidenceThreshold, offsetX, offsetY);
    }

    private static List<DetectionResult> ParseYoloOutput(
        float[] data,
        int[] dims,
        LetterboxInfo lb,
        OnnxModelInfo info,
        float confThreshold,
        double offsetX,
        double offsetY)
    {
        var detections = new List<DetectionResult>();
        if (data.Length == 0 || dims.Length < 2)
            return detections;

        // Normalize shape to (rows, cols) representing 2D prediction matrix
        int dimA, dimB;
        if (dims.Length == 3)
        {
            dimA = dims[1];
            dimB = dims[2];
        }
        else if (dims.Length == 2)
        {
            dimA = dims[0];
            dimB = dims[1];
        }
        else
        {
            // Flatten leading batch dims if any
            dimA = dims[^2];
            dimB = dims[^1];
        }

        if (dimA <= 0 || dimB <= 0) return detections;

        // Case 1: End-to-end NMS output [1, N, 6] => [x1, y1, x2, y2, score, class_id]
        if (dimB == 6 && dimA >= 1 && (info.ClassNames.Count == 0 || info.ClassNames.Count != 2))
        {
            bool looksLikeNms = CheckIfEndToEndNms(data, dimA, dimB);
            if (looksLikeNms)
            {
                bool normalized = CheckNormalizedCoords(data, dimA, dimB, transposed: false);
                for (int i = 0; i < dimA; i++)
                {
                    int b = i * 6;
                    float score = data[b + 4];
                    if (score < confThreshold) continue;

                    float x1 = data[b + 0];
                    float y1 = data[b + 1];
                    float x2 = data[b + 2];
                    float y2 = data[b + 3];
                    int clsId = Math.Max(0, (int)Math.Round(data[b + 5]));

                    if (normalized)
                    {
                        x1 *= lb.InputWidth;
                        x2 *= lb.InputWidth;
                        y1 *= lb.InputHeight;
                        y2 *= lb.InputHeight;
                    }

                    AddMappedBox(detections, x1, y1, x2, y2, score, clsId, lb, info, offsetX, offsetY);
                }
                return detections;
            }
        }

        // Case 2: Standard YOLO output:
        //   [1, 4+nc, N] (transposed, e.g. [1, 84, 8400]) OR [1, N, 4+nc] (e.g. [1, 8400, 84])
        //   Also handles YOLOv5 style [1, N, 5+nc] with objectness score.
        bool transposed;
        int numAnchors;
        int channels;

        if (info.ClassNames.Count > 0)
        {
            int nc = info.ClassNames.Count;
            if (dimA == 4 + nc || dimA == 5 + nc)
            {
                transposed = true;
                channels = dimA;
                numAnchors = dimB;
            }
            else if (dimB == 4 + nc || dimB == 5 + nc)
            {
                transposed = false;
                numAnchors = dimA;
                channels = dimB;
            }
            else
            {
                transposed = dimA < dimB;
                channels = transposed ? dimA : dimB;
                numAnchors = transposed ? dimB : dimA;
            }
        }
        else
        {
            transposed = dimA < dimB;
            channels = transposed ? dimA : dimB;
            numAnchors = transposed ? dimB : dimA;
        }

        if (channels < 5 || numAnchors <= 0)
            return detections;

        bool hasObjectness = false;
        if (info.ClassNames.Count > 0 && channels == 5 + info.ClassNames.Count)
            hasObjectness = true;

        int classStart = hasObjectness ? 5 : 4;
        int numClasses = channels - classStart;
        if (numClasses <= 0) return detections;

        bool isNormalized = CheckNormalizedCoords(data, numAnchors, channels, transposed);

        for (int i = 0; i < numAnchors; i++)
        {
            float objConf = hasObjectness ? GetVal(data, i, 4, numAnchors, channels, transposed) : 1.0f;
            if (hasObjectness && objConf < confThreshold)
                continue;

            int bestClass = 0;
            float bestScore = -1f;
            for (int c = 0; c < numClasses; c++)
            {
                float s = GetVal(data, i, classStart + c, numAnchors, channels, transposed);
                if (s > bestScore)
                {
                    bestScore = s;
                    bestClass = c;
                }
            }

            float finalScore = hasObjectness ? objConf * bestScore : bestScore;
            if (finalScore < confThreshold)
                continue;

            float cx = GetVal(data, i, 0, numAnchors, channels, transposed);
            float cy = GetVal(data, i, 1, numAnchors, channels, transposed);
            float bw = GetVal(data, i, 2, numAnchors, channels, transposed);
            float bh = GetVal(data, i, 3, numAnchors, channels, transposed);

            if (isNormalized)
            {
                cx *= lb.InputWidth;
                cy *= lb.InputHeight;
                bw *= lb.InputWidth;
                bh *= lb.InputHeight;
            }

            float x1 = cx - bw * 0.5f;
            float y1 = cy - bh * 0.5f;
            float x2 = cx + bw * 0.5f;
            float y2 = cy + bh * 0.5f;

            AddMappedBox(detections, x1, y1, x2, y2, finalScore, bestClass, lb, info, offsetX, offsetY);
        }

        return detections;
    }

    private static float GetVal(float[] data, int anchorIdx, int channelIdx, int numAnchors, int channels, bool transposed)
    {
        return transposed
            ? data[channelIdx * numAnchors + anchorIdx]
            : data[anchorIdx * channels + channelIdx];
    }

    private static bool CheckNormalizedCoords(float[] data, int numAnchors, int channels, bool transposed)
    {
        int sampleCount = Math.Min(numAnchors, 256);
        float maxCoord = 0f;
        for (int i = 0; i < sampleCount; i++)
        {
            for (int c = 0; c < 4; c++)
            {
                float v = Math.Abs(GetVal(data, i, c, numAnchors, channels, transposed));
                if (v > maxCoord) maxCoord = v;
            }
        }
        return maxCoord > 0f && maxCoord <= 2.0f;
    }

    private static bool CheckIfEndToEndNms(float[] data, int rows, int cols)
    {
        if (cols != 6 || rows == 0) return false;
        int checkedValid = 0;
        int sample = Math.Min(rows, 50);
        for (int i = 0; i < sample; i++)
        {
            int b = i * 6;
            float score = data[b + 4];
            float cls = data[b + 5];
            if (score > 0.01f)
            {
                checkedValid++;
                bool clsLooksInt = Math.Abs(cls - Math.Round(cls)) < 1e-3f && cls >= 0f;
                bool scoreValid = score <= 1.001f;
                bool coordsOrdered = data[b + 2] >= data[b + 0] && data[b + 3] >= data[b + 1];
                if (!clsLooksInt || !scoreValid || !coordsOrdered)
                    return false;
            }
        }
        return checkedValid > 0;
    }

    private static void AddMappedBox(
        List<DetectionResult> detections,
        float x1, float y1, float x2, float y2,
        float score,
        int classId,
        LetterboxInfo lb,
        OnnxModelInfo info,
        double offsetX,
        double offsetY)
    {
        double ox1 = (x1 - lb.PadX) / lb.Scale + offsetX;
        double oy1 = (y1 - lb.PadY) / lb.Scale + offsetY;
        double ox2 = (x2 - lb.PadX) / lb.Scale + offsetX;
        double oy2 = (y2 - lb.PadY) / lb.Scale + offsetY;

        double w = ox2 - ox1;
        double h = oy2 - oy1;
        if (w < 2 || h < 2) return;

        string clsName = info.ClassNames.TryGetValue(classId, out var name)
            ? name
            : $"class_{classId}";

        detections.Add(new DetectionResult
        {
            X = ox1,
            Y = oy1,
            Width = w,
            Height = h,
            ClassId = classId,
            ClassName = clsName,
            Score = score
        });
    }

    public static List<DetectionResult> ApplyClassAwareNms(List<DetectionResult> detections, float iouThreshold)
    {
        if (detections.Count <= 1) return detections;

        var result = new List<DetectionResult>();
        foreach (var group in detections.GroupBy(d => d.ClassId))
        {
            var sorted = group.OrderByDescending(d => d.Score).ToList();
            var suppressed = new bool[sorted.Count];

            for (int i = 0; i < sorted.Count; i++)
            {
                if (suppressed[i]) continue;
                var best = sorted[i];
                result.Add(best);

                var boxA = (best.X, best.Y, best.Width, best.Height);
                for (int j = i + 1; j < sorted.Count; j++)
                {
                    if (suppressed[j]) continue;
                    var cand = sorted[j];
                    double iou = GeometryHelper.ComputeIoU(boxA, (cand.X, cand.Y, cand.Width, cand.Height));
                    if (iou >= iouThreshold)
                        suppressed[j] = true;
                }
            }
        }

        return result.OrderByDescending(d => d.Score).ToList();
    }

    private static Dictionary<int, string> LoadClassNames(string modelPath, InferenceSession session)
    {
        var map = new Dictionary<int, string>();

        // 1. Check <modelName>.txt or classes.txt next to model
        string? dir = Path.GetDirectoryName(modelPath);
        string stem = Path.GetFileNameWithoutExtension(modelPath);

        string[] candidates = dir != null
            ? new[]
            {
                Path.Combine(dir, stem + ".txt"),
                Path.Combine(dir, stem + ".names"),
                Path.Combine(dir, "classes.txt"),
                Path.Combine(dir, "labels.txt")
            }
            : Array.Empty<string>();

        foreach (string path in candidates)
        {
            if (File.Exists(path))
            {
                var lines = File.ReadAllLines(path)
                    .Select(l => l.Trim())
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .ToList();
                if (lines.Count > 0)
                {
                    for (int i = 0; i < lines.Count; i++)
                        map[i] = lines[i];
                    return map;
                }
            }
        }

        // 2. Check ONNX CustomMetadataMap["names"]
        var customMeta = session.ModelMetadata.CustomMetadataMap;
        if (customMeta != null && customMeta.TryGetValue("names", out string? rawNames) && !string.IsNullOrWhiteSpace(rawNames))
        {
            TryParseNamesMetadata(rawNames, map);
            if (map.Count > 0)
                return map;
        }

        return map;
    }

    private static void TryParseNamesMetadata(string raw, Dictionary<int, string> map)
    {
        string trimmed = raw.Trim();

        // Try JSON array or object first
        try
        {
            if (trimmed.StartsWith('['))
            {
                var arr = JsonSerializer.Deserialize<string[]>(trimmed);
                if (arr != null)
                {
                    for (int i = 0; i < arr.Length; i++)
                        map[i] = arr[i];
                    return;
                }
            }
            else if (trimmed.StartsWith('{'))
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(trimmed);
                if (dict != null)
                {
                    foreach (var kv in dict)
                    {
                        if (int.TryParse(kv.Key, out int id))
                            map[id] = kv.Value;
                    }
                    if (map.Count > 0) return;
                }
            }
        }
        catch
        {
            // Fall through to Python dict regex parser
        }

        // Parse Python dict format: {0: 'person', 1: 'bicycle', ...}
        var matches = Regex.Matches(trimmed, @"(\d+)\s*:\s*['""]([^'""]+)['""]");
        foreach (Match m in matches)
        {
            if (int.TryParse(m.Groups[1].Value, out int id))
                map[id] = m.Groups[2].Value;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_lock)
        {
            _session?.Dispose();
            _session = null;
            _modelInfo = null;
            _disposed = true;
        }
    }
}
