using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>
    /// 模块名称：掩码转最小外接矩
    /// 根据 2D mask 生成最小外接矩旋转框（le90），替换原 bbox；image 透传。
    /// </summary>
    public class MaskToRBox : BaseModule
    {
        static MaskToRBox()
        {
            ModuleRegistry.Register("post_process/mask_to_rbox", typeof(MaskToRBox));
            ModuleRegistry.Register("features/mask_to_rbox", typeof(MaskToRBox));
        }

        public MaskToRBox(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        private sealed class MaskRBoxWorkItem
        {
            public int EntrySlot;
            public JObject Det;
            public float Bx;
            public float By;
            public Mat Native;
            public JToken MaskInfo;
            public bool Valid;
            public RotatedRect Rect;
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList == null ? new JArray() : Context.OwnsResults ? resultList : (JArray)resultList.DeepClone();
            var outResults = new JArray();
            var hasEntryDets = new bool[results.Count];
            var workItems = new List<MaskRBoxWorkItem>(results.Count * 2);

            for (int i = 0; i < results.Count; i++)
            {
                var entryToken = results[i];
                if (!(entryToken is JObject entry) || entry["type"]?.ToString() != "local")
                {
                    results[i] = null;
                    outResults.Add(entryToken);
                    continue;
                }

                var dets = entry["sample_results"] as JArray;
                if (dets == null)
                {
                    results[i] = null;
                    outResults.Add(entry);
                    continue;
                }

                hasEntryDets[i] = true;
                for (int j = 0; j < dets.Count; j++)
                {
                    var dToken = dets[j];
                    dets[j] = null;
                    if (!(dToken is JObject d)) continue;

                    var maskRleToken = d["mask_rle"];
                    var native = Context.Masks?.Read(d);
                    if (native == null && maskRleToken == null) continue;

                    var bbox = d["bbox"] as JArray;
                    if (bbox == null || bbox.Count < 4) continue;

                    var item = new MaskRBoxWorkItem
                    {
                        EntrySlot = i,
                        Det = d,
                        Native = native,
                        MaskInfo = maskRleToken
                    };
                    workItems.Add(item);
                }

                results[i] = null;
                outResults.Add(entry);
            }

            if (workItems.Count >= 16)
            {
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8)
                };
                Parallel.For<Mat>(
                    0,
                    workItems.Count,
                    parallelOptions,
                    () => Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2, 2)),
                    (k, loopState, kernel2x2) =>
                    {
                        EvaluateWorkItem(workItems[k], kernel2x2);
                        return kernel2x2;
                    },
                    kernel2x2 =>
                    {
                        try { kernel2x2?.Dispose(); } catch { }
                    });
            }
            else if (workItems.Count > 0)
            {
                using (var kernel2x2 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2, 2)))
                {
                    for (int k = 0; k < workItems.Count; k++)
                    {
                        EvaluateWorkItem(workItems[k], kernel2x2);
                    }
                }
            }

            var newDetsBySlot = new JArray[results.Count];
            for (int k = 0; k < workItems.Count; k++)
            {
                var item = workItems[k];
                if (!item.Valid) continue;

                RotatedRect rr = item.Rect;
                rr.Center += new Point2f(item.Bx, item.By);

                float rw = rr.Size.Width;
                float rh = rr.Size.Height;
                float angDeg = rr.Angle;

                if (rw < rh)
                {
                    float tmp = rw; rw = rh; rh = tmp;
                    angDeg += 90.0f;
                }

                double angRad = NormalizeAngleLe90Rad(angDeg * Math.PI / 180.0);

                var d = item.Det;
                d.Remove("_mask_id");
                d.Remove("mask_rle");
                d.Remove("mask");
                d["bbox"] = new JArray(rr.Center.X, rr.Center.Y, rw, rh, angRad);
                d["with_angle"] = true;
                d["angle"] = angRad;

                var newDets = newDetsBySlot[item.EntrySlot];
                if (newDets == null)
                {
                    newDets = new JArray();
                    newDetsBySlot[item.EntrySlot] = newDets;
                }
                newDets.Add(d);
            }

            for (int i = 0; i < results.Count; i++)
            {
                if (hasEntryDets[i] && i < outResults.Count && outResults[i] is JObject entry)
                {
                    entry["sample_results"] = newDetsBySlot[i] ?? new JArray();
                }
            }

            return new ModuleIO(images, outResults);
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static void EvaluateWorkItem(MaskRBoxWorkItem item, Mat kernel2x2)
        {
            try
            {
                var bbox = (JArray)item.Det["bbox"];
                item.Bx = bbox[0].Value<float>();
                item.By = bbox[1].Value<float>();
                if (!IsFinite(item.Bx) || !IsFinite(item.By) ||
                    !IsFinite(bbox[2].Value<float>()) || !IsFinite(bbox[3].Value<float>())) return;
                using (var decoded = item.Native == null ? MaskRleUtils.MaskInfoToMat(item.MaskInfo) : null)
                    item.Valid = TryComputeLargestComponentRect(item.Native ?? decoded, kernel2x2, out item.Rect);
            }
            catch
            {
                item.Valid = false;
            }
        }

        private static bool TryComputeLargestComponentRect(Mat mask, Mat kernel2x2, out RotatedRect rotatedRect)
        {
            rotatedRect = default(RotatedRect);
            if (mask == null || mask.Empty()) return false;
            Cv2.FindContours(mask, out Point[][] outer, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            if (outer.Length == 0) return false;
            if (outer.Length == 1)
            {
                // 外轮廓可能包围孔洞中的独立岛。确认没有内轮廓才用全图非零像素数。
                Cv2.FindContours(mask, out Point[][] all, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
                if (all.Length == 1)
                {
                    if (Math.Min(mask.Rows, mask.Cols) >= 60 && Cv2.CountNonZero(mask) > 100)
                        return ErodedRect(mask, kernel2x2, out rotatedRect);
                    rotatedRect = Cv2.MinAreaRect(outer[0]);
                    return true;
                }
            }
            return LargestByStats(mask, kernel2x2, out rotatedRect);
        }

        private static bool ErodedRect(Mat mask, Mat kernel, out RotatedRect rect)
        {
            using (var eroded = new Mat())
            {
                Cv2.Erode(mask, eroded, kernel);
                return MaskRleUtils.TryComputeMinAreaRect(eroded, out rect);
            }
        }

        private static bool LargestByStats(Mat mask, Mat kernel2x2, out RotatedRect rotatedRect)
        {
            rotatedRect = default(RotatedRect);
            using (var labels = new Mat())
            using (var stats = new Mat())
            using (var centroids = new Mat())
            {
                int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids,
                    PixelConnectivity.Connectivity8, MatType.CV_32S);
                if (count <= 1) return false;

                int maxLabel = 1;
                int maxArea = stats.At<int>(1, (int)ConnectedComponentsTypes.Area);
                for (int label = 2; label < count; label++)
                {
                    int area = stats.At<int>(label, (int)ConnectedComponentsTypes.Area);
                    if (area > maxArea)
                    {
                        maxArea = area;
                        maxLabel = label;
                    }
                }

                int kernelSize = Math.Max(1, Math.Min(2, Math.Min(mask.Cols, mask.Rows) / 30));
                bool needErode = maxArea > 100 && kernelSize > 1;

                if (count == 2)
                {
                    if (needErode)
                    {
                        return ErodedRect(mask, kernel2x2, out rotatedRect);
                    }
                    return MaskRleUtils.TryComputeMinAreaRect(mask, out rotatedRect);
                }

                using (var largest = new Mat())
                {
                    Cv2.Compare(labels, Scalar.All(maxLabel), largest, CmpType.EQ);
                    if (needErode)
                    {
                        Cv2.Erode(largest, largest, kernel2x2);
                    }
                    return MaskRleUtils.TryComputeMinAreaRect(largest, out rotatedRect);
                }
            }
        }

        private static double NormalizeAngleLe90Rad(double aRad)
        {
            double x = aRad;
            x = (x + Math.PI / 2.0) % Math.PI - Math.PI / 2.0;
            return x;
        }

    }

    /// <summary>
    /// 模块名称：旋转框矫正
    /// 根据旋转框结果矫正图像，以图像中心为旋转中心，使基准框角度变为 0 度，并更新所有检测结果的坐标。
    /// 注册名：post_process/rbox_correction, features/rbox_correction
    /// 处理逻辑：
    /// 1. 取 results 中每张图关联的第一个含 transform 的 local 结果作为基准；
    /// 2. 从 transform 的仿射矩阵中解析旋转角度 angle；
    /// 3. 以图像中心为轴，旋转图像 angle 度；
    /// 4. 更新所有检测结果的 bbox 以匹配新图像坐标系；若存在 mask_array，则在几何变化后移除。
    /// properties:
    /// - fill_value: int 旋转图像填充值，默认 0
    /// </summary>
    public class RBoxCorrection : BaseModule
    {
        static RBoxCorrection()
        {
            ModuleRegistry.Register("post_process/rbox_correction", typeof(RBoxCorrection));
            ModuleRegistry.Register("features/rbox_correction", typeof(RBoxCorrection));
        }

        public RBoxCorrection(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();

            int fillVal = 0;
            if (Properties != null && Properties.TryGetValue("fill_value", out object fv) && fv != null)
            {
                try { fillVal = Convert.ToInt32(fv); }
                catch { fillVal = 0; }
            }

            // 1. 预处理图像，保持索引一致
            var wrappers = new List<ModuleImage>();
            for (int idx = 0; idx < images.Count; idx++)
            {
                var im = images[idx];
                if (im == null || im.GetImage() == null || im.GetImage().Empty())
                {
                    wrappers.Add(null);
                }
                else
                {
                    wrappers.Add(im);
                }
            }

            // 2. 建立图像槽位 -> List[Result Entry] 映射（仅 type==local，优先按 image_id/target_id 绑定）
            var matcher = MatchChannel(wrappers);
            bool anyId = matcher.HasAnyIdMatch(results);
            var imgIdxToLocalResults = new Dictionary<int, List<JObject>>();
            foreach (var token in results)
            {
                var res = token as JObject;
                if (res == null || !FlowIndex.IsLocalEntry(res)) continue;
                int pos = matcher.MatchPos(res, strictId: matcher.IsFilteredOther(res, anyId), foldIndices: true);
                int idx = pos >= 0 ? matcher.SourcePositions[pos] : -1;
                if (idx >= 0 && idx < wrappers.Count)
                {
                    if (!imgIdxToLocalResults.TryGetValue(idx, out List<JObject> lst))
                    {
                        lst = new List<JObject>();
                        imgIdxToLocalResults[idx] = lst;
                    }
                    lst.Add(res);
                }
            }

            // 3. 计算每张图的旋转矩阵
            // Map: index -> (A_rot_2x3, child_state_of_new_image, new_image_id)
            var imgTransforms = new Dictionary<int, Tuple<double[], TransformationState, long>>();
            var imgIdTransforms = new Dictionary<long, Tuple<double[], TransformationState, long>>();
            var outImages = new List<ModuleImage>();

            for (int i = 0; i < wrappers.Count; i++)
            {
                var wrap = wrappers[i];
                if (wrap == null)
                {
                    outImages.Add(null);
                    continue;
                }

                double refAngleRad = 0.0;
                bool foundRef = false;

                if (imgIdxToLocalResults.TryGetValue(i, out List<JObject> resEntries))
                {
                    foreach (var entry in resEntries)
                    {
                        var tObj = entry["transform"] as JObject;
                        if (tObj == null) continue;
                        double? ang = GetAngleFromTransform(tObj);
                        if (ang.HasValue)
                        {
                            refAngleRad = ang.Value;
                            foundRef = true;
                            break;
                        }
                    }
                }

                if (!foundRef)
                {
                    outImages.Add(wrap);
                    continue;
                }

                double rotDeg = -refAngleRad * 180.0 / Math.PI;

                var baseImg = wrap.GetImage();
                int h = baseImg.Height;
                int w = baseImg.Width;
                var center = new Point2f(w / 2.0f, h / 2.0f);

                var rotMat = Cv2.GetRotationMatrix2D(center, rotDeg, 1.0);
                double[] A = new double[6];
                A[0] = rotMat.Get<double>(0, 0);
                A[1] = rotMat.Get<double>(0, 1);
                A[2] = rotMat.Get<double>(0, 2);
                A[3] = rotMat.Get<double>(1, 0);
                A[4] = rotMat.Get<double>(1, 1);
                A[5] = rotMat.Get<double>(1, 2);

                Mat rotatedImg;
                try
                {
                    rotatedImg = new Mat();
                    Cv2.WarpAffine(baseImg, rotatedImg, rotMat, new Size(w, h), borderMode: BorderTypes.Constant, borderValue: new Scalar(fillVal, fillVal, fillVal));
                }
                catch
                {
                    rotatedImg = baseImg;
                }

                var parentState = wrap.TransformState ?? new TransformationState(w, h);
                var childState = parentState.DeriveChild(A, w, h);
                var newWrap = wrap.DeriveTransform(rotatedImg, childState);
                outImages.Add(newWrap);

                var info = Tuple.Create(A, childState, newWrap.ImageId);
                imgTransforms[i] = info;
                if (wrap.ImageId > 0) imgIdTransforms[wrap.ImageId] = info;
            }

            // 4. 更新结果
            var outResults = new JArray();
            foreach (var token in results)
            {
                var res = token as JObject;
                if (res == null || !FlowIndex.IsLocalEntry(res))
                {
                    outResults.Add(token);
                    continue;
                }

                Tuple<double[], TransformationState, long> tup = null;
                long eid = FlowIndex.ParsePositiveImageId(res["image_id"]);
                if (eid > 0 && imgIdTransforms.TryGetValue(eid, out var byIdTup))
                {
                    tup = byIdTup;
                }
                else
                {
                    int pos = matcher.MatchPos(res, strictId: matcher.IsFilteredOther(res, anyId), foldIndices: true);
                    if (pos >= 0 && imgTransforms.TryGetValue(matcher.SourcePositions[pos], out var byPosTup))
                    {
                        tup = byPosTup;
                    }
                }
                if (tup == null)
                {
                    outResults.Add(res);
                    continue;
                }

                var Arot = tup.Item1;
                var newState = tup.Item2;

                var newRes = (JObject)res.DeepClone();
                newRes["transform"] = newState != null ? JObject.FromObject(newState.ToDict()) : null;
                if (tup.Item3 > 0)
                {
                    newRes["image_id"] = tup.Item3;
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
                        Point2f[] ptsCrop = ImageRotateByClassification.ExtractDetectionCorners(d, "RBoxCorrection");

                        if (ptsCrop != null)
                        {
                            var tOrigin = res["transform"] as JObject;
                            if (tOrigin != null)
                            {
                                try
                                {
                                    var ptsOrig = ImageRotateByClassification.MapPointsToOriginal(tOrigin, ptsCrop);
                                    var ptsNew = TransformPoints2x3(Arot, ptsOrig);
                                    ImageRotateByClassification.WriteRefittedRBox(dNew, ptsNew);
                                }
                                catch
                                {
                                }
                            }
                        }

                        newDets.Add(dNew);
                    }
                }

                newRes["sample_results"] = newDets;
                outResults.Add(newRes);
            }

            var finalImages = new List<ModuleImage>();
            foreach (var im in outImages)
            {
                if (im != null) finalImages.Add(im);
            }

            GetFlowRelations().RegisterImages(finalImages);
            return new ModuleIO(finalImages, outResults);
        }

        /// <summary>
        /// 从 transform 仿射矩阵中解析旋转角度（弧度）。
        /// 支持 affine_matrix（2x3）或 affine_2x3（长度 6 的一维数组）。
        /// </summary>
        private static double? GetAngleFromTransform(JObject transformObj)
        {
            if (transformObj == null) return null;
            try
            {
                double a, b;
                var mat = transformObj["affine_matrix"] as JArray;
                if (mat != null && mat.Count >= 2)
                {
                    var row0 = mat[0] as JArray;
                    if (row0 == null || row0.Count < 2) return null;
                    a = row0[0].Value<double>();
                    b = row0[1].Value<double>();
                }
                else
                {
                    var flat = transformObj["affine_2x3"] as JArray;
                    if (flat == null || flat.Count < 2) return null;
                    a = flat[0].Value<double>();
                    b = flat[1].Value<double>();
                }
                return Math.Atan2(b, a);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 使用 2x3 仿射矩阵变换点集：P_new = A * P_orig。
        /// </summary>
        private static Point2f[] TransformPoints2x3(double[] A, Point2f[] pts)
        {
            if (A == null || A.Length != 6 || pts == null || pts.Length == 0)
            {
                return pts;
            }

            var outPts = new Point2f[pts.Length];
            for (int i = 0; i < pts.Length; i++)
            {
                double x = pts[i].X;
                double y = pts[i].Y;
                double nx = A[0] * x + A[1] * y + A[2];
                double ny = A[3] * x + A[4] * y + A[5];
                outPts[i] = new Point2f((float)nx, (float)ny);
            }
            return outPts;
        }
    }
}
