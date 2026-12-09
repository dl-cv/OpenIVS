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
    /// 模块名称：分类矫正
    /// features/image_rotate_by_cls：根据分类结果对图像做整图旋转，并同步更新旋转框/检测结果的几何与 transform。
    /// 使用场景：上游分类结果给出方向类别（例如 “90/180/270/0” 的自定义名称），且已经存在对应图像的检测/旋转框结果。
    /// 规则：
    /// - 主对：image/result_list 为检测或旋转框结果；
    /// - 额外输入对0（ExtraInputsIn[0]）：result_list 作为分类结果，只用于决定旋转角度，不会在输出中透传；
    /// - 逐对匹配优先级：transform 完全匹配 > index 匹配 > origin_index 匹配；均无则视为 0°；
    /// - 每张图最多匹配一个结果，且仅进行一种变换；
    /// - 若判定应旋转 0°，图像、transform 与检测结果均保持不变。
    ///
    /// properties:
    /// - rotate90_labels: List&lt;string&gt; 对应逆时针旋转 90 度的分类标签集合
    /// - rotate180_labels: List&lt;string&gt; 对应逆时针旋转 180 度的分类标签集合
    /// - rotate270_labels: List&lt;string&gt; 对应逆时针旋转 270 度的分类标签集合
    /// - rotate_affine_img: 存在 AffineImage 时只旋转拉直图，不修改原图、transform 和检测结果
    /// </summary>
    public class ImageRotateByClassification : BaseModule
    {
        static ImageRotateByClassification()
        {
            ModuleRegistry.Register("pre_process/image_rotate_by_cls", typeof(ImageRotateByClassification));
            ModuleRegistry.Register("features/image_rotate_by_cls", typeof(ImageRotateByClassification));
        }

        public ImageRotateByClassification(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        internal static Point2f[] ExtractDetectionCorners(JObject det, string callerTag)
        {
            if (det == null) return null;
            var bboxToken = det["bbox"];
            var bboxArr = bboxToken as JArray;
            if (bboxArr != null)
            {
                if (bboxArr.Count >= 5)
                {
                    try
                    {
                        double cx = bboxArr[0].Value<double>();
                        double cy = bboxArr[1].Value<double>();
                        double rw = bboxArr[2].Value<double>();
                        double rh = bboxArr[3].Value<double>();
                        double ra = bboxArr[4].Value<double>();
                        var rect = new RotatedRect(
                            new Point2f((float)cx, (float)cy),
                            new Size2f((float)rw, (float)rh),
                            (float)(ra * 180.0 / Math.PI));
                        return rect.Points();
                    }
                    catch (Exception ex)
                    {
                        if (GlobalDebug.PrintDebug) GlobalDebug.Log($"[{callerTag}] 解析 rbox bbox 失败: {ex.Message}");
                        return null;
                    }
                }
                if (bboxArr.Count == 4)
                {
                    try
                    {
                        bool withAngle = det["with_angle"]?.Type == JTokenType.Boolean && det["with_angle"].Value<bool>();
                        var angleToken = det["angle"];
                        double angle = (angleToken?.Type == JTokenType.Float || angleToken?.Type == JTokenType.Integer)
                            ? angleToken.Value<double>()
                            : -100.0;
                        if (withAngle && angle != -100.0)
                        {
                            double cx = bboxArr[0].Value<double>();
                            double cy = bboxArr[1].Value<double>();
                            double rw = bboxArr[2].Value<double>();
                            double rh = bboxArr[3].Value<double>();
                            var rect = new RotatedRect(
                                new Point2f((float)cx, (float)cy),
                                new Size2f((float)rw, (float)rh),
                                (float)(angle * 180.0 / Math.PI));
                            return rect.Points();
                        }

                        double x1 = bboxArr[0].Value<double>();
                        double y1 = bboxArr[1].Value<double>();
                        double bw = bboxArr[2].Value<double>();
                        double bh = bboxArr[3].Value<double>();
                        double x2 = x1 + bw;
                        double y2 = y1 + bh;
                        return new[]
                        {
                            new Point2f((float)x1, (float)y1),
                            new Point2f((float)x2, (float)y1),
                            new Point2f((float)x2, (float)y2),
                            new Point2f((float)x1, (float)y2)
                        };
                    }
                    catch (Exception ex)
                    {
                        if (GlobalDebug.PrintDebug) GlobalDebug.Log($"[{callerTag}] 解析 4 元 bbox 失败: {ex.Message}");
                        return null;
                    }
                }
            }
            else if (bboxToken is JObject bboxObj && bboxObj["cx"] != null)
            {
                try
                {
                    double cx = bboxObj.Value<double?>("cx") ?? 0.0;
                    double cy = bboxObj.Value<double?>("cy") ?? 0.0;
                    double rw = bboxObj.Value<double?>("w") ?? 0.0;
                    double rh = bboxObj.Value<double?>("h") ?? 0.0;
                    double ra = bboxObj["angle"] != null
                        ? bboxObj.Value<double?>("angle") ?? 0.0
                        : (bboxObj.Value<double?>("theta") ?? 0.0);
                    var rect = new RotatedRect(
                        new Point2f((float)cx, (float)cy),
                        new Size2f((float)rw, (float)rh),
                        (float)(ra * 180.0 / Math.PI));
                    return rect.Points();
                }
                catch (Exception ex)
                {
                    if (GlobalDebug.PrintDebug) GlobalDebug.Log($"[{callerTag}] 解析 dict rbox bbox 失败: {ex.Message}");
                    return null;
                }
            }
            return null;
        }

        internal static void WriteRefittedRBox(JObject dNew, Point2f[] ptsNew)
        {
            var rr = Cv2.MinAreaRect(ptsNew);
            double nangRad = rr.Angle * Math.PI / 180.0;
            dNew["bbox"] = new JArray(
                (double)rr.Center.X,
                (double)rr.Center.Y,
                (double)rr.Size.Width,
                (double)rr.Size.Height,
                nangRad
            );
            dNew["with_angle"] = true;
            dNew["angle"] = nangRad;
            if (dNew["mask_array"] != null)
            {
                dNew.Remove("mask_array");
            }
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var resultsDet = resultList ?? new JArray();

            if (images.Count == 0)
            {
                // 没有图像时，直接透传检测结果
                return new ModuleIO(new List<ModuleImage>(), new JArray(resultsDet));
            }

            // 读取并标准化标签集合
            var set90 = ToLabelSet(ReadProperty("rotate90_labels"));
            var set180 = ToLabelSet(ReadProperty("rotate180_labels"));
            var set270 = ToLabelSet(ReadProperty("rotate270_labels"));
            bool rotateAffineImage = ReadBoolProperty("rotate_affine_img", true);

            // 从额外输入对0中读取分类结果
            JArray clsResults = new JArray();
            List<ModuleImage> clsImages = null;
            if (ExtraInputsIn != null && ExtraInputsIn.Count > 0 && ExtraInputsIn[0] != null)
            {
                if (ExtraInputsIn[0].ResultList != null) clsResults = ExtraInputsIn[0].ResultList;
                clsImages = ExtraInputsIn[0].ImageList;
            }

            var clsLookup = LookupResults(clsResults, clsImages, allowParent: true);
            var detLookup = LookupResults(resultsDet, images, allowParent: true);

            var outImages = new List<ModuleImage>();
            // 仅记录实际旋转 ImageObject 的新 ImageId 与 TransformationState，用于后续更新检测结果
            var imgNewStates = new Dictionary<int, Tuple<long, TransformationState>>();
            var imgIdToNew = new Dictionary<long, Tuple<long, TransformationState>>();

            for (int i = 0; i < images.Count; i++)
            {
                var wrap = images[i];
                if (wrap == null || wrap.GetImage() == null || wrap.GetImage().Empty())
                {
                    continue;
                }

                var baseImg = wrap.GetImage();
                int w = baseImg.Width;
                int h = baseImg.Height;

                string label = clsLookup.Top1Label(wrap, targetIndex: i)
                    ?? detLookup.Top1Label(wrap, targetIndex: i);

                int angleCcw = 0;
                if (!string.IsNullOrEmpty(label))
                {
                    string key = label.Trim();
                    if (set90.Contains(key))
                    {
                        angleCcw = 90;
                    }
                    else if (set180.Contains(key))
                    {
                        angleCcw = 180;
                    }
                    else if (set270.Contains(key))
                    {
                        angleCcw = 270;
                    }
                }

                if (GlobalDebug.PrintDebug)
                {
                    GlobalDebug.Log($"[ImageRotateByClassification] 每张图的识别结果: {label ?? "null"}, 旋转角度: {angleCcw}");
                }

                if (angleCcw % 360 == 0)
                {
                    // 角度为 0：图像、transform 与检测结果全部保持不变
                    outImages.Add(wrap);
                    continue;
                }

                if (rotateAffineImage && wrap.AffineImage != null && !wrap.AffineImage.Empty())
                {
                    Mat rotatedAffine = RotateRightAngleCcw(wrap.AffineImage, angleCcw);
                    if (rotatedAffine == null || rotatedAffine.Empty())
                    {
                        outImages.Add(wrap);
                        continue;
                    }

                    var affineState = wrap.TransformState != null
                        ? wrap.TransformState.Clone()
                        : new TransformationState(w, h);
                    var affineChild = wrap.DeriveTransform(baseImg, affineState, copySlidingMeta: true);
                    affineChild.AffineImage = rotatedAffine;
                    outImages.Add(affineChild);
                    // 只旋转 AffineImage，不记录新几何状态，确保原检测结果原样透传
                    continue;
                }

                double[] A;
                int newW, newH;
                GetRotationAffineCcwDeg(angleCcw, w, h, out A, out newW, out newH);

                Mat rotated = null;
                try
                {
                    var matA = new Mat(2, 3, MatType.CV_64FC1);
                    matA.Set(0, 0, A[0]);
                    matA.Set(0, 1, A[1]);
                    matA.Set(0, 2, A[2]);
                    matA.Set(1, 0, A[3]);
                    matA.Set(1, 1, A[4]);
                    matA.Set(1, 2, A[5]);
                    rotated = new Mat();
                    Cv2.WarpAffine(baseImg, rotated, matA, new Size(newW, newH));
                }
                catch
                {
                    rotated = new Mat();
                    int a = ((angleCcw % 360) + 360) % 360;
                    if (a == 90)
                    {
                        Cv2.Rotate(baseImg, rotated, RotateFlags.Rotate90Counterclockwise);
                    }
                    else if (a == 180)
                    {
                        Cv2.Rotate(baseImg, rotated, RotateFlags.Rotate180);
                    }
                    else
                    {
                        Cv2.Rotate(baseImg, rotated, RotateFlags.Rotate90Clockwise);
                    }
                }

                if (rotated == null || rotated.Empty())
                {
                    outImages.Add(wrap);
                    var keepState = wrap.TransformState != null ? wrap.TransformState.Clone() : new TransformationState(w, h);
                    var keepInfo = Tuple.Create(wrap.ImageId, keepState);
                    imgNewStates[i] = keepInfo;
                    if (wrap.ImageId > 0) imgIdToNew[wrap.ImageId] = keepInfo;
                    continue;
                }

                var parentState = wrap.TransformState ?? new TransformationState(w, h);
                var childState = parentState.DeriveChild(A, newW, newH);
                var child = wrap.DeriveTransform(rotated, childState);
                outImages.Add(child);
                var rotatedInfo = Tuple.Create(child.ImageId, childState);
                imgNewStates[i] = rotatedInfo;
                if (wrap.ImageId > 0) imgIdToNew[wrap.ImageId] = rotatedInfo;
            }

            GetFlowRelations().RegisterImages(outImages);

            // 若没有任何图像发生主图旋转，直接透传检测结果
            if (imgNewStates.Count == 0)
            {
                return new ModuleIO(outImages, resultsDet);
            }

            // 根据旋转后的 TransformationState 更新检测/旋转框结果
            var matcher = MatchChannel(images);
            bool anyId = matcher.HasAnyIdMatch(resultsDet);
            var outResults = new JArray();
            foreach (var token in resultsDet)
            {
                var res = token as JObject;
                if (res == null || !FlowIndex.IsLocalEntry(res))
                {
                    outResults.Add(token);
                    continue;
                }

                Tuple<long, TransformationState> newInfo = null;
                long eid = FlowIndex.ParsePositiveImageId(res["image_id"]);
                if (eid > 0 && imgIdToNew.TryGetValue(eid, out var byIdInfo))
                {
                    newInfo = byIdInfo;
                }
                else
                {
                    int pos = matcher.MatchPos(res, strictId: matcher.IsFilteredOther(res, anyId), foldIndices: true);
                    if (pos >= 0 && imgNewStates.TryGetValue(matcher.SourcePositions[pos], out var byPosInfo))
                    {
                        newInfo = byPosInfo;
                    }
                }
                if (newInfo == null)
                {
                    outResults.Add(res);
                    continue;
                }

                var oldTransform = res["transform"] as JObject;
                var childState = newInfo.Item2;
                var T_o2n = ForwardMatrixFromState(childState);

                var newRes = (JObject)res.DeepClone();
                newRes["transform"] = childState != null ? JObject.FromObject(childState.ToDict()) : null;
                if (newInfo.Item1 > 0)
                {
                    newRes["image_id"] = newInfo.Item1;
                }

                var oldDets = res["sample_results"] as JArray;
                var newDets = new JArray();

                if (oldDets != null)
                {
                    foreach (var dToken in oldDets)
                    {
                        var d = dToken as JObject;
                        if (d == null)
                        {
                            newDets.Add(dToken);
                            continue;
                        }

                        var dNew = (JObject)d.DeepClone();
                        Point2f[] ptsCrop = ExtractDetectionCorners(d, "ImageRotateByClassification");

                        if (ptsCrop != null && oldTransform != null)
                        {
                            try
                            {
                                // 1. 先从当前图坐标映射回原图坐标
                                var ptsOrig = MapPointsToOriginal(oldTransform, ptsCrop);

                                // 2. 再从原图映射到矫正后的新图坐标
                                var ptsNew = TransformPoints3x3(T_o2n, ptsOrig);

                                // 3. 使用最小外接矩形重新拟合旋转框并同步 with_angle/angle
                                WriteRefittedRBox(dNew, ptsNew);
                            }
                            catch (Exception ex)
                            {
                                if (GlobalDebug.PrintDebug)
                                {
                                    GlobalDebug.Log("[ImageRotateByClassification] 更新检测 bbox 失败，保留原值: " + ex.Message);
                                }
                            }
                        }

                        newDets.Add(dNew);
                    }
                }

                newRes["sample_results"] = newDets;
                outResults.Add(newRes);
            }

            // 输出：矫正后的图像与更新后的检测/旋转框结果；分类结果仅作为输入参与计算，不会出现在输出中
            return new ModuleIO(outImages, outResults);
        }

        private static Mat RotateRightAngleCcw(Mat source, int angleCcw)
        {
            if (source == null || source.Empty()) return null;

            var rotated = new Mat();
            try
            {
                int angle = ((angleCcw % 360) + 360) % 360;
                if (angle == 90)
                {
                    Cv2.Rotate(source, rotated, RotateFlags.Rotate90Counterclockwise);
                }
                else if (angle == 180)
                {
                    Cv2.Rotate(source, rotated, RotateFlags.Rotate180);
                }
                else if (angle == 270)
                {
                    Cv2.Rotate(source, rotated, RotateFlags.Rotate90Clockwise);
                }
                else
                {
                    rotated.Dispose();
                    return null;
                }
                return rotated;
            }
            catch
            {
                rotated.Dispose();
                return null;
            }
        }

        private bool ReadBoolProperty(string key, bool defaultValue)
        {
            object raw = ReadProperty(key);
            if (raw == null) return defaultValue;
            try
            {
                if (raw is bool value) return value;
                if (raw is string text)
                {
                    if (bool.TryParse(text, out bool parsedBool)) return parsedBool;
                    if (int.TryParse(text, out int parsedInt)) return parsedInt != 0;
                }
                return Convert.ToBoolean(raw);
            }
            catch
            {
                return defaultValue;
            }
        }

        private object ReadProperty(string key)
        {
            if (Properties == null || string.IsNullOrEmpty(key))
            {
                return null;
            }
            if (!Properties.TryGetValue(key, out object v) || v == null)
            {
                return null;
            }
            return v;
        }

        private static HashSet<string> ToLabelSet(object v)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (v == null)
            {
                return set;
            }

            try
            {
                var enumerable = v as System.Collections.IEnumerable;
                if (!(v is string) && enumerable != null)
                {
                    foreach (var item in enumerable)
                    {
                        if (item == null) continue;
                        string s = item.ToString();
                        if (string.IsNullOrWhiteSpace(s)) continue;
                        set.Add(s.Trim());
                    }
                    return set;
                }

                string str = v as string;
                if (!string.IsNullOrEmpty(str))
                {
                    string s = str.Trim();
                    if (s.Length == 0) return set;
                    string[] seps = new string[] { "，", ",", ";", "；", "|", "/" };
                    foreach (var sep in seps)
                    {
                        s = s.Replace(sep, " ");
                    }
                    var parts = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var p in parts)
                    {
                        string ps = p.Trim();
                        if (ps.Length > 0) set.Add(ps);
                    }
                }
            }
            catch
            {
            }

            return set;
        }

        private static void GetRotationAffineCcwDeg(int angle, int width, int height, out double[] A, out int newWidth, out int newHeight)
        {
            int w = width;
            int h = height;
            int a = ((angle % 360) + 360) % 360;

            if (a == 0)
            {
                A = new double[] { 1.0, 0.0, 0.0, 0.0, 1.0, 0.0 };
                newWidth = w;
                newHeight = h;
                return;
            }
            if (a == 90)
            {
                // 逆时针 90：x' = y; y' = w-1 - x
                A = new double[] { 0.0, 1.0, 0.0, -1.0, 0.0, w - 1.0 };
                newWidth = h;
                newHeight = w;
                return;
            }
            if (a == 180)
            {
                // 180：x' = w-1 - x; y' = h-1 - y
                A = new double[] { -1.0, 0.0, w - 1.0, 0.0, -1.0, h - 1.0 };
                newWidth = w;
                newHeight = h;
                return;
            }
            // 270：逆时针 270 等同于顺时针 90，x' = h-1 - y; y' = x
            A = new double[] { 0.0, -1.0, h - 1.0, 1.0, 0.0, 0.0 };
            newWidth = h;
            newHeight = w;
        }

        /// <summary>
        /// 将当前 TransformationState 转换为原图 -> 当前图像的 3x3 仿射矩阵。
        /// 在 C# 版本中，AffineMatrix2x3 直接表示原图 -> 当前图，因此这里只需升维到 3x3。
        /// </summary>
        private static double[] ForwardMatrixFromState(TransformationState st)
        {
            if (st == null || st.AffineMatrix2x3 == null || st.AffineMatrix2x3.Length != 6)
            {
                // 单位矩阵
                return new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            }
            return TransformationState.To3x3(st.AffineMatrix2x3);
        }

        /// <summary>
        /// 将当前图像坐标系下的点映射回原图坐标（使用 transform 中的 crop_box + affine）。
        /// 等价于 Python 中 RBoxAngleCorrection._map_points_to_original。
        /// </summary>
        internal static Point2f[] MapPointsToOriginal(JObject transformObj, Point2f[] pts)
        {
            if (transformObj == null || pts == null || pts.Length == 0)
            {
                return pts;
            }

            try
            {
                // 读取 crop_box
                int x0 = 0, y0 = 0;
                var crop = transformObj["crop_box"] as JArray;
                if (crop != null && crop.Count >= 2)
                {
                    x0 = crop[0].Value<int>();
                    y0 = crop[1].Value<int>();
                }

                // 读取 2x3 仿射矩阵（支持 affine_2x3 或 affine_matrix 两种形式）
                double[] a2x3 = null;
                var flat = transformObj["affine_2x3"] as JArray;
                if (flat != null && flat.Count >= 6)
                {
                    a2x3 = new double[6];
                    for (int i = 0; i < 6; i++)
                    {
                        a2x3[i] = flat[i].Value<double>();
                    }
                }
                else
                {
                    var mat = transformObj["affine_matrix"] as JArray;
                    if (mat != null && mat.Count >= 2)
                    {
                        var row0 = mat[0] as JArray;
                        var row1 = mat[1] as JArray;
                        if (row0 != null && row0.Count >= 3 && row1 != null && row1.Count >= 3)
                        {
                            a2x3 = new double[]
                            {
                                row0[0].Value<double>(), row0[1].Value<double>(), row0[2].Value<double>(),
                                row1[0].Value<double>(), row1[1].Value<double>(), row1[2].Value<double>()
                            };
                        }
                    }
                }

                if (a2x3 == null || a2x3.Length != 6)
                {
                    return pts;
                }

                // 计算逆矩阵：当前图 -> ROI
                double[] inv = TransformationState.Inverse2x3(a2x3);
                var outPts = new Point2f[pts.Length];
                for (int i = 0; i < pts.Length; i++)
                {
                    double x = pts[i].X;
                    double y = pts[i].Y;
                    double rx = inv[0] * x + inv[1] * y + inv[2];
                    double ry = inv[3] * x + inv[4] * y + inv[5];
                    outPts[i] = new Point2f((float)(rx + x0), (float)(ry + y0));
                }
                return outPts;
            }
            catch
            {
                return pts;
            }
        }

        /// <summary>
        /// 使用 3x3 仿射矩阵变换点集：P_new = T * P_orig。
        /// </summary>
        private static Point2f[] TransformPoints3x3(double[] T, Point2f[] pts)
        {
            if (T == null || T.Length != 9 || pts == null || pts.Length == 0)
            {
                return pts;
            }

            var outPts = new Point2f[pts.Length];
            for (int i = 0; i < pts.Length; i++)
            {
                double x = pts[i].X;
                double y = pts[i].Y;
                double nx = T[0] * x + T[1] * y + T[2];
                double ny = T[3] * x + T[4] * y + T[5];
                double w = T[6] * x + T[7] * y + T[8];
                if (Math.Abs(w) < 1e-8) w = 1.0;
                outPts[i] = new Point2f((float)(nx / w), (float)(ny / w));
            }
            return outPts;
        }
    }
}
