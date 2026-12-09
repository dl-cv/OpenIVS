using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>
    /// 模块名称：镜像翻转
    /// 镜像翻转：支持水平（左右）与竖直（上下）翻转；仅处理图像并只输出图像。
    /// 输入：image；输出：image；不透传 results。
    /// properties:
    /// - direction: str 翻转方向，仅支持中文："水平"（左右）或 "竖直"（上下），默认 "水平"
    /// </summary>
    public class ImageFlip : BaseModule
    {
        static ImageFlip()
        {
            ModuleRegistry.Register("pre_process/image_flip", typeof(ImageFlip));
            ModuleRegistry.Register("features/image_flip", typeof(ImageFlip));
        }

        public ImageFlip(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            if (images.Count == 0) return new ModuleIO(new List<ModuleImage>(), new JArray());

            string dirStr = "水平";
            if (Properties != null && Properties.TryGetValue("direction", out object v) && v != null)
            {
                dirStr = v.ToString();
            }
            string direction = "horizontal";
            if (dirStr.Contains("竖直") || dirStr.Contains("vertical")) direction = "vertical";

            var outImages = new List<ModuleImage>();

            for (int i = 0; i < images.Count; i++)
            {
                var wrap = images[i];
                if (wrap == null || wrap.ImageObject == null || wrap.ImageObject.Empty()) continue;

                var baseImg = wrap.ImageObject;
                int w = baseImg.Width;
                int h = baseImg.Height;

                double[] A;
                if (direction == "vertical")
                {
                    // 上下翻转：y' = h-1 - y
                    A = new double[] { 1.0, 0.0, 0.0, 0.0, -1.0, h - 1.0 };
                }
                else
                {
                    // 水平翻转：x' = w-1 - x
                    A = new double[] { -1.0, 0.0, w - 1.0, 0.0, 1.0, 0.0 };
                }

                Mat flipped = new Mat();
                try
                {
                    var matA = new Mat(2, 3, MatType.CV_64FC1);
                    matA.Set(0, 0, A[0]); matA.Set(0, 1, A[1]); matA.Set(0, 2, A[2]);
                    matA.Set(1, 0, A[3]); matA.Set(1, 1, A[4]); matA.Set(1, 2, A[5]);
                    Cv2.WarpAffine(baseImg, flipped, matA, new Size(w, h));
                }
                catch
                {
                    FlipMode mode = direction == "vertical" ? FlipMode.X : FlipMode.Y; // OpenCV FlipMode.X is vertical (around x-axis)? No.
                    // FlipMode.X means flip around X-axis -> Vertical flip.
                    // FlipMode.Y means flip around Y-axis -> Horizontal flip.
                    Cv2.Flip(baseImg, flipped, mode);
                }

                var parentState = wrap.TransformState ?? new TransformationState(w, h);
                var childState = parentState.DeriveChild(A, w, h);
                outImages.Add(wrap.DeriveTransform(flipped, childState));
            }

            GetFlowRelations().RegisterImages(outImages);
            // 不透传 results
            return new ModuleIO(outImages, new JArray());
        }
    }

    /// <summary>
    /// 模块名称：固定裁剪
    /// 固定坐标裁剪：按 x,y,w,h 从每张输入图像裁剪，结果透传。
    /// 注册名：features/coordinate_crop
    /// properties:
    /// - x(int), y(int), w(int>=1), h(int>=1)
    /// - reference_image_path(string，可选，仅前端可用，不参与逻辑)
    /// </summary>
    public class CoordinateCrop : BaseModule
    {
        static CoordinateCrop()
        {
            ModuleRegistry.Register("pre_process/coordinate_crop", typeof(CoordinateCrop));
            ModuleRegistry.Register("features/coordinate_crop", typeof(CoordinateCrop));
        }

        public CoordinateCrop(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();

            // 读取属性并规范化
            int x = ReadIntLike("x", 0);
            int y = ReadIntLike("y", 0);
            int w = Math.Max(1, ReadIntLike("w", 100));
            int h = Math.Max(1, ReadIntLike("h", 100));

            var outImages = new List<ModuleImage>();

            for (int i = 0; i < images.Count; i++)
            {
                var wrap = images[i];
                if (wrap == null || wrap.ImageObject == null || wrap.ImageObject.Empty()) continue;
                var baseMat = wrap.ImageObject;
                int W = Math.Max(1, baseMat.Width);
                int H = Math.Max(1, baseMat.Height);

                // clamp 到图像范围
                int x0 = Math.Max(0, Math.Min(W - 1, x));
                int y0 = Math.Max(0, Math.Min(H - 1, y));
                int w0 = Math.Max(1, w);
                int h0 = Math.Max(1, h);

                int x1 = Math.Min(W, x0 + w0);
                int y1 = Math.Min(H, y0 + h0);
                if (x1 <= x0) x1 = Math.Min(W, x0 + 1);
                if (y1 <= y0) y1 = Math.Min(H, y0 + 1);

                int cw = Math.Max(1, x1 - x0);
                int ch = Math.Max(1, y1 - y0);

                var rect = new OpenCvSharp.Rect(x0, y0, cw, ch);
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                var crop = new Mat(baseMat, rect).Clone();

                // 平移矩阵：将裁剪区域左上角移动到 (0,0)
                var trans = new double[] { 1, 0, -x0, 0, 1, -y0 };
                var parentState = wrap.TransformState ?? new TransformationState(W, H);
                var childState = parentState.DeriveChild(trans, cw, ch);
                outImages.Add(wrap.DeriveCrop(crop, childState, uniqueId: wrap.UniqueId));
            }

            GetFlowRelations().RegisterImages(outImages);
            return new ModuleIO(outImages, results);
        }

        private int ReadIntLike(string key, int dv)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                try
                {
                    // 兼容传入为字符串/浮点/整数
                    return Convert.ToInt32(Convert.ToDouble(v));
                }
                catch { return dv; }
            }
            return dv;
        }
    }

    /// <summary>
    /// 模块名称：矩形图像矫正
    /// 按长边水平/垂直矫正，或按固定角度顺时针旋转；不透传 results。
    /// 注册名：pre_process/rect_image_correction
    /// properties:
    /// - correction_mode(string): long_edge/direction，默认 long_edge
    /// - long_edge_orientation(string): horizontal/vertical，默认 horizontal
    /// - rotation_angle(int): 90/180/270，默认 90，方向模式下始终顺时针
    /// - rotate_direction(string): clockwise/counterclockwise，仅长边模式兼容旧流程
    /// </summary>
    public class RectImageCorrection : BaseModule
    {
        static RectImageCorrection()
        {
            ModuleRegistry.Register("pre_process/rect_image_correction", typeof(RectImageCorrection));
        }

        public RectImageCorrection(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            if (images.Count == 0)
            {
                return new ModuleIO(new List<ModuleImage>(), new JArray());
            }

            string direction = NormalizeRotateDirection(ReadStringOrDefault("rotate_direction", "clockwise"));
            bool fixedRotation = ReadStringOrDefault("correction_mode", "long_edge") == "direction";
            bool vertical = ReadStringOrDefault("long_edge_orientation", "horizontal") == "vertical";
            int angle = direction == "counterclockwise" ? 270 : 90;
            if (fixedRotation)
            {
                angle = Convert.ToInt32(ReadStringOrDefault("rotation_angle", "90"));
                if (angle != 90 && angle != 180 && angle != 270)
                    throw new ArgumentException("rotation_angle must be 90, 180 or 270");
            }
            var outImages = new List<ModuleImage>();

            for (int i = 0; i < images.Count; i++)
            {
                var wrap = images[i];
                if (wrap == null)
                {
                    continue;
                }

                var baseMat = wrap.ImageObject;
                if (baseMat == null || baseMat.Empty())
                {
                    outImages.Add(wrap);
                    continue;
                }

                int w = baseMat.Width;
                int h = baseMat.Height;
                if (!fixedRotation && (vertical ? h >= w : w >= h))
                {
                    outImages.Add(wrap);
                    continue;
                }

                double[] A;
                int newW;
                int newH;
                GetRotationAffine(angle, w, h, out A, out newW, out newH);

                var rotated = RotateView(baseMat, angle);
                if (rotated == null || rotated.Empty())
                {
                    rotated?.Dispose();
                    outImages.Add(wrap);
                    continue;
                }

                var parentState = wrap.TransformState ?? new TransformationState(w, h);
                var childState = parentState.DeriveChild(A, newW, newH);
                var child = wrap.DeriveTransform(rotated, childState);
                if (wrap.AffineImage != null && !wrap.AffineImage.Empty())
                    child.AffineImage = RotateView(wrap.AffineImage, angle);
                outImages.Add(child);
            }

            GetFlowRelations().RegisterImages(outImages);
            return new ModuleIO(outImages, new JArray());
        }

        private static string NormalizeRotateDirection(object value)
        {
            string text;
            try
            {
                text = (value == null ? "clockwise" : value.ToString()).Trim().ToLowerInvariant();
            }
            catch
            {
                return "clockwise";
            }

            if (text == "counterclockwise" || text == "ccw" || text == "left"
                || text == "逆时针" || text == "左转")
            {
                return "counterclockwise";
            }
            return "clockwise";
        }

        private static void GetRotationAffine(int angle, int width, int height, out double[] A, out int newWidth, out int newHeight)
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            if (angle == 270)
            {
                // 90 deg counterclockwise: x' = y, y' = w - 1 - x
                A = new double[] { 0.0, 1.0, 0.0, -1.0, 0.0, w - 1.0 };
                newWidth = h;
                newHeight = w;
                return;
            }

            if (angle == 180)
            {
                A = new double[] { -1.0, 0.0, w - 1.0, 0.0, -1.0, h - 1.0 };
                newWidth = w;
                newHeight = h;
                return;
            }

            // 90 deg clockwise: x' = h - 1 - y, y' = x
            A = new double[] { 0.0, -1.0, h - 1.0, 1.0, 0.0, 0.0 };
            newWidth = h;
            newHeight = w;
        }

        private static Mat RotateView(Mat image, int angle)
        {
            var rotated = new Mat();
            var flag = angle == 270 ? RotateFlags.Rotate90Counterclockwise
                : angle == 180 ? RotateFlags.Rotate180 : RotateFlags.Rotate90Clockwise;
            Cv2.Rotate(image, rotated, flag);
            return rotated;
        }
    }

    /// <summary>
    /// 模块名称：按比例缩放
    /// 按比例缩放（scale=2 表示宽高各缩小 2 倍）并透传结果；注册名：pre_process/image_rescale, features/image_rescale
    /// properties: scale(double>0)
    /// </summary>
    public class ImageRescale : BaseModule
    {
        static ImageRescale()
        {
            ModuleRegistry.Register("pre_process/image_rescale", typeof(ImageRescale));
            ModuleRegistry.Register("features/image_rescale", typeof(ImageRescale));
        }

        public ImageRescale(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();
            double scale = ReadDoubleLike("scale", 1.0);
            scale = Math.Max(0.01, Math.Min(10.0, scale));
            var outImages = new List<ModuleImage>();

            foreach (var wrap in images)
            {
                if (wrap == null || wrap.ImageObject == null || wrap.ImageObject.Empty()) continue;
                var baseMat = wrap.ImageObject;
                int W = Math.Max(1, baseMat.Width), H = Math.Max(1, baseMat.Height);
                int tw = Math.Max(1, (int)Math.Round(W / scale));
                int th = Math.Max(1, (int)Math.Round(H / scale));
                var resized = new Mat();
                Cv2.Resize(baseMat, resized, new Size(tw, th));
                var A = new double[] { (double)tw / W, 0, 0, 0, (double)th / H, 0 };
                var parentState = wrap.TransformState ?? new TransformationState(W, H);
                var childState = parentState.DeriveChild(A, tw, th);
                outImages.Add(wrap.DeriveTransform(resized, childState));
            }
            GetFlowRelations().RegisterImages(outImages);
            return new ModuleIO(outImages, results);
        }

        private double ReadDoubleLike(string key, double dv)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                try { return Convert.ToDouble(v); } catch { return dv; }
            }
            return dv;
        }
    }
}
