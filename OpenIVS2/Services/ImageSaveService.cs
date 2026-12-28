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
        private const int ImwriteJpegSamplingFactor = 7;
        private const int JpegSampling444 = 0x111111;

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
                            File.WriteAllBytes(visualizationPath, EncodeJpeg(visualization,
                                (int)ImwriteFlags.JpegQuality, 95, ImwriteJpegSamplingFactor, JpegSampling444));
                        }
                        else using (var stream = File.Create(visualizationPath))
                        {
                            var encoder = CreateEncoder(visualizationExtension, settings.JpegQuality);
                            encoder.Frames.Add(BitmapFrame.Create(visualization));
                            encoder.Save(stream);
                        }
                        paths.Add(visualizationPath);
                    }
                }
            }
            return paths;
        }

        internal static BitmapSource PrecompressBaseJpeg(BitmapSource source)
        {
            var jpeg = EncodeJpeg(source, (int)ImwriteFlags.JpegQuality, 80);
            using (var decoded = Cv2.ImDecode(jpeg, ImreadModes.Color))
            {
                if (decoded.Empty()) throw new InvalidOperationException("底图 JPEG 解码失败。");
                int stride = checked((int)decoded.Step());
                var result = BitmapSource.Create(decoded.Width, decoded.Height, 96, 96, PixelFormats.Bgr24,
                    null, decoded.Data, checked(stride * decoded.Height), stride);
                result.Freeze();
                return result;
            }
        }

        private static byte[] EncodeJpeg(BitmapSource source, params int[] parameters)
        {
            if (source.Format != PixelFormats.Bgr24)
                source = new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);

            using (var bgr = new Mat(source.PixelHeight, source.PixelWidth, MatType.CV_8UC3))
            {
                int stride = checked((int)bgr.Step());
                source.CopyPixels(Int32Rect.Empty, bgr.Data, checked(stride * bgr.Height), stride);
                if (!Cv2.ImEncode(".jpg", bgr, out var jpeg, parameters) || jpeg == null || jpeg.Length == 0)
                    throw new InvalidOperationException("JPEG 编码失败。");
                return jpeg;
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
