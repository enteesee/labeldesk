using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LabelDesk.Models;
using OpenCvSharp;

namespace LabelDesk.Services;

public readonly struct LetterboxInfo
{
    public float Scale { get; init; }
    public int PadX { get; init; }
    public int PadY { get; init; }
    public int InputWidth { get; init; }
    public int InputHeight { get; init; }
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
}

public readonly record struct ImageHeaderInfo(
    int OriginalWidth,
    int OriginalHeight,
    int RawWidth,
    int RawHeight,
    int ExifOrientation);

public sealed class LoadedDisplayImage
{
    public required string FilePath { get; init; }
    public long FileLength { get; init; }
    public DateTime LastWriteUtc { get; init; }
    public int OriginalWidth { get; init; }
    public int OriginalHeight { get; init; }
    public int DisplayWidth { get; init; }
    public int DisplayHeight { get; init; }
    public bool IsDownscaled => DisplayWidth < OriginalWidth || DisplayHeight < OriginalHeight;
    public required BitmapSource Bitmap { get; init; }
    public long EstimatedBytes { get; init; }
    public string DecoderUsed { get; init; } = string.Empty;
}

public static class ImageProcessingService
{
    /// <summary>
    /// Standard maximum display long edge (px) for normal aspect ratio images.
    /// Keeps display crisp up to 4K monitors while slashing decode time & RAM on huge images.
    /// </summary>
    public const int DefaultMaxStandardDisplayEdge = 4096;

    /// <summary>
    /// Extended maximum display long edge (px) for panoramic / line-scan strip images (aspect >= 3:1),
    /// kept within WPF/Direct3D safe texture bounds.
    /// </summary>
    public const int DefaultMaxStripDisplayEdge = 8192;

    /// <summary>
    /// Maximum pixel budget for a single decoded display bitmap (~8.4 MP -> ~25-33 MB RAM).
    /// </summary>
    public const long DefaultMaxDisplayPixels = 8_400_000;

    /// <summary>
    /// Safety ceiling for OpenCV full-image fallback when WIC cannot decode a format (e.g. WebP without codec).
    /// </summary>
    private const long MaxOpenCvFallbackFileBytes = 512L * 1024 * 1024;
    private const long MaxOpenCvFallbackDecodedBytes = 900L * 1024 * 1024;

    /// <summary>
    /// Unicode-safe image loader returning a 3-channel BGR CV_8UC3 Mat (used by ONNX inference).
    /// </summary>
    public static Mat LoadImageBgr(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Không tìm thấy tệp ảnh: {filePath}", filePath);

        byte[] bytes = File.ReadAllBytes(filePath);
        Mat mat = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (mat.Empty())
        {
            mat.Dispose();
            throw new InvalidDataException($"Không thể giải mã tệp ảnh: {Path.GetFileName(filePath)}");
        }

        if (mat.Type() != MatType.CV_8UC3)
        {
            using Mat orig = mat;
            mat = new Mat();
            if (orig.Channels() == 1)
                Cv2.CvtColor(orig, mat, ColorConversionCodes.GRAY2BGR);
            else if (orig.Channels() == 4)
                Cv2.CvtColor(orig, mat, ColorConversionCodes.BGRA2BGR);
            else
                orig.ConvertTo(mat, MatType.CV_8UC3);
        }

        return mat;
    }

    /// <summary>
    /// Reads original image dimensions without decoding full pixel buffers (header-only fast path).
    /// Works instantaneously even on huge images (> 50,000 px).
    /// </summary>
    public static (int Width, int Height) GetImageDimensions(string filePath)
    {
        if (TryReadImageHeader(filePath, out var header))
            return (header.OriginalWidth, header.OriginalHeight);

        using Mat mat = LoadImageBgr(filePath);
        return (mat.Cols, mat.Rows);
    }

    /// <summary>
    /// Reads image header dimensions and EXIF orientation via WIC DelayCreation, with a pure-C#
    /// binary header fallback (PNG/JPEG/BMP/WebP/TIFF) when WIC lacks a codec (e.g. WebP).
    /// </summary>
    public static bool TryReadImageHeader(string filePath, out ImageHeaderInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                FileOptions.SequentialScan);

