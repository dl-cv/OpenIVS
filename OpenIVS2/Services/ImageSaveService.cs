using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using OpenIVS2.Models;

namespace OpenIVS2.Services
{
    public sealed class ImageSaveService
    {
        internal const int VisualizationBaseJpegQuality = 80;
        internal const int VisualizationOutputJpegQuality = 95;
        private const int ImwriteJpegSamplingFactor = 7;
        private const int ImwriteJpegSamplingFactor444 = 0x111111;

        public List<string> SaveCycle(
            AppSettings settings,
            bool ok,
            Dictionary<string, BitmapSource> images,
            Dictionary<string, BitmapSource> visualizations)
        {
            var paths = new List<string>();
            if (settings == null || images == null) return paths;
            if ((ok && !settings.SaveOkImages) || (!ok && !settings.SaveNgImages)) return paths;
            var status = ok ? "OK" : "NG";
            var directory = Path.Combine(settings.SaveDirectory, DateTime.Now.ToString("yyyyMMdd"), status);
            Directory.CreateDirectory(directory);
            var stamp = DateTime.Now.ToString("HHmmss_fff");
            foreach (var pair in images)
            {
                var slot = pair.Key.StartsWith("WIN_", StringComparison.OrdinalIgnoreCase) ? pair.Key.Substring(4) : pair.Key;
                var extension = NormalizeExtension(settings.ImageFormat);
                var path = Path.Combine(directory, stamp + "_" + slot + "_" + status + "." + extension);
                using (var stream = File.Create(path))
                {
                    var encoder = CreateEncoder(extension, settings.JpegQuality);
                    encoder.Frames.Add(BitmapFrame.Create(pair.Value));
                    encoder.Save(stream);
                }
                paths.Add(path);
                if (settings.SaveVisualizationImages && visualizations != null)
                {
                    BitmapSource visualization;
                    if (visualizations.TryGetValue(slot, out visualization) && visualization != null)
                    {
                        var visualizationExtension = NormalizeVisualizationExtension(settings.VisualizationImageFormat);
                        var visualizationPath = Path.Combine(directory,
                            stamp + "_" + slot + "_" + status + "_vis." + visualizationExtension);
                        if (visualizationExtension == "jpg")
                        {
                            var jpgBytes = EncodeJpeg444(visualization, VisualizationOutputJpegQuality);
                            File.WriteAllBytes(visualizationPath, jpgBytes);
                        }
                        else
                        {
                            using (var stream = File.Create(visualizationPath))
                            {
                                var encoder = CreateEncoder(visualizationExtension, settings.JpegQuality);
                                encoder.Frames.Add(BitmapFrame.Create(visualization));
                                encoder.Save(stream);
                            }
                        }
                        paths.Add(visualizationPath);
                    }
                }
            }
            return paths;
        }

        internal static BitmapSource PrecompressBaseJpeg(BitmapSource source, int quality = VisualizationBaseJpegQuality)
        {
            if (source == null) return null;
            int clampedQuality = Math.Max(1, Math.Min(100, quality));
            using (var bgr = BitmapSourceToBgrMat(source))
            {
                byte[] jpgBytes;
                if (!Cv2.ImEncode(".jpg", bgr, out jpgBytes, new[] { (int)ImwriteFlags.JpegQuality, clampedQuality }) ||
                    jpgBytes == null || jpgBytes.Length == 0)
                {
                    throw new InvalidOperationException("底图 JPEG 预压缩失败。");
                }
                using (var decoded = Cv2.ImDecode(jpgBytes, ImreadModes.Color))
                {
                    if (decoded == null || decoded.Empty())
                        throw new InvalidOperationException("底图 JPEG 预压缩解码失败。");
                    return BgrMatToBitmapSource(decoded);
                }
            }
        }

        internal static byte[] EncodeJpeg444(BitmapSource source, int quality = VisualizationOutputJpegQuality)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            int clampedQuality = Math.Max(1, Math.Min(100, quality));
            using (var bgr = BitmapSourceToBgrMat(source))
            {
                byte[] jpgBytes;
                if (!Cv2.ImEncode(".jpg", bgr, out jpgBytes, new[]
                    {
                        (int)ImwriteFlags.JpegQuality, clampedQuality,
                        ImwriteJpegSamplingFactor, ImwriteJpegSamplingFactor444
                    }) || jpgBytes == null || jpgBytes.Length == 0)
                {
                    throw new InvalidOperationException("可视化图像 JPEG 4:4:4 编码失败。");
                }
                return jpgBytes;
            }
        }

        private static Mat BitmapSourceToBgrMat(BitmapSource source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            int width = source.PixelWidth;
            int height = source.PixelHeight;
            if (width <= 0 || height <= 0)
                throw new ArgumentException("图像尺寸无效。", nameof(source));

            BitmapSource bgrSource = source.Format == PixelFormats.Bgr24
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);

            int rowBytes = checked(width * 3);
            var mat = new Mat(height, width, MatType.CV_8UC3);
            try
            {
                long step = mat.Step();
                if (mat.IsContinuous() && step == rowBytes && (long)rowBytes * height <= int.MaxValue)
                {
                    bgrSource.CopyPixels(Int32Rect.Empty, mat.Data, rowBytes * height, rowBytes);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        var rowPtr = IntPtr.Add(mat.Data, checked((int)(y * step)));
                        bgrSource.CopyPixels(new Int32Rect(0, y, width, 1), rowPtr, rowBytes, rowBytes);
                    }
                }
                return mat;
            }
            catch
            {
                mat.Dispose();
                throw;
            }
        }

        private static BitmapSource BgrMatToBitmapSource(Mat mat)
        {
            if (mat == null || mat.Empty())
                throw new ArgumentException("图像数据为空。", nameof(mat));
            Mat bgr = mat;
            Mat converted = null;
            try
            {
                if (mat.Type() != MatType.CV_8UC3)
                {
                    converted = new Mat();
                    if (mat.Channels() == 1)
                        Cv2.CvtColor(mat, converted, ColorConversionCodes.GRAY2BGR);
                    else if (mat.Channels() == 4)
                        Cv2.CvtColor(mat, converted, ColorConversionCodes.BGRA2BGR);
                    else
                        throw new NotSupportedException("不支持的图像通道格式：" + mat.Type());
                    bgr = converted;
                }

                long step = bgr.Step();
                long totalBytes = checked(step * bgr.Height);
                if (totalBytes > int.MaxValue || step > int.MaxValue)
                    throw new NotSupportedException("图像尺寸超出 BitmapSource 缓冲区限制。");

                var bitmap = BitmapSource.Create(
                    bgr.Width,
                    bgr.Height,
                    96,
                    96,
                    PixelFormats.Bgr24,
                    null,
                    bgr.Data,
                    (int)totalBytes,
                    (int)step);
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                converted?.Dispose();
            }
        }

        private static string NormalizeExtension(string format)
        {
            var value = (format ?? "PNG").Trim().ToUpperInvariant();
            if (value == "JPG" || value == "JPEG") return "jpg";
            if (value == "BMP") return "bmp";
            return "png";
        }

        private static BitmapEncoder CreateEncoder(string extension, int quality)
        {
            if (extension == "jpg") return new JpegBitmapEncoder { QualityLevel = Math.Max(1, Math.Min(100, quality)) };
            if (extension == "bmp") return new BmpBitmapEncoder();
            return new PngBitmapEncoder();
        }

        internal static string NormalizeVisualizationExtension(string format)
        {
            var value = (format ?? "JPG").Trim().ToUpperInvariant();
            return value == "PNG" ? "png" : "jpg";
        }
    }
}
