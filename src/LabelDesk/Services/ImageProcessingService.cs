using System;
using System.IO;
using System.Runtime.InteropServices;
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

public static class ImageProcessingService
{
    /// <summary>
    /// Unicode-safe image loader returning a 3-channel BGR CV_8UC3 Mat.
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
    /// Reads only image dimensions quickly (using OpenCV decode).
    /// </summary>
    public static (int Width, int Height) GetImageDimensions(string filePath)
    {
        using Mat mat = LoadImageBgr(filePath);
        return (mat.Cols, mat.Rows);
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
}
