using System;
using System.Collections.Generic;
using OpenCvSharp;
using CSharpObjectResult = dlcv_infer_csharp.Utils.CSharpObjectResult;

namespace DlcvDemo2
{
    internal static class DetectionGeometryUtils
    {
        // 纯数字类别没有方向后缀。-1 区分无后缀与明确要求转到 0 度。
        public static int ParseCategoryAngle(string name, out int baseLength)
        {
            int angle = name.EndsWith("270", StringComparison.Ordinal) ? 270
                : name.EndsWith("180", StringComparison.Ordinal) ? 180
                : name.EndsWith("90", StringComparison.Ordinal) ? 90
                : name.EndsWith("0", StringComparison.Ordinal) ? 0 : -1;
            int length = angle < 0 ? 0 : angle == 0 ? 1 : angle == 90 ? 2 : 3;
            baseLength = name.Length - length;
            while (baseLength > 0 && char.IsWhiteSpace(name[baseLength - 1])) baseLength--;
            if (baseLength > 0) return angle;
            baseLength = name.Length;
            return -1;
        }

        private static double ObjectAngle(CSharpObjectResult obj)
        {
            double angle = obj.Angle == -100 && obj.Bbox.Count == 5 ? obj.Bbox[4] : obj.Angle;
            return angle == -100 || double.IsNaN(angle) || double.IsInfinity(angle) ? 0 : angle;
        }

        public static CSharpObjectResult LiftExtractObjectToFull(CSharpObjectResult obj, Rect window)
        {
            if (obj.Bbox == null || obj.Bbox.Count < 4) return obj;
            var bbox = new List<double>(obj.Bbox);
            bbox[0] += window.X;
            bbox[1] += window.Y;
            bool rotated = obj.WithAngle || bbox.Count == 5;
            return new CSharpObjectResult(obj.CategoryId, obj.CategoryName, obj.Score, obj.Area,
                bbox, false, null, true, rotated, rotated ? (float)ObjectAngle(obj) : -100f);
        }

        // 将两条半轴投影到原图，避免构造四角坐标列表。
        public static Rect2d GetAabbFromObject(CSharpObjectResult obj, double[] m = null)
        {
            var b = obj.Bbox;
            if (b == null || b.Count < 4 || !(b[2] > 0 && b[3] > 0) ||
                !(Math.Abs(b[0]) <= double.MaxValue && Math.Abs(b[1]) <= double.MaxValue && b[2] * b[3] <= double.MaxValue))
                return default;
            bool rotated = obj.WithAngle || b.Count == 5;
            if (!rotated && m == null) return new Rect2d(b[0], b[1], b[2], b[3]);
            double angle = rotated ? ObjectAngle(obj) : 0;
            double x = rotated ? b[0] : b[0] + b[2] / 2;
            double y = rotated ? b[1] : b[1] + b[3] / 2;
            double c = angle == 0 ? 1 : Math.Cos(angle), s = angle == 0 ? 0 : Math.Sin(angle);
            if (m != null)
            {
                double cx = m[0] * x + m[1] * y + m[2];
                y = m[3] * x + m[4] * y + m[5];
                x = cx;
                double cos = m[0] * c + m[1] * s;
                s = m[3] * c + m[4] * s;
                c = cos;
            }
            double w = Math.Abs(c) * b[2] + Math.Abs(s) * b[3];
            double h = Math.Abs(s) * b[2] + Math.Abs(c) * b[3];
            return new Rect2d(x - w / 2, y - h / 2, w, h);
        }

