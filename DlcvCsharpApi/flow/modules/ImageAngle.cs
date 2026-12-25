using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    public class ImageAngle : BaseModule
    {
        static ImageAngle()
        {
            ModuleRegistry.Register("post_process/image_angle", typeof(ImageAngle));
        }

        public ImageAngle(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context) { }

        private static bool IsFiniteNumberToken(JToken token)
        {
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float))
                return false;
            double value = token.Value<double>();
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static double WrapAngleRad(double value)
        {
            return Math.Atan2(Math.Sin(value), Math.Cos(value));
        }

        internal static bool SnapRotatedBbox(JObject detection, double deltaRad, FlowMaskStore maskStore = null)
        {
            if (detection == null || double.IsNaN(deltaRad) || double.IsInfinity(deltaRad) || deltaRad == 0.0)
                return false;
            var bbox = detection["bbox"] as JArray;
            if (bbox == null) return false;
            double c = Math.Cos(Math.Abs(deltaRad));
            double s = Math.Sin(Math.Abs(deltaRad));

            if (bbox.Count == 5)
            {
                for (int i = 0; i < 5; i++)
                    if (!IsFiniteNumberToken(bbox[i])) return false;
                double cx = bbox[0].Value<double>();
                double cy = bbox[1].Value<double>();
                double w = bbox[2].Value<double>();
                double h = bbox[3].Value<double>();
                double ang = bbox[4].Value<double>();
                if (w <= 0.0 || h <= 0.0) return false;
                double newW = w * c + h * s;
                double newH = w * s + h * c;
                detection["bbox"] = new JArray(cx, cy, newW, newH, WrapAngleRad(ang + deltaRad));
                var extraAng = detection["angle"];
                if (IsFiniteNumberToken(extraAng) && extraAng.Value<double>() != -100.0)
                    detection["angle"] = WrapAngleRad(extraAng.Value<double>() + deltaRad);
                SnapDetectionMask(detection, w, h, newW, newH, deltaRad, maskStore);
                return true;
            }

            if (bbox.Count == 4 && detection["with_angle"]?.Type == JTokenType.Boolean && detection["with_angle"].Value<bool>())
            {
                var rawAng = detection["angle"];
                if (!IsFiniteNumberToken(rawAng)) return false;
                double ang = rawAng.Value<double>();
                if (ang == -100.0) return false;
                for (int i = 0; i < 4; i++)
                    if (!IsFiniteNumberToken(bbox[i])) return false;
                double cx = bbox[0].Value<double>();
                double cy = bbox[1].Value<double>();
                double w = bbox[2].Value<double>();
                double h = bbox[3].Value<double>();
                if (w <= 0.0 || h <= 0.0) return false;
                double newW = w * c + h * s;
                double newH = w * s + h * c;
                detection["bbox"] = new JArray(cx, cy, newW, newH);
                detection["angle"] = WrapAngleRad(ang + deltaRad);
                SnapDetectionMask(detection, w, h, newW, newH, deltaRad, maskStore);
                return true;
            }

            if (bbox.Count == 4)
            {
                for (int i = 0; i < 4; i++)
                    if (!IsFiniteNumberToken(bbox[i])) return false;
                double x = bbox[0].Value<double>();
                double y = bbox[1].Value<double>();
                double w = bbox[2].Value<double>();
                double h = bbox[3].Value<double>();
                if (w <= 0.0 || h <= 0.0) return false;
                double cx = x + w * 0.5;
                double cy = y + h * 0.5;
                double newW = w * c + h * s;
                double newH = w * s + h * c;
                double ang = WrapAngleRad(deltaRad);
                detection["bbox"] = new JArray(cx, cy, newW, newH, ang);
                if (detection.ContainsKey("with_angle"))
                    detection["with_angle"] = true;
                if (detection.ContainsKey("angle"))
                    detection["angle"] = ang;
                SnapDetectionMask(detection, w, h, newW, newH, deltaRad, maskStore);
                return true;
            }

            return false;
        }

        private static void SnapDetectionMask(
            JObject detection,
            double oldW,
            double oldH,
            double newW,
            double newH,
            double deltaRad,
            FlowMaskStore maskStore)
        {
            if (detection == null || oldW <= 0.0 || oldH <= 0.0 || newW <= 0.0 || newH <= 0.0) return;
            Mat nativeMask = maskStore?.Read(detection);
            Mat decoded = null;
            try
            {
                Mat src = nativeMask;
                bool cameFromNative = nativeMask != null;
                if (src == null)
                {
                    var rle = detection["mask_rle"];
                    if (rle != null && rle.Type != JTokenType.Null)
                    {
                        decoded = MaskRleUtils.MaskInfoToMat(rle);
                        src = decoded;
                    }
                    else if (detection["mask_array"] != null && detection["mask_array"].Type != JTokenType.Null)
                    {
                        var info = ReturnJson.MaskArrayToMaskInfo(detection["mask_array"]);
                        if (info != null)
                        {
                            decoded = MaskRleUtils.MaskInfoToMat(info);
                            src = decoded;
                        }
                    }
                }
                if (src == null || src.Empty() || src.Width <= 0 || src.Height <= 0) return;

                int outW = Math.Max(1, (int)Math.Round(newW));
                int outH = Math.Max(1, (int)Math.Round(newH));
                double cosD = Math.Cos(deltaRad);
                double sinD = Math.Sin(deltaRad);
                double sxIn = oldW / src.Width;
                double syIn = oldH / src.Height;
                double sxOut = outW / newW;
                double syOut = outH / newH;
                double ox = 0.5 * sxIn - oldW * 0.5;
                double oy = 0.5 * syIn - oldH * 0.5;

                var warped = new Mat();
                bool transferred = false;
                try
                {
                    using (var matrix = new Mat(2, 3, MatType.CV_64FC1))
                    {
                        matrix.Set(0, 0, cosD * sxIn * sxOut);
                        matrix.Set(0, 1, sinD * syIn * sxOut);
                        matrix.Set(0, 2, (cosD * ox + sinD * oy + newW * 0.5) * sxOut - 0.5);
                        matrix.Set(1, 0, -sinD * sxIn * syOut);
                        matrix.Set(1, 1, cosD * syIn * syOut);
                        matrix.Set(1, 2, (-sinD * ox + cosD * oy + newH * 0.5) * syOut - 0.5);
                        Cv2.WarpAffine(src, warped, matrix, new Size(outW, outH),
                            InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.Black);
                    }
                    if (cameFromNative && maskStore != null)
                    {
                        int newId = maskStore.Add(warped);
                        transferred = true;
                        detection["_mask_id"] = newId;
                        detection.Remove("mask_rle");
                        detection.Remove("mask_array");
                    }
                    else
                    {
                        detection["mask_rle"] = MaskRleUtils.MatToMaskInfo(warped);
                        detection.Remove("mask_array");
                    }
                }
                finally
                {
                    if (!transferred) warped.Dispose();
                }
            }
            finally
            {
                decoded?.Dispose();
            }
        }

        private static (string label, double deltaRad) AngleLabelAndDelta(ModuleImage image, int places, double snapThreshold = 0.0)
        {
            if (image?.TransformState == null)
                throw new ArgumentException("获取图像角度需要携带变换状态的图像");
            // 本地运行时用 null 表示未发生变换的单位矩阵。
            var m = image.TransformState.AffineMatrix2x3 ?? new double[] { 1, 0, 0, 0, 1, 0 };
            if (m.Length != 6) throw new ArgumentException("获取图像角度需要有限的 2×3 变换矩阵");
            foreach (double value in m)
                if (double.IsNaN(value) || double.IsInfinity(value))
                    throw new ArgumentException("获取图像角度需要有限的 2×3 变换矩阵");
            double xx = m[0] * m[0] + m[3] * m[3];
            double yy = m[1] * m[1] + m[4] * m[4];
            double xy = m[0] * m[1] + m[3] * m[4];
            double scale = (xx + yy) / 2;
            if (!(scale > 0) || double.IsInfinity(scale) || !(m[0] * m[4] - m[1] * m[3] > 0) ||
                Math.Abs(xx / scale - 1) > 1e-6 || Math.Abs(yy / scale - 1) > 1e-6 || Math.Abs(xy / scale) > 1e-6)
                throw new ArgumentException("获取图像角度仅支持旋转、平移和正等比缩放矩阵");
            // 当前图右轴映回原图；先消除半值附近三角计算噪声，再按阈值吸附与十进制四舍五入。
            double angle = Math.Atan2(m[1], m[0]) * 180 / Math.PI;
            angle = (angle % 360 + 360) % 360;
            decimal valueAngle = decimal.Parse(Math.Round(angle, 12).ToString("F12", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) % 360m;
            double deltaRad = 0.0;
            if (snapThreshold > 0.0)
            {
                decimal thresholdDec = decimal.Parse(Math.Round(snapThreshold, 12).ToString("F12", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
                int sector = (int)decimal.Floor((valueAngle + 22.5m) / 45m);
                decimal target = sector * 45m;
                if (Math.Abs(valueAngle - target) <= thresholdDec)
                {
                    double deltaDeg = (double)(target - valueAngle);
                    if (deltaDeg != 0.0)
                        deltaRad = deltaDeg * Math.PI / 180.0;
                    valueAngle = target % 360m;
                }
            }
            valueAngle = Math.Round(valueAngle, places, MidpointRounding.AwayFromZero) % 360m;
            return (valueAngle.ToString("F" + places, CultureInfo.InvariantCulture), deltaRad);
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();
            int places = 0;
            if (Properties.TryGetValue("decimal_places", out object raw))
            {
                var token = raw == null ? JValue.CreateNull() : JToken.FromObject(raw);
                if (token.Type != JTokenType.Integer || token.Value<long>() < 0 || token.Value<long>() > 2)
                    throw new ArgumentException("小数位数必须是 0～2 的整数");
                places = token.Value<int>();
            }
            double snapThreshold = 0.0;
            if (Properties.TryGetValue("snap_threshold", out object rawSnap))
            {
                var snapToken = rawSnap == null ? JValue.CreateNull() : JToken.FromObject(rawSnap);
                if (snapToken.Type != JTokenType.Integer && snapToken.Type != JTokenType.Float)
                    throw new ArgumentException("角度吸附阈值必须是 0～22.5 的数字");
                snapThreshold = snapToken.Value<double>();
                if (double.IsNaN(snapThreshold) || double.IsInfinity(snapThreshold) || snapThreshold < 0.0 || snapThreshold > 22.5)
                    throw new ArgumentException("角度吸附阈值必须是 0～22.5 的数字");
            }
            var output = new JArray();
            foreach (var token in results)
            {
                var entry = token as JObject;
                var detections = entry?["sample_results"] as JArray;
                if (entry?["type"]?.Type != JTokenType.String || (string)entry["type"] != "local" || detections == null || detections.Count == 0)
                {
                    output.Add(token);
                    continue;
                }
                var index = entry["index"];
                if (index?.Type != JTokenType.Integer || index.Value<long>() < 0 || index.Value<long>() >= images.Count)
                    throw new ArgumentException("获取图像角度：结果 index 无法定位输入图像");
                var (label, deltaRad) = AngleLabelAndDelta(images[index.Value<int>()], places, snapThreshold);
                var copy = (JObject)entry.DeepClone();
                foreach (var detection in (JArray)copy["sample_results"])
                {
                    if (detection is JObject obj)
                    {
                        if (deltaRad != 0.0) SnapRotatedBbox(obj, deltaRad, Context?.Masks);
                        obj["category_name"] = label;
                    }
                }
                if (copy.Property("category_name") != null) copy["category_name"] = label;
                if (deltaRad != 0.0) copy["angle_snap_delta_rad"] = deltaRad;
                output.Add(copy);
            }
            return new ModuleIO(images, output);
        }
    }
}
