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

        internal static bool SnapRotatedBbox(JObject detection, double deltaRad, FlowMaskStore maskStore)
        {
            if (deltaRad == 0.0 || double.IsNaN(deltaRad) || double.IsInfinity(deltaRad) ||
                !(detection?["bbox"] is JArray bbox) || (bbox.Count != 4 && bbox.Count != 5))
                return false;
            for (int i = 0; i < bbox.Count; i++)
                if (!IsFiniteNumberToken(bbox[i])) return false;

            double x = bbox[0].Value<double>(), y = bbox[1].Value<double>();
            double w = bbox[2].Value<double>(), h = bbox[3].Value<double>();
            if (w <= 0.0 || h <= 0.0) return false;
            double cos = Math.Cos(deltaRad), sin = Math.Sin(deltaRad);
            double newW = w * Math.Abs(cos) + h * Math.Abs(sin);
            double newH = w * Math.Abs(sin) + h * Math.Abs(cos);
            if (double.IsInfinity(newW) || double.IsInfinity(newH)) return false;
            var angle = detection["angle"];
            if (bbox.Count == 5)
            {
                detection["bbox"] = new JArray(x, y, newW, newH, WrapAngleRad(bbox[4].Value<double>() + deltaRad));
                if (IsFiniteNumberToken(angle) && angle.Value<double>() != -100.0)
                    detection["angle"] = WrapAngleRad(angle.Value<double>() + deltaRad);
            }
            else if (detection["with_angle"]?.Type == JTokenType.Boolean && detection["with_angle"].Value<bool>())
            {
                if (!IsFiniteNumberToken(angle) || angle.Value<double>() == -100.0) return false;
                detection["bbox"] = new JArray(x, y, newW, newH);
                detection["angle"] = WrapAngleRad(angle.Value<double>() + deltaRad);
            }
            else
            {
                double snapped = WrapAngleRad(deltaRad);
                detection["bbox"] = new JArray(x + w * 0.5, y + h * 0.5, newW, newH, snapped);
                if (detection.ContainsKey("with_angle")) detection["with_angle"] = true;
                if (angle != null) detection["angle"] = snapped;
            }

            var native = maskStore?.Read(detection);
            if (native == null && !ResultFilterRegion.HasMask(detection)) return true;
            if (newW > int.MaxValue || newH > int.MaxValue) return true;
            int outW = Math.Max(1, (int)Math.Round(newW, MidpointRounding.AwayFromZero));
            int outH = Math.Max(1, (int)Math.Round(newH, MidpointRounding.AwayFromZero));
            if ((long)outW * outH > int.MaxValue) return true;
            using (var decoded = native == null ? ReturnJson.DecodeLocalMask(detection) : null)
            {
                var src = native ?? decoded;
                if (src == null || src.Empty()) return true;
                // 在两个掩膜的像素中心之间映射，局部坐标系转动的方向与框角增量相反。
                double sx = w / src.Width, sy = h / src.Height;
                double ox = (sx - w) * 0.5, oy = (sy - h) * 0.5;
                double scaleX = outW / newW, scaleY = outH / newH;
                var warped = new Mat();
                try
                {
                    using (var matrix = new Mat(2, 3, MatType.CV_64FC1))
                    {
                        matrix.Set(0, 0, cos * sx * scaleX);
                        matrix.Set(0, 1, sin * sy * scaleX);
                        matrix.Set(0, 2, (cos * ox + sin * oy) * scaleX + (outW - 1) * 0.5);
                        matrix.Set(1, 0, -sin * sx * scaleY);
                        matrix.Set(1, 1, cos * sy * scaleY);
                        matrix.Set(1, 2, (-sin * ox + cos * oy) * scaleY + (outH - 1) * 0.5);
                        Cv2.WarpAffine(src, warped, matrix, new Size(outW, outH), InterpolationFlags.Nearest);
                    }
                    if (native != null)
                    {
                        int id = maskStore.Add(warped);
                        warped = null; // 生命周期交给流程上下文。
                        detection["_mask_id"] = id;
                        detection.Remove("mask_rle");
                    }
                    else detection["mask_rle"] = MaskRleUtils.MatToMaskInfo(warped);
                    detection.Remove("mask_array");
                }
                finally { warped?.Dispose(); }
            }
            return true;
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