        public static Mat CropAndRotate(Mat image, ExtractDetection target, int suffix, out double[] toFull)
        {
            toFull = null;
            var obj = target.ObjectResult;
            var b = obj.Bbox;
            double angle = obj.WithAngle || b.Count == 5 ? ObjectAngle(obj) : 0;
            double padX = Math.Min(32, b[2] * 0.1), padY = Math.Min(32, b[3] * 0.1);
            Mat roi = null;
            try
            {
                if (angle == 0)
                {
                    var box = target.MergeAabb;
                    if (box.X - padX >= image.Width || box.Y - padY >= image.Height ||
                        box.Right + padX <= 0 || box.Bottom + padY <= 0) return new Mat();
                    int left = (int)Math.Max(0, Math.Floor(box.X - padX));
                    int top = (int)Math.Max(0, Math.Floor(box.Y - padY));
                    int right = (int)Math.Min(image.Width, Math.Ceiling(box.Right + padX));
                    int bottom = (int)Math.Min(image.Height, Math.Ceiling(box.Bottom + padY));
                    if (right - left <= 1 || bottom - top <= 1) return new Mat();
                    var rect = new Rect(left, top, right - left, bottom - top);
                    if (suffix <= 0)
                    {
                        toFull = new double[] { 1, 0, left, 0, 1, top };
                        return new Mat(image, rect);
                    }
                    roi = new Mat();
                    using (var view = new Mat(image, rect))
                    {
                        if (suffix == 90)
                        {
                            toFull = new double[] { 0, -1, right, 1, 0, top };
                            Cv2.Rotate(view, roi, RotateFlags.Rotate90Counterclockwise);
                        }
                        else if (suffix == 180)
                        {
                            toFull = new double[] { -1, 0, right, 0, -1, bottom };
                            Cv2.Rotate(view, roi, RotateFlags.Rotate180);
                        }
                        else
                        {
                            toFull = new double[] { 0, 1, left, -1, 0, bottom };
                            Cv2.Rotate(view, roi, RotateFlags.Rotate90Clockwise);
                        }
                    }
                    return roi;
                }

                // 后缀指定绝对方向。把补转并入一次采样，回映射使用框边界坐标。
                if (b[2] + 2 * padX > int.MaxValue || b[3] + 2 * padY > int.MaxValue) return new Mat();
                int turns = suffix < 0 ? 0 : suffix / 90 - (int)Math.Round(angle % (2 * Math.PI) / (Math.PI / 2), MidpointRounding.AwayFromZero);
                double theta = angle + turns * (Math.PI / 2);
                int w = (int)Math.Round(b[2] + 2 * padX, MidpointRounding.AwayFromZero);
                int h = (int)Math.Round(b[3] + 2 * padY, MidpointRounding.AwayFromZero);
                if (w <= 1 || h <= 1 || w > int.MaxValue / h) return new Mat();
                if (turns % 2 != 0) (w, h) = (h, w);
                double c = Math.Cos(theta), s = Math.Sin(theta);
                toFull = new[] { c, -s, b[0] - (c * w - s * h) / 2, s, c, b[1] - (s * w + c * h) / 2 };
                roi = new Mat();
                using (var pixels = new Mat(2, 3, MatType.CV_64FC1))
                {
                    pixels.SetArray(toFull);
                    pixels.Set(0, 2, toFull[2] + (c - s - 1) / 2);
                    pixels.Set(1, 2, toFull[5] + (s + c - 1) / 2);
                    Cv2.WarpAffine(image, roi, pixels, new Size(w, h), InterpolationFlags.Linear | InterpolationFlags.WarpInverseMap);
                }
                return roi;
            }
            catch
            {
                roi?.Dispose();
                throw;
            }
        }

        public static bool TryMapObjectToFull(CSharpObjectResult obj, double[] normToFullAffine, out CSharpObjectResult mapped)
        {
            var box = GetAabbFromObject(obj, normToFullAffine);
            mapped = default;
            if (box.Width <= 0 || box.Height <= 0) return false;
            mapped = new CSharpObjectResult(obj.CategoryId, obj.CategoryName, obj.Score, (float)(box.Width * box.Height),
                new List<double> { box.X, box.Y, box.Width, box.Height }, false, null, true);
            return true;
        }
    }
}