            if (fs.Length <= 0)
                return false;

            if (TryReadHeaderWithWic(fs, out info))
                return true;

            fs.Position = 0;
            if (TryParseBinaryHeaderDimensions(fs, out int w, out int h) && w > 0 && h > 0)
            {
                info = new ImageHeaderInfo(w, h, w, h, ExifOrientation: 1);
                return true;
            }
        }
        catch
        {
            // Fall through and let caller handle fallback / error reporting
        }

        return false;
    }

    /// <summary>
    /// Computes bounded target display dimensions preserving aspect ratio while keeping RAM & GPU texture size safe.
    /// </summary>
    public static (int DisplayWidth, int DisplayHeight, bool IsDownscaled) ComputeDisplayDimensions(
        int origWidth,
        int origHeight,
        int maxStandardEdge = DefaultMaxStandardDisplayEdge,
        int maxStripEdge = DefaultMaxStripDisplayEdge,
        long maxDisplayPixels = DefaultMaxDisplayPixels)
    {
        if (origWidth <= 0 || origHeight <= 0)
            return (1, 1, false);

        double aspect = Math.Max((double)origWidth / origHeight, (double)origHeight / origWidth);
        int effectiveMaxEdge = aspect >= 3.0 ? maxStripEdge : maxStandardEdge;

        double scaleEdge = Math.Min(1.0, (double)effectiveMaxEdge / Math.Max(origWidth, origHeight));
        double totalPixels = (double)origWidth * origHeight;
        double scalePixels = totalPixels > maxDisplayPixels
            ? Math.Sqrt(maxDisplayPixels / totalPixels)
            : 1.0;

        double scale = Math.Min(scaleEdge, scalePixels);
        if (scale >= 0.999)
            return (origWidth, origHeight, false);

        int dispW = Math.Clamp((int)Math.Round(origWidth * scale), 1, origWidth);
        int dispH = Math.Clamp((int)Math.Round(origHeight * scale), 1, origHeight);
        return (dispW, dispH, dispW < origWidth || dispH < origHeight);
    }

    /// <summary>
    /// Decodes a frozen display-sized WPF BitmapSource while preserving exact OriginalWidth/OriginalHeight.
    /// Uses WIC streaming downscale (DecodePixelWidth/DecodePixelHeight) as primary path so huge images (>50,000 px)
    /// open quickly without full-resolution RAM allocation, with OpenCvSharp fallback for codecs WIC lacks (e.g. WebP).
    /// </summary>
    public static LoadedDisplayImage LoadDisplayImage(string filePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var fi = new FileInfo(filePath);
        if (!fi.Exists)
            throw new FileNotFoundException($"Không tìm thấy tệp ảnh: {filePath}", filePath);
        if (fi.Length == 0)
            throw new InvalidDataException($"Tệp ảnh trống (0 byte): {fi.Name}");

        bool hasHeader = TryReadImageHeader(filePath, out var header);
        cancellationToken.ThrowIfCancellationRequested();

        Exception? wicError = null;
        if (TryDecodeDisplayWithWic(
                filePath,
                header,
                hasHeader,
                cancellationToken,
                out BitmapSource? wicBitmap,
                out int origW,
                out int origH,
                out wicError) &&
            wicBitmap != null)
        {
            return new LoadedDisplayImage
            {
                FilePath = filePath,
                FileLength = fi.Length,
                LastWriteUtc = fi.LastWriteTimeUtc,
                OriginalWidth = origW,
                OriginalHeight = origH,
                DisplayWidth = wicBitmap.PixelWidth,
                DisplayHeight = wicBitmap.PixelHeight,
                Bitmap = wicBitmap,
                EstimatedBytes = EstimateBitmapBytes(wicBitmap),
                DecoderUsed = "WIC"
            };
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (TryDecodeDisplayWithOpenCv(
                filePath,
                fi.Length,
                header,
                hasHeader,
                cancellationToken,
                out BitmapSource? cvBitmap,
                out int cvOrigW,
                out int cvOrigH,
                out Exception? cvError) &&
            cvBitmap != null)
        {
            return new LoadedDisplayImage
            {
                FilePath = filePath,
                FileLength = fi.Length,
                LastWriteUtc = fi.LastWriteTimeUtc,
                OriginalWidth = cvOrigW,
                OriginalHeight = cvOrigH,
                DisplayWidth = cvBitmap.PixelWidth,
                DisplayHeight = cvBitmap.PixelHeight,
                Bitmap = cvBitmap,
                EstimatedBytes = EstimateBitmapBytes(cvBitmap),
                DecoderUsed = "OpenCV"
            };
        }

        Exception? rootCause = cvError ?? wicError;
        string detail = rootCause != null ? $" ({rootCause.Message})" : string.Empty;
        throw new InvalidDataException(
            $"Không thể giải mã tệp ảnh \"{fi.Name}\". Tệp có thể bị hỏng, cắt cụt hoặc dùng định dạng/nén không hỗ trợ{detail}",
            rootCause);
    }

    /// <summary>
    /// Converts a frozen WPF BitmapSource (at display resolution) into a 3-channel CV_8UC3 BGR Mat
    /// for real-time Brightness/Contrast/Gamma LUT adjustments.
    /// </summary>
    public static Mat BitmapSourceToBgrMat(BitmapSource source)
    {
        if (source == null || source.PixelWidth <= 0 || source.PixelHeight <= 0)
            throw new ArgumentException("Ảnh hiển thị trống.", nameof(source));

        BitmapSource bgrSource = source.Format == PixelFormats.Bgr24
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);

        int w = bgrSource.PixelWidth;
        int h = bgrSource.PixelHeight;
        var mat = new Mat(h, w, MatType.CV_8UC3);
        try
        {
            int stride = checked((int)mat.Step());
            int bufferSize = checked(stride * h);
            bgrSource.CopyPixels(Int32Rect.Empty, mat.Data, bufferSize, stride);
            return mat;
        }
        catch
        {
            mat.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Applies Brightness (-100..100), Contrast (25..300%), and Gamma (0.25..3.0) via a fast 256-LUT
    /// without altering the source Mat or image file on disk.
    /// </summary>
    public static BitmapSource RenderDisplayBitmap(Mat sourceBgr, ToneConfig tone)
    {
        if (sourceBgr.Empty())
            throw new ArgumentException("Ảnh đầu vào trống.", nameof(sourceBgr));

        if (tone.IsNeutral)
            return MatBgrToBitmapSource(sourceBgr);

        byte[] lut = new byte[256];
        double contrast = tone.Contrast / 100.0;
        double brightness = tone.Brightness;
        double invGamma = 1.0 / Math.Clamp(tone.Gamma, 0.1, 10.0);

        for (int i = 0; i < 256; i++)
        {
            // Contrast around midpoint 128 + brightness shift
            double v = (i - 128.0) * contrast + 128.0 + brightness;
            v = Math.Clamp(v, 0.0, 255.0);
            // Gamma correction
            double g = Math.Pow(v / 255.0, invGamma) * 255.0;
            lut[i] = (byte)Math.Clamp((int)Math.Round(g), 0, 255);
        }

        using var lutMat = new Mat(1, 256, MatType.CV_8UC1);
        Marshal.Copy(lut, 0, lutMat.Data, 256);

        using var adjusted = new Mat();
        Cv2.LUT(sourceBgr, lutMat, adjusted);
        return MatBgrToBitmapSource(adjusted);
    }

    /// <summary>
    /// Converts a CV_8UC3 BGR Mat into a frozen WPF BitmapSource.
    /// </summary>
    public static BitmapSource MatBgrToBitmapSource(Mat bgrMat)
    {
        Mat? temp = null;
        try
        {
            Mat src = bgrMat;
            if (src.Type() != MatType.CV_8UC3 || !src.IsContinuous())
            {
                temp = new Mat();
                if (src.Channels() == 4)
                    Cv2.CvtColor(src, temp, ColorConversionCodes.BGRA2BGR);
                else if (src.Channels() == 1)
                    Cv2.CvtColor(src, temp, ColorConversionCodes.GRAY2BGR);
                else
                    src.CopyTo(temp);
                src = temp;
            }

            int stride = (int)src.Step();
            int bufferSize = stride * src.Rows;
            var bmp = BitmapSource.Create(
                src.Cols,
                src.Rows,
                96.0,
                96.0,
                PixelFormats.Bgr24,
                null,
                src.Data,
                bufferSize,
                stride);
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            temp?.Dispose();
        }
    }

    /// <summary>
    /// Letterboxes a BGR Mat to (inputWidth, inputHeight), converts BGR->RGB, normalizes /255f,
    /// and packs into float[] in NHWC [1,H,W,3] or NCHW [1,3,H,W] layout.
    /// </summary>
    public static (float[] TensorData, LetterboxInfo Info) PreprocessLetterbox(
        Mat bgrMat,
        int inputWidth,
        int inputHeight,
        bool isNhwc)
    {
        int srcW = bgrMat.Cols;
        int srcH = bgrMat.Rows;

        float scale = Math.Min((float)inputWidth / srcW, (float)inputHeight / srcH);
        int newW = Math.Max(1, (int)Math.Round(srcW * scale));
        int newH = Math.Max(1, (int)Math.Round(srcH * scale));

        int padW = inputWidth - newW;
        int padH = inputHeight - newH;
        int padLeft = padW / 2;
        int padTop = padH / 2;
        int padRight = padW - padLeft;
        int padBottom = padH - padTop;

        using var resized = new Mat();
        Cv2.Resize(bgrMat, resized, new OpenCvSharp.Size(newW, newH), 0, 0, InterpolationFlags.Linear);

        using var padded = new Mat();
        Cv2.CopyMakeBorder(
            resized,
            padded,
            padTop,
            padBottom,
            padLeft,
            padRight,
            BorderTypes.Constant,
            new Scalar(114, 114, 114));

        using var rgb = new Mat();
        Cv2.CvtColor(padded, rgb, ColorConversionCodes.BGR2RGB);

        Mat? contiguous = null;
        try
        {
            Mat srcRgb = rgb;
            if (!srcRgb.IsContinuous())
            {
                contiguous = rgb.Clone();
                srcRgb = contiguous;
            }

            int totalPixels = inputWidth * inputHeight;
            int totalValues = totalPixels * 3;
            byte[] raw = new byte[totalValues];
            Marshal.Copy(srcRgb.Data, raw, 0, totalValues);

            float[] tensor = new float[totalValues];
            const float inv255 = 1.0f / 255.0f;

            if (isNhwc)
            {
                // [1, H, W, 3] RGB / 255.0
                for (int i = 0; i < totalValues; i++)
                    tensor[i] = raw[i] * inv255;
            }
            else
            {
                // [1, 3, H, W] RGB / 255.0
                int plane = totalPixels;
                int plane2 = totalPixels * 2;
                for (int i = 0; i < totalPixels; i++)
                {
                    int idx = i * 3;
                    tensor[i] = raw[idx] * inv255;
                    tensor[plane + i] = raw[idx + 1] * inv255;
                    tensor[plane2 + i] = raw[idx + 2] * inv255;
                }
            }

            var info = new LetterboxInfo
            {
                Scale = scale,
                PadX = padLeft,
                PadY = padTop,
                InputWidth = inputWidth,
                InputHeight = inputHeight,
                SourceWidth = srcW,
                SourceHeight = srcH
            };

            return (tensor, info);
        }
        finally
        {
            contiguous?.Dispose();
        }
    }

    // =========================================================================
    // WIC & OPENCV DOWNSCALED DISPLAY DECODERS
    // =========================================================================

    private static bool TryDecodeDisplayWithWic(
        string filePath,
        ImageHeaderInfo header,
        bool hasHeader,
        CancellationToken ct,
        out BitmapSource? bitmap,
        out int origWidth,
        out int origHeight,
        out Exception? error)
    {
        bitmap = null;
        origWidth = 0;
        origHeight = 0;
        error = null;

        try
        {
            ct.ThrowIfCancellationRequested();

            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 65536,
                FileOptions.SequentialScan);

            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bi.StreamSource = fs;

            bool swapAxes = hasHeader && header.ExifOrientation is 5 or 6 or 7 or 8;
            if (hasHeader)
            {
                var (targetW, targetH, isDownscaled) = ComputeDisplayDimensions(header.OriginalWidth, header.OriginalHeight);
                if (isDownscaled)
                {
                    int rawTargetW = swapAxes ? targetH : targetW;
                    int rawTargetH = swapAxes ? targetW : targetH;

                    if (header.RawWidth >= header.RawHeight)
                    {
                        bi.DecodePixelWidth = Math.Max(1, rawTargetW);
                        if (header.RawHeight * (double)bi.DecodePixelWidth / header.RawWidth < 1.0)
                            bi.DecodePixelHeight = 1;
                    }
                    else
                    {
                        bi.DecodePixelHeight = Math.Max(1, rawTargetH);
                        if (header.RawWidth * (double)bi.DecodePixelHeight / header.RawHeight < 1.0)
                            bi.DecodePixelWidth = 1;
                    }
                }
            }

            bi.EndInit();
            bi.Freeze();

            ct.ThrowIfCancellationRequested();

            BitmapSource result = bi;
            if (hasHeader && header.ExifOrientation is >= 2 and <= 8)
                result = ApplyExifOrientation(bi, header.ExifOrientation);

            if (result.PixelWidth <= 0 || result.PixelHeight <= 0)
            {
                error = new InvalidDataException("Ảnh giải mã có kích thước bằng 0.");
                return false;
            }

            origWidth = hasHeader ? header.OriginalWidth : result.PixelWidth;
            origHeight = hasHeader ? header.OriginalHeight : result.PixelHeight;
            bitmap = result;
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    private static bool TryDecodeDisplayWithOpenCv(
        string filePath,
        long fileLength,
        ImageHeaderInfo header,
        bool hasHeader,
        CancellationToken ct,
        out BitmapSource? bitmap,
        out int origWidth,
        out int origHeight,
        out Exception? error)
    {
        bitmap = null;
        origWidth = 0;
        origHeight = 0;
        error = null;

        try
        {
            ct.ThrowIfCancellationRequested();

            if (fileLength > MaxOpenCvFallbackFileBytes)
            {
                error = new InvalidDataException(
                    $"Tệp quá lớn ({fileLength / (1024 * 1024)} MB) cho bộ giải mã dự phòng OpenCV và hệ thống WIC không hỗ trợ định dạng này.");
                return false;
            }

            string ext = Path.GetExtension(filePath);
            bool isJpeg = ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

            ImreadModes mode = ImreadModes.Color;
            int expectedDivisor = 1;

            if (hasHeader)
            {
                var (targetW, targetH, isDownscaled) = ComputeDisplayDimensions(header.OriginalWidth, header.OriginalHeight);
                if (isJpeg && isDownscaled)
                {
                    double scale = Math.Min((double)targetW / header.OriginalWidth, (double)targetH / header.OriginalHeight);
                    if (scale <= 0.125) { mode = ImreadModes.ReducedColor8; expectedDivisor = 8; }
                    else if (scale <= 0.25) { mode = ImreadModes.ReducedColor4; expectedDivisor = 4; }
                    else if (scale <= 0.5) { mode = ImreadModes.ReducedColor2; expectedDivisor = 2; }
                }

                long estDecodeW = Math.Max(1, header.OriginalWidth / expectedDivisor);
                long estDecodeH = Math.Max(1, header.OriginalHeight / expectedDivisor);
                long estBytes = estDecodeW * estDecodeH * 3L;
                if (estBytes > MaxOpenCvFallbackDecodedBytes)
                {
                    error = new InvalidDataException(
                        $"Ảnh {header.OriginalWidth:N0}×{header.OriginalHeight:N0} px vượt giới hạn giải mã dự phòng của OpenCV khi WIC không hỗ trợ định dạng này.");
                    return false;
                }
            }

            byte[] bytes = File.ReadAllBytes(filePath);
            ct.ThrowIfCancellationRequested();

            using Mat decoded = Cv2.ImDecode(bytes, mode);
            if (decoded.Empty() || decoded.Cols <= 0 || decoded.Rows <= 0)
            {
                error = new InvalidDataException("OpenCV không thể giải mã dữ liệu ảnh.");
                return false;
            }

            origWidth = hasHeader ? header.OriginalWidth : decoded.Cols;
            origHeight = hasHeader ? header.OriginalHeight : decoded.Rows;

            var (dispW, dispH, _) = ComputeDisplayDimensions(origWidth, origHeight);
            ct.ThrowIfCancellationRequested();

            if (decoded.Cols > dispW || decoded.Rows > dispH)
            {
                using var resized = new Mat();
                Cv2.Resize(decoded, resized, new OpenCvSharp.Size(dispW, dispH), 0, 0, InterpolationFlags.Area);
                bitmap = MatBgrToBitmapSource(resized);
            }
            else
            {
                bitmap = MatBgrToBitmapSource(decoded);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    private static BitmapSource ApplyExifOrientation(BitmapSource source, int orientation)
    {
        Transform? transform = orientation switch
        {
            2 => new ScaleTransform(-1, 1),
            3 => new RotateTransform(180),
            4 => new ScaleTransform(1, -1),
            5 => CreateTransformGroup(new ScaleTransform(-1, 1), new RotateTransform(270)),
            6 => new RotateTransform(90),
            7 => CreateTransformGroup(new ScaleTransform(-1, 1), new RotateTransform(90)),
            8 => new RotateTransform(270),
            _ => null
        };

        if (transform == null)
            return source;

        var transformed = new TransformedBitmap(source, transform);
        transformed.Freeze();
        return transformed;
    }

    private static TransformGroup CreateTransformGroup(params Transform[] transforms)
    {
        var g = new TransformGroup();
        foreach (var t in transforms)
            g.Children.Add(t);
        g.Freeze();
        return g;
    }

    private static long EstimateBitmapBytes(BitmapSource bmp)
    {
        int bpp = Math.Max(8, bmp.Format.BitsPerPixel);
        long stride = ((long)bmp.PixelWidth * bpp + 7) / 8;
        return Math.Max(4096, stride * bmp.PixelHeight);
    }

    // =========================================================================
    // HEADER-ONLY DIMENSION PARSERS (WIC + PURE-C# BINARY FALLBACK)
    // =========================================================================

    private static bool TryReadHeaderWithWic(Stream stream, out ImageHeaderInfo info)
    {
        info = default;
        try
        {
            var decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);

            if (decoder.Frames.Count == 0)
                return false;

            BitmapFrame frame = decoder.Frames[0];
            int rawW = frame.PixelWidth;
            int rawH = frame.PixelHeight;
            if (rawW <= 0 || rawH <= 0)
                return false;

            int orientation = 1;
            try
            {
                if (frame.Metadata is BitmapMetadata meta)
                {
                    object? val = TryGetMetadataQuery(meta, "System.Photo.Orientation")
                               ?? TryGetMetadataQuery(meta, "/app1/ifd/{ushort=274}")
                               ?? TryGetMetadataQuery(meta, "/ifd/{ushort=274}");
                    if (val is ushort u && u >= 1 && u <= 8)
                        orientation = u;
                    else if (val is short s && s >= 1 && s <= 8)
                        orientation = s;
                }
            }
            catch
            {
                orientation = 1;
            }

            bool swap = orientation is 5 or 6 or 7 or 8;
            int origW = swap ? rawH : rawW;
            int origH = swap ? rawW : rawH;
            info = new ImageHeaderInfo(origW, origH, rawW, rawH, orientation);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static object? TryGetMetadataQuery(BitmapMetadata meta, string query)
    {
        try
        {
            return meta.ContainsQuery(query) ? meta.GetQuery(query) : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseBinaryHeaderDimensions(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!stream.CanRead || !stream.CanSeek)
            return false;

        Span<byte> head = stackalloc byte[32];
        int read = ReadExactOrLess(stream, head);
        if (read < 10)
            return false;

        // PNG: 89 50 4E 47 0D 0A 1A 0A + IHDR
        if (read >= 24 &&
            head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47 &&
            head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A &&
            head[12] == (byte)'I' && head[13] == (byte)'H' && head[14] == (byte)'D' && head[15] == (byte)'R')
        {
            uint w = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(16, 4));
            uint h = BinaryPrimitives.ReadUInt32BigEndian(head.Slice(20, 4));
            if (w > 0 && w <= int.MaxValue && h > 0 && h <= int.MaxValue)
            {
                width = (int)w;
                height = (int)h;
                return true;
            }
            return false;
        }

        // BMP: "BM"
        if (read >= 26 && head[0] == (byte)'B' && head[1] == (byte)'M')
        {
            int dibSize = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(14, 4));
            if (dibSize >= 40)
            {
                int w = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(18, 4));
                int h = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(22, 4));
                if (w > 0 && h != 0 && h != int.MinValue)
                {
                    width = w;
                    height = Math.Abs(h);
                    return true;
                }
            }
            else if (dibSize == 12 && read >= 22)
            {
                int w = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(18, 2));
                int h = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(20, 2));
                if (w > 0 && h > 0)
                {
                    width = w;
                    height = h;
                    return true;
                }
            }
            return false;
        }

        // WebP: RIFF....WEBP
        if (read >= 30 &&
            head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F' &&
            head[8] == (byte)'W' && head[9] == (byte)'E' && head[10] == (byte)'B' && head[11] == (byte)'P')
        {
            // VP8X (extended)
            if (head[12] == (byte)'V' && head[13] == (byte)'P' && head[14] == (byte)'8' && head[15] == (byte)'X')
            {
                int w = 1 + (head[24] | (head[25] << 8) | (head[26] << 16));
                int h = 1 + (head[27] | (head[28] << 8) | (head[29] << 16));
                if (w > 0 && h > 0)
                {
                    width = w;
                    height = h;
                    return true;
                }
            }
            // VP8L (lossless)
            else if (head[12] == (byte)'V' && head[13] == (byte)'P' && head[14] == (byte)'8' && head[15] == (byte)'L' &&
                     head[20] == 0x2F)
            {
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(21, 4));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                return width > 0 && height > 0;
            }
            // VP8  (lossy)
            else if (head[12] == (byte)'V' && head[13] == (byte)'P' && head[14] == (byte)'8' && head[15] == (byte)' ' &&
                     head[23] == 0x9D && head[24] == 0x01 && head[25] == 0x2A)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(26, 2)) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(head.Slice(28, 2)) & 0x3FFF;
                return width > 0 && height > 0;
            }
            return false;
        }

        // JPEG: FF D8
        if (head[0] == 0xFF && head[1] == 0xD8)
        {
            stream.Position = 2;
            return TryParseJpegSofDimensions(stream, out width, out height);
        }

        return false;
    }

    private static bool TryParseJpegSofDimensions(Stream stream, out int width, out int height)
    {
        width = 0;
        height = 0;
        Span<byte> buf = stackalloc byte[8];

        while (stream.Position < stream.Length)
        {
            int b = stream.ReadByte();
            if (b < 0) return false;
            if (b != 0xFF) continue;

            int marker;
            do
            {
                marker = stream.ReadByte();
                if (marker < 0) return false;
            } while (marker == 0xFF);

            if (marker == 0xD9 || marker == 0xDA) // EOI or SOS
                return false;
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) // Standalone markers
                continue;

            if (ReadExactOrLess(stream, buf.Slice(0, 2)) < 2)
                return false;
            int segLen = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(0, 2));
            if (segLen < 2) return false;

            bool isSof = marker is
                0xC0 or 0xC1 or 0xC2 or 0xC3 or
                0xC5 or 0xC6 or 0xC7 or
                0xC9 or 0xCA or 0xCB or
                0xCD or 0xCE or 0xCF;

            if (isSof)
            {
                if (segLen < 7 || ReadExactOrLess(stream, buf.Slice(0, 5)) < 5)
                    return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(1, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(3, 2));
                return width > 0 && height > 0;
            }

            long nextPos = stream.Position + (segLen - 2);
            if (nextPos > stream.Length) return false;
            stream.Position = nextPos;
        }

        return false;
    }

    private static int ReadExactOrLess(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer.Slice(total));
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
