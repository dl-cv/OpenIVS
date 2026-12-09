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
    /// 模块名称：生成裁剪
    /// 根据检测结果对图像裁剪，支持轴对齐与旋转框
    /// 输入：image_list (ModuleImage/Bitmap)，result_list（local entries，含 sample_results）
    /// 输出：裁剪得到的新 image_list 与对应的 local result_list（含 transform/index/origin_index）
    /// </summary>
    public class ImageGeneration : BaseModule
    {
        static ImageGeneration()
        {
            ModuleRegistry.Register("pre_process/image_generation", typeof(ImageGeneration));
            ModuleRegistry.Register("features/image_generation", typeof(ImageGeneration));
        }

        public ImageGeneration(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var imagesIn = imageList ?? new List<ModuleImage>();
            var resultsIn = resultList ?? new JArray();

            // 与 Python 侧一致的裁剪参数
            double cropExpand = 0.0;
            string cropExpandMode = "pixel";
            double cropExpandPercent = 0.0;
            double cropExpandPercentLimit = 32.0;
            int? cropW = null;
            int? cropH = null;
            int minSize = 1;
            if (Properties != null)
            {
                cropExpand = Math.Max(0.0, GetDouble(Properties, "crop_expand", 0.0));
                cropExpandMode = (GetString(Properties, "crop_expand_mode", "pixel") ?? "pixel").Trim().ToLowerInvariant();
                cropExpandPercent = Math.Max(0.0, GetDouble(Properties, "crop_expand_percent", 0.0));
                cropExpandPercentLimit = Math.Max(0.0, GetDouble(Properties, "crop_expand_percent_limit", 32.0));
                if (cropExpandPercent > 0.0 && cropExpandMode != "pixel" && cropExpandMode != "px")
                {
                    cropExpandMode = "percent";
                }
                else if (cropExpandPercent > 0.0 && cropExpand <= 0.0)
                {
                    cropExpandMode = "percent";
                }
                minSize = Math.Max(1, GetInt(Properties, "min_size", 1));

                try
                {
                    if (Properties.TryGetValue("crop_shape", out object cs) && cs != null)
                    {
                        var arr = cs as System.Collections.IEnumerable;
                        if (!(cs is string) && arr != null)
                        {
                            var list = new List<int>();
                            foreach (var o in arr)
                            {
                                if (o == null) continue;
                                try { list.Add(Convert.ToInt32(Convert.ToDouble(o))); } catch { }
                                if (list.Count >= 2) break;
                            }
                            if (list.Count >= 2)
                            {
                                cropW = list[0];
                                cropH = list[1];
                            }
                        }
                    }
                }
                catch
                {
                    cropW = null;
                    cropH = null;
                }
            }
            Func<double, double, Tuple<double, double>> resolveExpand = (baseW, baseH) =>
            {
                if (cropExpandMode == "percent")
                {
                    double ratio = cropExpandPercent / 100.0;
                    double expandW = Math.Max(0.0, baseW) * ratio;
                    double expandH = Math.Max(0.0, baseH) * ratio;
                    if (cropExpandPercentLimit > 0.0)
                    {
                        expandW = Math.Min(expandW, cropExpandPercentLimit);
                        expandH = Math.Min(expandH, cropExpandPercentLimit);
                    }
                    return Tuple.Create(expandW, expandH);
                }
                return Tuple.Create(cropExpand, cropExpand);
            };

            var packed = PackItems(imagesIn, resultsIn, includeUnmatchedImages: false);
            var imagesOut = new List<ModuleImage>();
            var resultsOut = new JArray();
            int outIndex = 0;

            foreach (var item in packed.Items)
            {
                if (!item.HasLocalEntry || item.Image == null) continue;
                var parentWrap = item.Image;
                var baseMat = parentWrap.ImageObject;
                if (baseMat == null || baseMat.Empty()) continue;

                var sampleResults = item.Results;
                if (sampleResults == null || sampleResults.Count == 0) continue;

                foreach (var sr in sampleResults)
                {
                    if (!(sr is JObject srObj)) continue;
                    // 每个 sr 应为一个对象结果，可能含 bbox、with_angle/angle、with_bbox
                    var bbox = srObj["bbox"] as JArray;
                    bool withAngle = srObj["with_angle"]?.Value<bool>() ?? false;
                    double angle = srObj["angle"]?.Value<double?>() ?? -100.0;
                    bool withBbox = srObj["with_bbox"]?.Value<bool?>() ?? (bbox != null && bbox.Count > 0);
                    if (!withBbox || bbox == null || bbox.Count < 4) continue;

                    Mat cropped = null;
                    double[] childA2x3 = null;
                    int cw, ch;
                    double rbx0 = 0.0, rbx1 = 0.0, rbx2 = 0.0, rbx3 = 0.0;
                    double rebuiltAngle = -100.0;
                    bool rebuiltWithAngle = false;
                    bool rebuiltWithBbox = false;

                    if (withAngle && angle != -100.0)
                    {
                        // 旋转框: bbox=[cx,cy,w,h]，angle为弧度
                        // 与 Python 一致：支持 crop_expand / crop_shape / min_size，输出尺寸使用 int(...) 截断
                        double cx = bbox[0].Value<double>();
                        double cy = bbox[1].Value<double>();
                        double w = Math.Abs(bbox[2].Value<double>());
                        double h = Math.Abs(bbox[3].Value<double>());

                        double w2, h2;
                        if (cropW.HasValue && cropH.HasValue)
                        {
                            w2 = cropW.Value;
                            h2 = cropH.Value;
                        }
                        else
                        {
                            var expand = resolveExpand(w, h);
                            w2 = Math.Max((double)minSize, w + 2.0 * expand.Item1);
                            h2 = Math.Max((double)minSize, h + 2.0 * expand.Item2);
                        }

                        int iw = Math.Max(minSize, (int)w2);
                        int ih = Math.Max(minSize, (int)h2);

                        var rotMat = Cv2.GetRotationMatrix2D(new Point2f((float)cx, (float)cy), (float)(angle * 180.0 / Math.PI), 1.0);
                        rotMat.Set<double>(0, 2, rotMat.Get<double>(0, 2) + (w2 / 2.0) - cx);
                        rotMat.Set<double>(1, 2, rotMat.Get<double>(1, 2) + (h2 / 2.0) - cy);

                        var dst = new Mat();
                        Cv2.WarpAffine(baseMat, dst, rotMat, new Size(iw, ih));
                        cropped = dst;

                        cw = iw;
                        ch = ih;
                        childA2x3 = new double[]
                        {
                            rotMat.Get<double>(0, 0), rotMat.Get<double>(0, 1), rotMat.Get<double>(0, 2),
                            rotMat.Get<double>(1, 0), rotMat.Get<double>(1, 1), rotMat.Get<double>(1, 2),
                        };

                        // 旋转框重建：将原框4点映射到裁剪图坐标系后重拟合最小外接旋转框
                        try
                        {
                            var ptsNew = new Point2f[4];
                            double hw = Math.Max(0.5, w / 2.0);
                            double hh = Math.Max(0.5, h / 2.0);
                            double c = Math.Cos(angle);
                            double s = Math.Sin(angle);
                            double[,] offs = new double[,]
                            {
                                { -hw, -hh },
                                { hw, -hh },
                                { hw, hh },
                                { -hw, hh }
                            };
                            for (int pi = 0; pi < 4; pi++)
                            {
                                double dx = offs[pi, 0];
                                double dy = offs[pi, 1];
                                double ox = cx + c * dx - s * dy;
                                double oy = cy + s * dx + c * dy;
                                double nx = rotMat.Get<double>(0, 0) * ox + rotMat.Get<double>(0, 1) * oy + rotMat.Get<double>(0, 2);
                                double ny = rotMat.Get<double>(1, 0) * ox + rotMat.Get<double>(1, 1) * oy + rotMat.Get<double>(1, 2);
                                ptsNew[pi] = new Point2f((float)nx, (float)ny);
                            }

                            var rr = Cv2.MinAreaRect(ptsNew);
                            rbx0 = rr.Center.X;
                            rbx1 = rr.Center.Y;
                            rbx2 = Math.Max(1.0, Math.Abs(rr.Size.Width));
                            rbx3 = Math.Max(1.0, Math.Abs(rr.Size.Height));
                            rebuiltAngle = rr.Angle * Math.PI / 180.0;
                        }
                        catch
                        {
                            // 拟合异常时退回裁剪中心与原宽高
                            rbx0 = w2 / 2.0;
                            rbx1 = h2 / 2.0;
                            rbx2 = Math.Max(1.0, w);
                            rbx3 = Math.Max(1.0, h);
                            rebuiltAngle = angle;
                        }

                        rebuiltWithBbox = true;
                        rebuiltWithAngle = true;
                    }
                    else
                    {
                        // 水平框: 输入 bbox 为 xywh，先转换为 xyxy 再裁剪
                        int W = baseMat.Width;
                        int H = baseMat.Height;

                        double x = bbox[0].Value<double>();
                        double y = bbox[1].Value<double>();
                        double bw = Math.Abs(bbox[2].Value<double>());
                        double bh = Math.Abs(bbox[3].Value<double>());

                        double x1 = x;
                        double y1 = y;
                        double x2 = x + bw;
                        double y2 = y + bh;

                        int nx1, ny1, nx2, ny2;
                        if (cropW.HasValue && cropH.HasValue)
                        {
                            double cx = (x1 + x2) / 2.0;
                            double cy = (y1 + y2) / 2.0;
                            double tx1 = Math.Max(0.0, Math.Min((double)W, cx - cropW.Value / 2.0));
                            double ty1 = Math.Max(0.0, Math.Min((double)H, cy - cropH.Value / 2.0));
                            nx1 = (int)Math.Floor(tx1);
                            ny1 = (int)Math.Floor(ty1);
                            nx2 = (int)Math.Max(nx1 + 1, Math.Min(W, nx1 + cropW.Value));
                            ny2 = (int)Math.Max(ny1 + 1, Math.Min(H, ny1 + cropH.Value));
                        }
                        else
                        {
                            var expand = resolveExpand(bw, bh);
                            double expandW = expand.Item1;
                            double expandH = expand.Item2;
                            double tx1 = Math.Max(0.0, Math.Min((double)W, x1 - expandW));
                            double ty1 = Math.Max(0.0, Math.Min((double)H, y1 - expandH));
                            nx1 = (int)Math.Floor(tx1);
                            ny1 = (int)Math.Floor(ty1);

                            int rx2 = (int)(x2 + expandW);
                            int ry2 = (int)(y2 + expandH);
                            nx2 = Math.Min(W, Math.Max(0, rx2));
                            ny2 = Math.Min(H, Math.Max(0, ry2));
                            nx2 = Math.Max(nx1 + minSize, nx2);
                            ny2 = Math.Max(ny1 + minSize, ny2);
                        }

                        nx1 = Math.Max(0, Math.Min(W, nx1));
                        ny1 = Math.Max(0, Math.Min(H, ny1));
                        nx2 = Math.Max(nx1 + 1, Math.Min(W, nx2));
                        ny2 = Math.Max(ny1 + 1, Math.Min(H, ny2));

                        int rw = nx2 - nx1;
                        int rh = ny2 - ny1;
                        if (rw <= 0 || rh <= 0) continue;

                        var rect = new OpenCvSharp.Rect(nx1, ny1, rw, rh);
                        cropped = new Mat(baseMat, rect).Clone();
                        cw = rect.Width;
                        ch = rect.Height;
                        childA2x3 = new double[] { 1, 0, -nx1, 0, 1, -ny1 };

                        rbx0 = x - nx1;
                        rbx1 = y - ny1;
                        rbx2 = bw;
                        rbx3 = bh;
                        rebuiltAngle = -100.0;
                        rebuiltWithBbox = true;
                        rebuiltWithAngle = false;
                    }

                    if (cropped == null) continue;

                    var parentState = parentWrap.TransformState ?? new TransformationState(baseMat.Width, baseMat.Height);
                    var childState = parentState.DeriveChild(childA2x3, cw, ch);
                    var childWrap = parentWrap.DeriveCrop(cropped, childState, uniqueId: Guid.NewGuid().ToString());
                    imagesOut.Add(childWrap);

                    var outDet = (JObject)srObj.DeepClone();
                    if (outDet["mask_array"] != null) outDet.Remove("mask_array");
                    if (outDet["mask_rle"] != null) outDet.Remove("mask_rle");
                    if (outDet["mask"] != null) outDet.Remove("mask");
                    if (outDet["polygon"] != null) outDet.Remove("polygon");
                    if (outDet["poly"] != null) outDet.Remove("poly");
                    outDet["with_mask"] = false;
                    if (rebuiltWithBbox)
                    {
                        outDet["bbox"] = new JArray(rbx0, rbx1, rbx2, rbx3);
                    }
                    outDet["with_bbox"] = rebuiltWithBbox;
                    outDet["with_angle"] = rebuiltWithAngle;
                    outDet["angle"] = rebuiltWithAngle ? rebuiltAngle : -100.0;

                    var outEntry = MakeLocalResult(
                        childWrap,
                        new JArray(outDet),
                        index: outIndex,
                        originatingModule: "pre_process/image_generation",
                        originIndex: parentWrap.OriginalIndex);
                    resultsOut.Add(outEntry);
                    outIndex += 1;
                }
            }

            GetFlowRelations().RegisterImages(imagesOut);
            return new ModuleIO(imagesOut, resultsOut);
        }

        private static int GetInt(Dictionary<string, object> d, string k, int dv)
        {
            if (d == null || k == null || !d.TryGetValue(k, out object v) || v == null) return dv;
            try { return Convert.ToInt32(v); } catch { return dv; }
        }

        private static double GetDouble(Dictionary<string, object> d, string k, double dv)
        {
            if (d == null || k == null || !d.TryGetValue(k, out object v) || v == null) return dv;
            try { return Convert.ToDouble(v); } catch { return dv; }
        }

        private static string GetString(Dictionary<string, object> d, string k, string dv)
        {
            if (d == null || k == null || !d.TryGetValue(k, out object v) || v == null) return dv;
            try { return Convert.ToString(v); } catch { return dv; }
        }
    }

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

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();
            var outResults = new JArray();
            var rectCache = new Dictionary<JToken, RotatedRect>(new JTokenEqualityComparer());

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

                var newDets = new JArray();
                for (int j = 0; j < dets.Count; j++)
                {
                    var dToken = dets[j];
                    dets[j] = null;
                    if (!(dToken is JObject d)) continue;

                    // 检查 mask_rle
                    var maskRleToken = d["mask_rle"];
                    if (maskRleToken == null)
                    {
                        // 无 mask_rle，跳过
                        continue;
                    }

                    // 检查 bbox
                    var bbox = d["bbox"] as JArray;
                    if (bbox == null || bbox.Count < 4) continue;

                    float bx = bbox[0].Value<float>();
                    float by = bbox[1].Value<float>();

                    // 直接通过 mask 计算最小外接矩
                    RotatedRect rr;
                    try
                    {
                        if (!rectCache.TryGetValue(maskRleToken, out rr))
                        {
                            if (!TryComputeLargestComponentRect(maskRleToken, out rr)) continue;
                            rectCache[maskRleToken] = rr;
                        }
                    }
                    catch { continue; }

                    // 加上偏移（mask 坐标是相对于 bbox 左上角的）
                    rr.Center += new Point2f(bx, by);

                    float rw = rr.Size.Width;
                    float rh = rr.Size.Height;
                    float angDeg = rr.Angle;

                    if (GlobalDebug.PrintDebug)
                    {
                        // GlobalDebug.Log($"[MaskToRBox] bbox大小: {rw:F2}x{rh:F2}, 最小外接矩坐标: ({rr.Center.X:F2},{rr.Center.Y:F2}), 宽高: {rw:F2}x{rh:F2}, 角度: {angDeg:F2}");
                    }

                    // 转换为 le90：长边在前
                    if (rw < rh)
                    {
                        float tmp = rw; rw = rh; rh = tmp;
                        angDeg += 90.0f;
                    }

                    // 角度转弧度并归一到 [-PI/2, PI/2)
                    double angRad = angDeg * Math.PI / 180.0;
                    angRad = NormalizeAngleLe90Rad(angRad);

                    d.Remove("mask_rle");
                    d.Remove("mask");
                    d["bbox"] = new JArray(rr.Center.X, rr.Center.Y, rw, rh, angRad);
                    d["with_angle"] = true;
                    d["angle"] = angRad;
                    newDets.Add(d);
                }

                entry["sample_results"] = newDets;
                results[i] = null;
                outResults.Add(entry);
            }

            return new ModuleIO(images, outResults);
        }

        private static bool TryComputeLargestComponentRect(JToken maskInfo, out RotatedRect rotatedRect)
        {
            rotatedRect = default(RotatedRect);
            using (var mask = MaskRleUtils.MaskInfoToMat(maskInfo))
            using (var labels = new Mat())
            using (var stats = new Mat())
            using (var centroids = new Mat())
            using (var largest = new Mat())
            {
                if (mask.Empty()) return false;
                int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids,
                    PixelConnectivity.Connectivity8, MatType.CV_32S);
                if (count <= 1) return false;

                // 按前景像素面积选主区域，避免邻行或噪声扩大后续裁图。
                int maxLabel = 1;
                int maxArea = 0;
                for (int label = 1; label < count; label++)
                {
                    int area = stats.At<int>(label, (int)ConnectedComponentsTypes.Area);
                    if (area > maxArea)
                    {
                        maxArea = area;
                        maxLabel = label;
                    }
                }
                Cv2.Compare(labels, Scalar.All(maxLabel), largest, CmpType.EQ);

                // 与 Python 节点一致，对足够大的主区域轻微腐蚀，去除边缘突起。
                int kernelSize = Math.Max(1, Math.Min(2, Math.Min(mask.Cols, mask.Rows) / 30));
                if (maxArea > 100 && kernelSize > 1)
                {
                    using (var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(kernelSize, kernelSize)))
                    {
                        Cv2.Erode(largest, largest, kernel);
                    }
                }
                return MaskRleUtils.TryComputeMinAreaRect(largest, out rotatedRect);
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
    /// 模块名称：结果合并
    /// 合并多路图像与结果（简化逻辑，避免重复/串结果）：
    /// - 图像：按输入顺序拼接输出（主输入在前，其后按 ExtraInputsIn 顺序追加）
    /// - 结果：按输入顺序拼接输出；对 local 条目做 index/origin_index 的 offset 修正，
    ///         保证结果严格绑定到对应图像，且顺序与图像顺序一致
    ///
    /// 说明：
    /// - 不再按 transform 聚合/重建“每图一个 local 条目”。transform 在“整图单位变换”等场景下极易相同，
    ///   会导致跨图串结果/重复结果（典型现象：两个1、两个2）。
    /// - 同一源图对象在多路中出现时复用首次分配的全局编号；不同源图仍分别编号。
    /// </summary>
    public class MergeResults : BaseModule
    {
        static MergeResults()
        {
            ModuleRegistry.Register("post_process/merge_results", typeof(MergeResults));
            ModuleRegistry.Register("features/merge_results", typeof(MergeResults));
        }

        public MergeResults(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            int estimatedImageCount = imageList != null ? imageList.Count : 0;
            if (ExtraInputsIn != null)
            {
                foreach (var ch in ExtraInputsIn)
                {
                    if (ch == null || ch.ImageList == null) continue;
                    estimatedImageCount += ch.ImageList.Count;
                }
            }
            var mergedImages = new List<ModuleImage>(Math.Max(0, estimatedImageCount));
            var mergedResults = new JArray();

            var globalIndexByImageId = new Dictionary<long, int>();
            var globalIndexByRef = new Dictionary<ModuleImage, int>(ReferenceEqualityComparer<ModuleImage>.Instance);
            MergeGroup(imageList, resultList, mergedImages, mergedResults, globalIndexByImageId, globalIndexByRef);
            if (ExtraInputsIn != null)
            {
                foreach (var ch in ExtraInputsIn)
                {
                    if (ch == null) continue;
                    MergeGroup(ch.ImageList, ch.ResultList, mergedImages, mergedResults, globalIndexByImageId, globalIndexByRef);
                }
            }

            GetFlowRelations().RegisterImages(mergedImages);
            return new ModuleIO(mergedImages, mergedResults);
        }

        private void MergeGroup(
            List<ModuleImage> imageList,
            JArray resultList,
            List<ModuleImage> mergedImages,
            JArray mergedResults,
            Dictionary<long, int> globalIndexByImageId,
            Dictionary<ModuleImage, int> globalIndexByRef)
        {
            int[] localToGlobal = null;
            if (imageList != null && imageList.Count > 0)
            {
                localToGlobal = new int[imageList.Count];
                for (int i = 0; i < localToGlobal.Length; i++) localToGlobal[i] = -1;

                for (int i = 0; i < imageList.Count; i++)
                {
                    var im = imageList[i];
                    if (im == null) continue;

                    int globalIdx;
                    if (im.ImageId > 0 && globalIndexByImageId.TryGetValue(im.ImageId, out globalIdx))
                    {
                    }
                    else if (!globalIndexByRef.TryGetValue(im, out globalIdx))
                    {
                        globalIdx = mergedImages.Count;
                        if (im.ImageId > 0) globalIndexByImageId[im.ImageId] = globalIdx;
                        globalIndexByRef[im] = globalIdx;
                        mergedImages.Add(im);
                    }
                    localToGlobal[i] = globalIdx;
                }
            }

            if (resultList == null || resultList.Count == 0) return;
            var matcher = (imageList != null && imageList.Count > 0) ? MatchChannel(imageList) : null;

            for (int i = 0; i < resultList.Count; i++)
            {
                var token = resultList[i];
                if (!(token is JObject r)) continue;

                if (!FlowIndex.IsLocalEntry(r))
                {
                    mergedResults.Add(r.Parent != null ? r.DeepClone() : r);
                    continue;
                }

                var outEntry = (JObject)r.DeepClone();
                long eid = FlowIndex.ParsePositiveImageId(outEntry["image_id"]);
                int globalIdx = -1;
                long matchedImageId = eid;
                ModuleImage matchedImage = null;

                if (matcher != null)
                {
                    int pos = matcher.MatchPos(outEntry, strictId: eid > 0, foldIndices: true);
                    if (pos >= 0 && localToGlobal != null)
                    {
                        int srcPos = matcher.SourcePositions[pos];
                        if (srcPos >= 0 && srcPos < localToGlobal.Length && localToGlobal[srcPos] >= 0)
                        {
                            globalIdx = localToGlobal[srcPos];
                            matchedImage = imageList[srcPos];
                            if (matchedImageId <= 0 && matchedImage != null && matchedImage.ImageId > 0)
                            {
                                matchedImageId = matchedImage.ImageId;
                            }
                        }
                    }
                }
                if (globalIdx < 0 && eid > 0 && globalIndexByImageId.TryGetValue(eid, out int mappedById))
                {
                    globalIdx = mappedById;
                    matchedImage = mergedImages[globalIdx];
                }
                if (globalIdx < 0 && eid <= 0 && imageList != null && imageList.Count == 1 &&
                    localToGlobal != null && localToGlobal.Length == 1 && localToGlobal[0] >= 0)
                {
                    globalIdx = localToGlobal[0];
                    matchedImage = imageList[0];
                    if (matchedImage != null && matchedImage.ImageId > 0)
                    {
                        matchedImageId = matchedImage.ImageId;
                    }
                }

                if (globalIdx >= 0)
                {
                    outEntry["index"] = globalIdx;
                }
                if (matchedImageId > 0)
                {
                    outEntry["image_id"] = matchedImageId;
                }
                if (outEntry["origin_index"] == null || outEntry["origin_index"].Type == JTokenType.Null)
                {
                    if (matchedImage != null)
                    {
                        outEntry["origin_index"] = matchedImage.OriginalIndex;
                    }
                    else if (outEntry["index"] != null)
                    {
                        outEntry["origin_index"] = FlowIndex.ParseInt(outEntry["index"], 0);
                    }
                }

                mergedResults.Add(outEntry);
            }
        }
    }

    /// <summary>
    /// 模块名称：结果筛选
    /// 结果过滤：按 categories 将结果与图像分流为两路；第二路通过 ExtraOutputs[0] 暴露
    /// </summary>
    public class ResultFilter : BaseModule
    {
        private readonly HashSet<string> _keepSet;

        static ResultFilter()
        {
            ModuleRegistry.Register("post_process/result_filter", typeof(ResultFilter));
            ModuleRegistry.Register("features/result_filter", typeof(ResultFilter));
        }

        public ResultFilter(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
            _keepSet = new HashSet<string>(ReadCategories(), StringComparer.OrdinalIgnoreCase);
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            var mainItems = new List<FlowItem>();
            var altItems = new List<FlowItem>();
            bool hasPositive = false;

            foreach (var item in items)
            {
                if (!item.HasLocalEntry || item.Image == null) continue;
                bool hadNullSamples = item.RawEntry != null &&
                    (item.RawEntry["sample_results"] == null || item.RawEntry["sample_results"].Type == JTokenType.Null);
                var sKeep = new List<JToken>();
                var sAlt = new List<JToken>();
                foreach (var sToken in item.Results)
                {
                    if (!(sToken is JObject s)) continue;
                    string cat = s["category_name"]?.ToString() ?? "";
                    if (_keepSet.Count == 0 || _keepSet.Contains(cat)) sKeep.Add(s);
                    else sAlt.Add(s);
                }

                if (sKeep.Count > 0 || hadNullSamples)
                {
                    mainItems.Add(item.WithResults(sKeep));
                    if (sKeep.Count > 0) hasPositive = true;
                }
                if (sAlt.Count > 0)
                {
                    altItems.Add(item.WithResults(sAlt));
                }
            }

            SetExtraItems(0, altItems, passthroughResults: new List<JToken>());
            ScalarOutputsByName["has_positive"] = hasPositive;
            return mainItems;
        }

        private List<string> ReadCategories()
        {
            var cats = new List<string>();
            if (Properties != null && Properties.TryGetValue("categories", out object v) && v is IEnumerable<object> objs)
            {
                foreach (var o in objs)
                {
                    if (o == null) continue;
                    var s = o.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) cats.Add(s);
                }
            }
            return cats;
        }
    }

    /// <summary>
    /// 模块名称：多类别筛选
    /// 按多个类别名将结果分流到多路输出，每路对应一个类别，最后一路输出“其他”。
    /// </summary>
    public class MultiCategoryFilter : BaseModule
    {
        private readonly List<string> _categories;
        private readonly Dictionary<string, int> _catLowerMap;

        static MultiCategoryFilter()
        {
            ModuleRegistry.Register("post_process/multi_category_filter", typeof(MultiCategoryFilter));
            ModuleRegistry.Register("features/multi_category_filter", typeof(MultiCategoryFilter));
        }

        public MultiCategoryFilter(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
            _categories = ReadCategories();
            _catLowerMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _categories.Count; i++)
                _catLowerMap[_categories[i].ToLowerInvariant()] = i;
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            if (_categories.Count == 0)
            {
                ScalarOutputsByName["has_positive"] = false;
                SetExtraItems(0, new List<FlowItem>(), passthroughResults: new List<JToken>());
                return items;
            }

            var buckets = new List<FlowItem>[_categories.Count];
            for (int i = 0; i < _categories.Count; i++) buckets[i] = new List<FlowItem>();
            var othersBucket = new List<FlowItem>();

            foreach (var item in items)
            {
                if (!item.HasLocalEntry) continue;
                if (item.RawEntry != null &&
                    (item.RawEntry["sample_results"] == null || item.RawEntry["sample_results"].Type == JTokenType.Null))
                {
                    ActivePassthroughResults.Add(item.RawEntry);
                    continue;
                }

                var catDets = new Dictionary<int, List<JToken>>();
                var uncategorizedDets = new List<JToken>();
                foreach (var dToken in item.Results)
                {
                    if (!(dToken is JObject d)) continue;
                    var cn = d["category_name"]?.ToString();
                    if (string.IsNullOrWhiteSpace(cn) || !_catLowerMap.TryGetValue(cn, out int catIdx))
                    {
                        uncategorizedDets.Add(d);
                        continue;
                    }
                    if (!catDets.TryGetValue(catIdx, out var list))
                    {
                        list = new List<JToken>();
                        catDets[catIdx] = list;
                    }
                    list.Add(d);
                }

                foreach (var kv in catDets)
                {
                    buckets[kv.Key].Add(item.WithResults(kv.Value));
                }
                if (uncategorizedDets.Count > 0)
                {
                    othersBucket.Add(item.WithResults(uncategorizedDets));
                }
            }

            for (int i = 1; i < _categories.Count; i++)
            {
                SetExtraItems(i - 1, buckets[i]);
            }
            SetExtraItems(_categories.Count - 1, othersBucket);

            bool hasAny = ActivePassthroughResults.Count > 0;
            for (int i = 0; i < buckets.Length && !hasAny; i++)
            {
                if (buckets[i].Count > 0) hasAny = true;
            }
            ScalarOutputsByName["has_positive"] = hasAny;
            return buckets[0];
        }

        private List<string> ReadCategories()
        {
            var cats = new List<string>();
            if (Properties != null && Properties.TryGetValue("categories", out object v) && v != null)
            {
                JArray ja = v as JArray;
                if (ja == null && !(v is string))
                {
                    try { ja = JArray.FromObject(v); } catch { }
                }
                if (ja != null)
                {
                    foreach (var o in ja)
                    {
                        if (o == null) continue;
                        var s = o.ToString().Trim();
                        if (!string.IsNullOrWhiteSpace(s)) cats.Add(s);
                    }
                }
            }
            return cats;
        }
    }


    /// <summary>
    /// 模块名称：结果过滤（高级）
    /// 高级结果过滤：支持按 bbox/rbox 的 w/h、bbox 面积、mask 面积过滤。
    /// 通过主通道输出通过项；通过 ExtraOutputs[0] 输出未通过项；同时保持图像一致。
    /// </summary>
    public class ResultFilterAdvanced : BaseModule
    {
        static ResultFilterAdvanced()
        {
            ModuleRegistry.Register("post_process/result_filter_advanced", typeof(ResultFilterAdvanced));
            ModuleRegistry.Register("features/result_filter_advanced", typeof(ResultFilterAdvanced));
        }

        public ResultFilterAdvanced(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            bool enableBBoxWh = ReadBool("enable_bbox_wh", false);
            bool enableRBoxWh = ReadBool("enable_rbox_wh", false);
            bool enableBBoxArea = ReadBool("enable_bbox_area", false);
            bool enableMaskArea = ReadBool("enable_mask_area", false);

            double? bboxWMin = ReadNullableDouble("bbox_w_min");
            double? bboxWMax = ReadNullableDouble("bbox_w_max");
            double? bboxHMin = ReadNullableDouble("bbox_h_min");
            double? bboxHMax = ReadNullableDouble("bbox_h_max");

            double? rboxWMin = ReadNullableDouble("rbox_w_min");
            double? rboxWMax = ReadNullableDouble("rbox_w_max");
            double? rboxHMin = ReadNullableDouble("rbox_h_min");
            double? rboxHMax = ReadNullableDouble("rbox_h_max");

            double? bboxAreaMin = ReadNullableDouble("bbox_area_min");
            double? bboxAreaMax = ReadNullableDouble("bbox_area_max");
            double? maskAreaMin = ReadNullableDouble("mask_area_min");
            double? maskAreaMax = ReadNullableDouble("mask_area_max");
            bool noFilter = !enableBBoxWh && !enableRBoxWh && !enableBBoxArea && !enableMaskArea;
            var maskAreaCache = enableMaskArea ? new Dictionary<JToken, double>(new JTokenEqualityComparer()) : null;

            var passItems = new List<FlowItem>();
            var failItems = new List<FlowItem>();

            foreach (var item in items)
            {
                if (!item.HasLocalEntry || item.Image == null) continue;
                bool hadNullSamples = item.RawEntry != null &&
                    (item.RawEntry["sample_results"] == null || item.RawEntry["sample_results"].Type == JTokenType.Null);

                if (noFilter)
                {
                    if (item.Results.Count > 0 || hadNullSamples)
                    {
                        passItems.Add(item);
                    }
                    continue;
                }

                var passList = new List<JToken>();
                var failList = new List<JToken>();
                foreach (var token in item.Results)
                {
                    if (!(token is JObject s)) continue;
                    if (EvaluateAdvancedFilterPass(
                        s,
                        enableBBoxWh,
                        enableRBoxWh,
                        enableBBoxArea,
                        enableMaskArea,
                        bboxWMin,
                        bboxWMax,
                        bboxHMin,
                        bboxHMax,
                        rboxWMin,
                        rboxWMax,
                        rboxHMin,
                        rboxHMax,
                        bboxAreaMin,
                        bboxAreaMax,
                        maskAreaMin,
                        maskAreaMax,
                        maskAreaCache))
                    {
                        passList.Add(s);
                    }
                    else
                    {
                        failList.Add(s);
                    }
                }

                if (passList.Count > 0 || hadNullSamples)
                {
                    passItems.Add(item.WithResults(passList));
                }
                if (failList.Count > 0)
                {
                    failItems.Add(item.WithResults(failList));
                }
            }

            SetExtraItems(0, failItems, passthroughResults: new List<JToken>());
            return passItems;
        }

        private static bool EvaluateAdvancedFilterPass(
            JObject s,
            bool enableBBoxWh,
            bool enableRBoxWh,
            bool enableBBoxArea,
            bool enableMaskArea,
            double? bboxWMin,
            double? bboxWMax,
            double? bboxHMin,
            double? bboxHMax,
            double? rboxWMin,
            double? rboxWMax,
            double? rboxHMin,
            double? rboxHMax,
            double? bboxAreaMin,
            double? bboxAreaMax,
            double? maskAreaMin,
            double? maskAreaMax,
            Dictionary<JToken, double> maskAreaCache)
        {
            if (s == null) return false;

            bool withAngle = s.Value<bool?>("with_angle") ?? false;
            var bbox = s["bbox"] as JArray;
            double w = 0.0, h = 0.0;
            bool hasWH = false;
            if (bbox != null && bbox.Count >= 4)
            {
                try
                {
                    w = Math.Abs(bbox[2].Value<double>());
                    h = Math.Abs(bbox[3].Value<double>());
                    hasWH = true;
                }
                catch { hasWH = false; }
            }

            double bboxArea = hasWH ? (w * h) : 0.0;

            bool pass = true;
            if (enableBBoxWh && hasWH)
            {
                pass = pass && InRange(w, bboxWMin, bboxWMax) && InRange(h, bboxHMin, bboxHMax);
            }
            if (enableRBoxWh && hasWH && withAngle)
            {
                pass = pass && InRange(w, rboxWMin, rboxWMax) && InRange(h, rboxHMin, rboxHMax);
            }
            if (enableBBoxArea && hasWH)
            {
                pass = pass && InRange(bboxArea, bboxAreaMin, bboxAreaMax);
            }
            if (pass && enableMaskArea)
            {
                var maskToken = s["mask_rle"];
                double maskArea = 0.0;
                if (maskAreaCache != null && maskToken != null)
                {
                    if (!maskAreaCache.TryGetValue(maskToken, out maskArea))
                    {
                        maskArea = MaskRleUtils.CalculateMaskArea(maskToken);
                        maskAreaCache[maskToken] = maskArea;
                    }
                }
                else
                {
                    maskArea = MaskRleUtils.CalculateMaskArea(maskToken);
                }
                if (maskArea > 0)
                {
                    pass = pass && InRange(maskArea, maskAreaMin, maskAreaMax);
                }
            }

            return pass;
        }

        private static bool InRange(double v, double? minV, double? maxV)
        {
            if (minV.HasValue && v < minV.Value) return false;
            if (maxV.HasValue && v > maxV.Value) return false;
            return true;
        }

        private bool ReadBool(string key, bool dv)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                try { return Convert.ToBoolean(v); } catch { return dv; }
            }
            return dv;
        }

        private double? ReadNullableDouble(string key)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                double x;
                if (double.TryParse(v.ToString(), out x)) return x;
            }
            return null;
        }
    }

    /// <summary>
    /// 统计结果个数，并将完整输入分别输出到全部、通过、排除三组端口。
    /// 新配置使用 min_count/max_count 闭区间；旧配置存在 count_type/only_count 时保留原逻辑。
    /// </summary>
    public class CountResults : BaseModule
    {
        static CountResults()
        {
            ModuleRegistry.Register("post_process/count_results", typeof(CountResults));
            ModuleRegistry.Register("features/count_results", typeof(CountResults));
        }

        public CountResults(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();
            bool onlyLocal = ReadBoolValue("only_local", true);
            bool legacyConfig = Properties.ContainsKey("count_type") || Properties.ContainsKey("only_count");
            int defaultCount = legacyConfig ? 0 : 1;
            int minCount = ReadNonNegativeInt("min_count", defaultCount);
            int maxCount = ReadNonNegativeInt("max_count", defaultCount);

            if (!legacyConfig && minCount > maxCount)
            {
                throw new ArgumentException("min_count 必须小于等于 max_count");
            }

            int total = 0;
            foreach (JToken token in results)
            {
                var entry = token as JObject;
                if (entry == null) continue;
                bool isLocal = string.Equals((string)entry["type"], "local", StringComparison.Ordinal);
                if (onlyLocal && !isLocal) continue;

                if (isLocal)
                {
                    var detections = entry["sample_results"] as JArray;
                    if (detections != null)
                    {
                        total += detections.OfType<JObject>().Count();
                    }
                }
                else
                {
                    total++;
                }
            }

            bool ok;
            if (legacyConfig)
            {
                string countType = ReadText("count_type", "greater").Trim().ToLowerInvariant();
                int onlyCount = ReadNonNegativeInt("only_count", 0);
                if (countType == "equal") ok = total == onlyCount;
                else if (countType == "greater") ok = total > minCount;
                else if (countType == "less") ok = total < maxCount;
                else ok = total >= minCount;
            }
            else
            {
                ok = minCount <= total && total <= maxCount;
            }

            ScalarOutputsByName["count"] = total;
            ScalarOutputsByName["ok"] = ok;
            ExtraOutputs.Add(new ModuleChannel(
                ok ? images : new List<ModuleImage>(),
                ok ? results : new JArray()));
            ExtraOutputs.Add(new ModuleChannel(
                ok ? new List<ModuleImage>() : images,
                ok ? new JArray() : results));
            return new ModuleIO(images, results);
        }

        private bool ReadBoolValue(string key, bool defaultValue)
        {
            if (Properties.TryGetValue(key, out object value) && value != null)
            {
                try { return Convert.ToBoolean(value); } catch { }
            }
            return defaultValue;
        }

        private int ReadNonNegativeInt(string key, int defaultValue)
        {
            if (Properties.TryGetValue(key, out object value) && value != null)
            {
                try { return Math.Max(0, (int)Convert.ToDouble(value)); } catch { }
            }
            return Math.Max(0, defaultValue);
        }

        private string ReadText(string key, string defaultValue)
        {
            if (Properties.TryGetValue(key, out object value) && value != null)
            {
                return value.ToString();
            }
            return defaultValue;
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

    /// <summary>
    /// 模块名称：文本替换
    /// 特征/文本替换：根据映射表替换识别结果（category_name）中的字符或子串。
    /// 注册名：features/text_replacement
    /// properties:
    /// - mapping: Dict[string, string] 或 JSON 字符串，按 key->value 执行 str.Replace
    ///
    /// 行为：
    /// - 仅处理 type == "local" 的结果；图像透传不变；未配置或无效映射时直接透传。
    /// - 对每个 sample_result 的 category_name（字符串）进行多轮替换；若修改则写回。
    /// </summary>
    public class TextReplacement : BaseModule
    {
        private readonly Dictionary<string, string> _mapping;

        static TextReplacement()
        {
            ModuleRegistry.Register("post_process/text_replacement", typeof(TextReplacement));
            ModuleRegistry.Register("features/text_replacement", typeof(TextReplacement));
        }

        public TextReplacement(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
            _mapping = ReadMapping(Properties);
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();

            var mapping = _mapping;
            if (mapping == null || mapping.Count == 0)
            {
                // 无有效映射，直接透传
                return new ModuleIO(images, results);
            }

            var outResults = new JArray();

            foreach (var token in results)
            {
                var entry = token as JObject;
                if (entry == null)
                {
                    outResults.Add(token);
                    continue;
                }

                var typeStr = entry.Value<string>("type") ?? string.Empty;
                if (!string.Equals(typeStr, "local", StringComparison.OrdinalIgnoreCase))
                {
                    outResults.Add(entry);
                    continue;
                }

                var dets = entry["sample_results"] as JArray;
                if (dets == null)
                {
                    outResults.Add(entry);
                    continue;
                }

                var newDets = new JArray();
                foreach (var dToken in dets)
                {
                    var d = dToken as JObject;
                    if (d == null)
                    {
                        newDets.Add(dToken);
                        continue;
                    }

                    var catToken = d["category_name"];
                    if (catToken != null && catToken.Type == JTokenType.String)
                    {
                        string cat = catToken.ToString();
                        string newCat = ApplyMapping(cat, mapping);
                        if (!string.Equals(cat, newCat, StringComparison.Ordinal))
                        {
                            var d2 = (JObject)d.DeepClone();
                            d2["category_name"] = newCat;
                            newDets.Add(d2);
                        }
                        else
                        {
                            newDets.Add(d);
                        }
                    }
                    else
                    {
                        newDets.Add(d);
                    }
                }

                var entryNew = (JObject)entry.DeepClone();
                entryNew["sample_results"] = newDets;
                outResults.Add(entryNew);
            }

            return new ModuleIO(images, outResults);
        }

        private static string ApplyMapping(string input, Dictionary<string, string> mapping)
        {
            if (string.IsNullOrEmpty(input) || mapping == null || mapping.Count == 0) return input;
            string s = input;
            foreach (var kv in mapping)
            {
                if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null && s.IndexOf(kv.Key, StringComparison.Ordinal) >= 0)
                {
                    s = s.Replace(kv.Key, kv.Value);
                }
            }
            return s;
        }

        private static Dictionary<string, string> ReadMapping(Dictionary<string, object> props)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (props == null) return dict;

            if (!props.TryGetValue("mapping", out object v) || v == null) return dict;

            try
            {
                // 1) JObject
                var jobj = v as JObject;
                if (jobj != null)
                {
                    foreach (var p in jobj)
                    {
                        var key = p.Key;
                        if (string.IsNullOrEmpty(key)) continue;
                        var val = p.Value != null ? p.Value.ToString() : "";
                        dict[key] = val ?? "";
                    }
                    return dict;
                }

                // 2) Dictionary<string, object>
                var dso = v as Dictionary<string, object>;
                if (dso != null)
                {
                    foreach (var kv in dso)
                    {
                        if (string.IsNullOrEmpty(kv.Key)) continue;
                        dict[kv.Key] = kv.Value != null ? kv.Value.ToString() : "";
                    }
                    return dict;
                }

                // 3) JSON 字符串
                var str = v as string;
                if (str == null && v is JValue jv && jv.Type == JTokenType.String)
                {
                    str = jv.ToString();
                }
                if (!string.IsNullOrEmpty(str))
                {
                    try
                    {
                        var parsed = JObject.Parse(str);
                        foreach (var p in parsed)
                        {
                            var key = p.Key;
                            if (string.IsNullOrEmpty(key)) continue;
                            var val = p.Value != null ? p.Value.ToString() : "";
                            dict[key] = val ?? "";
                        }
                        return dict;
                    }
                    catch
                    {
                        // 非 JSON 字符串则忽略
                    }
                }

                // 4) 其它 IDictionary 兼容
                var idict = v as System.Collections.IDictionary;
                if (idict != null)
                {
                    foreach (var keyObj in idict.Keys)
                    {
                        var key = keyObj != null ? keyObj.ToString() : null;
                        if (string.IsNullOrEmpty(key)) continue;
                        var valObj = idict[keyObj];
                        dict[key] = valObj != null ? valObj.ToString() : "";
                    }
                }
            }
            catch
            {
                // 任何解析异常，按空映射处理
            }

            return dict;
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

    /// <summary>
    /// 模块名称：结果标签合并
    /// 对齐 Python: post_process/result_label_merge
    /// - 输入两路 (image, results)，要求是同一组图像
    /// - 输出 image 透传第 2 路；results 以第 2 路为基准
    /// - 将第 2 路 local 条目中的 category_name 改为：
    ///   first_label + fixed_text + second_label
    /// </summary>
    public class ResultLabelMerge : BaseModule
    {
        static ResultLabelMerge()
        {
            ModuleRegistry.Register("post_process/result_label_merge", typeof(ResultLabelMerge));
            ModuleRegistry.Register("features/result_label_merge", typeof(ResultLabelMerge));
        }

        public ResultLabelMerge(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var imagesA = imageList ?? new List<ModuleImage>();
            var resultsA = resultList ?? new JArray();

            // Python 侧第二路来自 extra_inputs_in[1]；C# 执行器中的扩展路仅包含“额外输入”，
            // 因此这里取 ExtraInputsIn[0] 作为第二路。
            var pair1 = (ExtraInputsIn != null && ExtraInputsIn.Count > 0) ? ExtraInputsIn[0] : null;
            var imagesB = pair1 != null ? (pair1.ImageList ?? new List<ModuleImage>()) : new List<ModuleImage>();
            var resultsB = pair1 != null ? (pair1.ResultList ?? new JArray()) : new JArray();

            if (imagesA.Count == 0 && resultsA.Count == 0 && imagesB.Count == 0 && resultsB.Count == 0)
            {
                return new ModuleIO(new List<ModuleImage>(), new JArray());
            }

            if (imagesB.Count == 0)
            {
                throw new InvalidOperationException("结果标签合并需要第2路输入（image_2/results_2）。");
            }

            var relations = GetFlowRelations();
            relations.RegisterImages(imagesA);
            relations.RegisterImages(imagesB);

            if (imagesA.Count > 0 && !relations.AreGroupsRelated(imagesA, imagesB))
            {
                if (imagesA.Count != imagesB.Count)
                {
                    throw new InvalidOperationException(
                        string.Format("两路输入图像数量不一致: {0} vs {1}", imagesA.Count, imagesB.Count)
                    );
                }
                for (int i = 0; i < imagesA.Count; i++)
                {
                    if (!ImageSignature(imagesA[i]).Equals(ImageSignature(imagesB[i])))
                    {
                        throw new InvalidOperationException(string.Format("两路输入图像来源不一致，index={0}", i));
                    }
                }
            }

            string fixedText = GetPropertyString("fixed_text", string.Empty);
            bool useTop1 = GetPropertyBool("use_first_score_top1", true);

            var lookupA = LookupResults(resultsA, imagesA, allowParent: true);
            var outResults = new JArray();
            foreach (var token in resultsB)
            {
                var entry = token as JObject;
                if (entry == null || !FlowIndex.IsLocalEntry(entry))
                {
                    outResults.Add(token);
                    continue;
                }

                string prefix = string.Empty;
                var matchedA = lookupA.MatchEntries(entry, images: imagesB);
                for (int mi = 0; mi < matchedA.Count; mi++)
                {
                    string candidate = PickFirstLabel(matchedA[mi]["sample_results"] as JArray, useTop1);
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        prefix = candidate;
                        break;
                    }
                }

                var dets = entry["sample_results"] as JArray;
                if (dets == null || string.IsNullOrEmpty(prefix))
                {
                    outResults.Add(entry);
                    continue;
                }

                var newDets = new JArray();
                foreach (var dToken in dets)
                {
                    var d = dToken as JObject;
                    if (d == null)
                    {
                        newDets.Add(dToken);
                        continue;
                    }

                    var cat = d["category_name"]?.ToString();
                    if (cat == null)
                    {
                        newDets.Add(d);
                        continue;
                    }

                    var d2 = (JObject)d.DeepClone();
                    d2["category_name"] = prefix + fixedText + cat;
                    newDets.Add(d2);
                }

                var e2 = (JObject)entry.DeepClone();
                e2["sample_results"] = newDets;
                outResults.Add(e2);
            }

            return new ModuleIO(imagesB, outResults);
        }

        private string GetPropertyString(string key, string defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                return v.ToString();
            }
            return defaultValue;
        }

        private bool GetPropertyBool(string key, bool defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                if (v is bool b) return b;
                if (bool.TryParse(v.ToString(), out bool pb)) return pb;
            }
            return defaultValue;
        }

        private static int SafeInt(JToken token, int defaultValue)
        {
            if (token == null || token.Type == JTokenType.Null) return defaultValue;
            try { return token.Value<int>(); } catch { return defaultValue; }
        }

        private static double SafeScore(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return 0.0;
            try { return token.Value<double>(); } catch { return 0.0; }
        }

        private static string PickFirstLabel(JArray dets, bool useTop1)
        {
            if (dets == null || dets.Count == 0) return null;
            var candidates = new List<JObject>();
            foreach (var dToken in dets)
            {
                var d = dToken as JObject;
                if (d == null) continue;
                if (d["category_name"] == null || d["category_name"].Type != JTokenType.String) continue;
                candidates.Add(d);
            }
            if (candidates.Count == 0) return null;

            if (!useTop1)
            {
                return candidates[0].Value<string>("category_name");
            }

            JObject top = candidates[0];
            double topScore = SafeScore(top["score"]);
            for (int i = 1; i < candidates.Count; i++)
            {
                var cur = candidates[i];
                double curScore = SafeScore(cur["score"]);
                if (curScore > topScore)
                {
                    top = cur;
                    topScore = curScore;
                }
            }
            return top.Value<string>("category_name");
        }

        private static string ImageSignature(ModuleImage im)
        {
            if (im == null) return "null";
            string ts = string.Empty;
            try
            {
                ts = im.TransformState != null ? JObject.FromObject(im.TransformState.ToDict()).ToString(Newtonsoft.Json.Formatting.None) : string.Empty;
            }
            catch
            {
                ts = string.Empty;
            }
            return string.Format("module|{0}|{1}", im.OriginalIndex, ts);
        }
    }

    /// <summary>
    /// 模块名称：BBox 重叠去重
    /// 对齐 Python: post_process/bbox_iou_dedup
    /// - 仅处理 type == "local" 的条目
    /// - 支持普通框 bbox=[x,y,w,h]（内部转为 xyxy）、5 元素旋转框 [cx,cy,w,h,angle_rad]、
    ///   带 with_angle/angle 的 4 元素旋转框及字典 {cx,cy,w,h,angle/theta}，按分组与保留策略（keep_strategy）排序去重
    /// - keep_strategy 支持 large_area（默认，面积大优先）/ small_area（面积小优先）/ high_confidence（置信度高优先）
    /// - metric 支持 iou / ios；per_category 控制是否按类别分别去重
    /// - cross_model 默认 true：跨不同模型分支按原图指纹分组，并将框几何映射到原图坐标比较；false 时按 index/origin_index/transform 严格分组
    /// </summary>
    public class BBoxIoUDedup : BaseModule
    {
        private sealed class BoxGeometry
        {
            public bool IsRotated;
            public double[] Xyxy;
            public Point2f[] Polygon;
            public double[] Aabb;
            public double Area;
        }

        private sealed class Candidate
        {
            public int EntryIndex;
            public int DetIndex;
            public bool IsRotated;
            public double[] Xyxy;
            public Point2f[] Polygon;
            public double[] Aabb;
            public double Area;
            public bool HasScore;
            public double Score;
        }

        static BBoxIoUDedup()
        {
            ModuleRegistry.Register("post_process/bbox_iou_dedup", typeof(BBoxIoUDedup));
            ModuleRegistry.Register("features/bbox_iou_dedup", typeof(BBoxIoUDedup));
        }

        public BBoxIoUDedup(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();

            string metric = NormalizeMetric(GetPropertyString("metric", "iou"));
            double threshold = Clamp01(GetPropertyDouble("iou_threshold", 0.2));
            string keepStrategy = NormalizeKeepStrategy(GetPropertyString("keep_strategy", "large_area"));
            bool perCategory = GetPropertyBool("per_category", true);
            bool crossModel = GetPropertyBool("cross_model", true);
            var imageGroups = crossModel ? BuildImageGroupsByIndex(images) : new Dictionary<int, string>();
            string singleImageGroup = null;
            if (imageGroups.Count > 0)
            {
                var uniqueGroups = new List<string>();
                foreach (string group in imageGroups.Values)
                {
                    if (!uniqueGroups.Contains(group)) uniqueGroups.Add(group);
                }
                if (uniqueGroups.Count == 1) singleImageGroup = uniqueGroups[0];
            }

            var keepFlags = new Dictionary<int, List<bool>>();
            var grouped = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);

            for (int entryIdx = 0; entryIdx < results.Count; entryIdx++)
            {
                var entry = results[entryIdx] as JObject;
                if (entry == null) continue;
                if (!string.Equals(entry.Value<string>("type"), "local", StringComparison.OrdinalIgnoreCase)) continue;

                var dets = entry["sample_results"] as JArray;
                if (dets == null) continue;

                var flags = new List<bool>(dets.Count);
                for (int i = 0; i < dets.Count; i++) flags.Add(true);
                keepFlags[entryIdx] = flags;

                int idx = SafeInt(entry["index"], -1);
                int originIdx = SafeInt(entry["origin_index"], idx);
                string transformSig = TransformGroupKey(entry["transform"]);
                string entryGroupKey = crossModel
                    ? BuildCrossModelGroupKey(entry, imageGroups, singleImageGroup)
                    : BuildStrictGroupKey(idx, originIdx, transformSig);

                for (int detIdx = 0; detIdx < dets.Count; detIdx++)
                {
                    var det = dets[detIdx] as JObject;
                    if (det == null) continue;

                    if (!TryExtractBoxGeometry(det, out BoxGeometry geom)) continue;
                    if (crossModel)
                    {
                        geom = TransformGeometryToGlobal(geom, entry["transform"]);
                    }

                    double area = geom.Area;
                    if (area <= 0.0 || double.IsNaN(area) || double.IsInfinity(area)) continue;

                    string groupKey;
                    if (perCategory)
                    {
                        string catId = SerializeTokenCompact(det["category_id"]);
                        string catName = SerializeTokenCompact(det["category_name"]);
                        groupKey = string.Format("{0}|{1}|{2}", entryGroupKey, catId, catName);
                    }
                    else
                    {
                        groupKey = entryGroupKey + "|__all__";
                    }

                    if (!grouped.TryGetValue(groupKey, out List<Candidate> list))
                    {
                        list = new List<Candidate>();
                        grouped[groupKey] = list;
                    }
                    bool hasScore = TryExtractScore(det, out double score);
                    list.Add(new Candidate
                    {
                        EntryIndex = entryIdx,
                        DetIndex = detIdx,
                        IsRotated = geom.IsRotated,
                        Xyxy = geom.Xyxy,
                        Polygon = geom.Polygon,
                        Aabb = geom.Aabb,
                        Area = area,
                        HasScore = hasScore,
                        Score = score
                    });
                }
            }

            int removedCount = 0;
            foreach (var kv in grouped)
            {
                var items = kv.Value;
                items.Sort((a, b) =>
                {
                    int cmpPrimary;
                    if (keepStrategy == "small_area")
                    {
                        cmpPrimary = a.Area.CompareTo(b.Area);
                    }
                    else if (keepStrategy == "high_confidence")
                    {
                        cmpPrimary = b.HasScore.CompareTo(a.HasScore);
                        if (cmpPrimary == 0 && a.HasScore)
                        {
                            cmpPrimary = b.Score.CompareTo(a.Score);
                        }
                    }
                    else
                    {
                        cmpPrimary = b.Area.CompareTo(a.Area);
                    }
                    if (cmpPrimary != 0) return cmpPrimary;
                    int cmpEntry = a.EntryIndex.CompareTo(b.EntryIndex);
                    if (cmpEntry != 0) return cmpEntry;
                    return a.DetIndex.CompareTo(b.DetIndex);
                });

                var keptItems = new List<Candidate>();
                foreach (var item in items)
                {
                    bool shouldDrop = false;
                    for (int i = 0; i < keptItems.Count; i++)
                    {
                        if (IsCandidateOverlapExceeded(item, keptItems[i], threshold, metric))
                        {
                            shouldDrop = true;
                            break;
                        }
                    }

                    if (shouldDrop)
                    {
                        if (keepFlags.TryGetValue(item.EntryIndex, out List<bool> flags) &&
                            item.DetIndex >= 0 &&
                            item.DetIndex < flags.Count)
                        {
                            flags[item.DetIndex] = false;
                        }
                        removedCount++;
                        continue;
                    }

                    keptItems.Add(item);
                }
            }

            int keptCount = 0;
            var outResults = new JArray();
            for (int entryIdx = 0; entryIdx < results.Count; entryIdx++)
            {
                var entry = results[entryIdx] as JObject;
                if (entry == null || !string.Equals(entry.Value<string>("type"), "local", StringComparison.OrdinalIgnoreCase))
                {
                    outResults.Add(results[entryIdx]);
                    continue;
                }

                var dets = entry["sample_results"] as JArray;
                if (dets == null)
                {
                    outResults.Add(entry);
                    continue;
                }

                if (!keepFlags.TryGetValue(entryIdx, out List<bool> flags) || flags == null)
                {
                    keptCount += dets.Count;
                    outResults.Add(entry);
                    continue;
                }

                var newDets = new JArray();
                for (int detIdx = 0; detIdx < dets.Count; detIdx++)
                {
                    if (detIdx < flags.Count && flags[detIdx])
                    {
                        newDets.Add(dets[detIdx]);
                    }
                }
                keptCount += newDets.Count;

                if (newDets.Count == dets.Count)
                {
                    outResults.Add(entry);
                    continue;
                }

                var newEntry = (JObject)entry.DeepClone();
                newEntry["sample_results"] = newDets;
                outResults.Add(newEntry);
            }

            ScalarOutputsByName["kept_count"] = keptCount;
            ScalarOutputsByName["removed_count"] = removedCount;

            return new ModuleIO(images, outResults);
        }

        private string GetPropertyString(string key, string defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                string s = v.ToString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
            return defaultValue;
        }

        private static Dictionary<int, string> BuildImageGroupsByIndex(List<ModuleImage> images)
        {
            var groups = new Dictionary<int, string>();
            if (images == null) return groups;

            for (int i = 0; i < images.Count; i++)
            {
                string fingerprint = ImageFingerprint(images[i]);
                if (!string.IsNullOrEmpty(fingerprint))
                {
                    groups[i] = fingerprint;
                }
            }
            return groups;
        }

        private static string BuildCrossModelGroupKey(JObject entry, Dictionary<int, string> imageGroups, string singleImageGroup)
        {
            int idx = SafeInt(entry["index"], -1);
            int originIdx = SafeInt(entry["origin_index"], idx);

            string group;
            if (imageGroups != null)
            {
                if (imageGroups.TryGetValue(originIdx, out group)) return "image|" + group;
                if (imageGroups.TryGetValue(idx, out group)) return "image|" + group;
            }

            if (!string.IsNullOrEmpty(singleImageGroup)) return "image|" + singleImageGroup;
            string transformSig = TransformGroupKey(entry["transform"]);
            return BuildStrictGroupKey(idx, originIdx, transformSig);
        }

        private static string BuildStrictGroupKey(int idx, int originIdx, string transformSig)
        {
            return string.Format("{0}|{1}|{2}", idx, originIdx, transformSig);
        }

        private static string ImageFingerprint(ModuleImage image)
        {
            try
            {
                if (image == null) return null;
                Mat mat = image.OriginalImage;
                if (mat == null || mat.Empty()) mat = image.ImageObject;
                if (mat == null || mat.Empty()) return null;

                using (var md5 = MD5.Create())
                {
                    string header = string.Format(
                        "{0}x{1}x{2}:{3}",
                        mat.Rows,
                        mat.Cols,
                        mat.Channels(),
                        mat.Type());
                    AppendBytes(md5, Encoding.UTF8.GetBytes(header));

                    const int patchHeight = 8;
                    const int patchWidth = 8;
                    var coords = new[]
                    {
                        Tuple.Create(0, 0),
                        Tuple.Create(0, Math.Max(0, mat.Cols - patchWidth)),
                        Tuple.Create(Math.Max(0, mat.Rows - patchHeight), 0),
                        Tuple.Create(Math.Max(0, mat.Rows - patchHeight), Math.Max(0, mat.Cols - patchWidth)),
                        Tuple.Create(Math.Max(0, mat.Rows / 2 - patchHeight / 2), Math.Max(0, mat.Cols / 2 - patchWidth / 2))
                    };

                    foreach (var coord in coords)
                    {
                        int yy = coord.Item1;
                        int xx = coord.Item2;
                        int width = Math.Min(patchWidth, mat.Cols - xx);
                        int height = Math.Min(patchHeight, mat.Rows - yy);
                        if (width <= 0 || height <= 0) continue;

                        using (var patch = new Mat(mat, new Rect(xx, yy, width, height)))
                        using (var contiguous = patch.Clone())
                        {
                            long byteCountLong = contiguous.Total() * contiguous.ElemSize();
                            if (byteCountLong <= 0 || byteCountLong > int.MaxValue) continue;
                            var bytes = new byte[(int)byteCountLong];
                            Marshal.Copy(contiguous.Data, bytes, 0, bytes.Length);
                            AppendBytes(md5, bytes);
                        }
                    }

                    md5.TransformFinalBlock(new byte[0], 0, 0);
                    return BitConverter.ToString(md5.Hash).Replace("-", "").ToLowerInvariant();
                }
            }
            catch
            {
                return null;
            }
        }

        private static void AppendBytes(HashAlgorithm hash, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return;
            hash.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }

        private double GetPropertyDouble(string key, double defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                try { return Convert.ToDouble(v); } catch { }
            }
            return defaultValue;
        }

        private bool GetPropertyBool(string key, bool defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object v) && v != null)
            {
                if (v is bool b) return b;
                string s = v.ToString();
                if (bool.TryParse(s, out bool pb)) return pb;
                if (int.TryParse(s, out int pi)) return pi != 0;
                s = (s ?? string.Empty).Trim().ToLowerInvariant();
                if (s == "yes" || s == "y" || s == "on") return true;
                if (s == "no" || s == "n" || s == "off") return false;
            }
            return defaultValue;
        }

        private static int SafeInt(JToken token, int defaultValue)
        {
            if (token == null || token.Type == JTokenType.Null) return defaultValue;
            try { return token.Value<int>(); } catch { return defaultValue; }
        }

        private static double SafeDouble(JToken token, double defaultValue)
        {
            if (token == null || token.Type == JTokenType.Null) return defaultValue;
            try { return token.Value<double>(); } catch { return defaultValue; }
        }

        private static string SerializeTokenCompact(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return "null";
            try { return token.ToString(Newtonsoft.Json.Formatting.None); } catch { return token.ToString(); }
        }

        private static string TransformGroupKey(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return "__global__";
            if (IsIdentityTransform(token as JObject)) return "__global__";
            return SerializeTokenCompact(token);
        }

        private static bool IsIdentityTransform(JObject transform)
        {
            if (transform == null) return false;

            bool hasOriginalSize = TryReadOriginalSize(transform, out int originalW, out int originalH);
            bool hasCrop = TryReadCropBox(transform, out int cropX, out int cropY, out int cropW, out int cropH);
            bool hasOutput = TryReadOutputSize(transform, out int outputW, out int outputH);
            bool hasAffine = TryReadAffine(transform, out double[] affine);

            if (!hasCrop && !hasAffine)
            {
                return hasOriginalSize;
            }

            if (hasCrop)
            {
                if (cropX != 0 || cropY != 0) return false;
                if (hasOutput && (outputW != cropW || outputH != cropH)) return false;
                if (hasOriginalSize && (cropW != originalW || cropH != originalH)) return false;
            }
            else if (hasOutput && hasOriginalSize && (outputW != originalW || outputH != originalH))
            {
                return false;
            }

            if (hasAffine && !IsIdentityAffine(affine)) return false;
            return hasAffine || hasCrop;
        }

        private static bool TryReadOriginalSize(JObject transform, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (transform == null) return false;

            var originalSize = transform["original_size"] as JArray;
            if (originalSize != null && originalSize.Count >= 2)
            {
                width = SafeInt(originalSize[0], 0);
                height = SafeInt(originalSize[1], 0);
                return width > 0 && height > 0;
            }

            width = SafeInt(transform["original_width"], 0);
            height = SafeInt(transform["original_height"], 0);
            return width > 0 && height > 0;
        }

        private static bool TryReadCropBox(JObject transform, out int x, out int y, out int width, out int height)
        {
            x = 0;
            y = 0;
            width = 0;
            height = 0;
            var crop = transform?["crop_box"] as JArray;
            if (crop == null || crop.Count < 4) return false;
            x = SafeInt(crop[0], 0);
            y = SafeInt(crop[1], 0);
            width = SafeInt(crop[2], 0);
            height = SafeInt(crop[3], 0);
            return width > 0 && height > 0;
        }

        private static bool TryReadOutputSize(JObject transform, out int width, out int height)
        {
            width = 0;
            height = 0;
            var output = transform?["output_size"] as JArray;
            if (output == null || output.Count < 2) return false;
            width = SafeInt(output[0], 0);
            height = SafeInt(output[1], 0);
            return width > 0 && height > 0;
        }

        private static bool TryReadAffine(JObject transform, out double[] affine)
        {
            affine = null;
            var flat = transform?["affine_2x3"] as JArray;
            if (flat != null && flat.Count >= 6)
            {
                affine = new[]
                {
                    SafeDouble(flat[0], 0.0),
                    SafeDouble(flat[1], 0.0),
                    SafeDouble(flat[2], 0.0),
                    SafeDouble(flat[3], 0.0),
                    SafeDouble(flat[4], 0.0),
                    SafeDouble(flat[5], 0.0)
                };
                return true;
            }

            var matrix = transform?["affine_matrix"] as JArray;
            if (matrix == null || matrix.Count < 2) return false;
            var row0 = matrix[0] as JArray;
            var row1 = matrix[1] as JArray;
            if (row0 == null || row1 == null || row0.Count < 3 || row1.Count < 3) return false;

            affine = new[]
            {
                SafeDouble(row0[0], 0.0),
                SafeDouble(row0[1], 0.0),
                SafeDouble(row0[2], 0.0),
                SafeDouble(row1[0], 0.0),
                SafeDouble(row1[1], 0.0),
                SafeDouble(row1[2], 0.0)
            };
            return true;
        }

        private static bool IsIdentityAffine(double[] affine)
        {
            if (affine == null || affine.Length < 6) return false;
            const double eps = 1e-6;
            return Math.Abs(affine[0] - 1.0) < eps
                && Math.Abs(affine[1]) < eps
                && Math.Abs(affine[2]) < eps
                && Math.Abs(affine[3]) < eps
                && Math.Abs(affine[4] - 1.0) < eps
                && Math.Abs(affine[5]) < eps;
        }

        private static bool IsFinite(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        private static bool TryReadFiniteDouble(JToken token, out double value)
        {
            value = 0.0;
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean) return false;
            try
            {
                value = token.Value<double>();
                return IsFinite(value);
            }
            catch
            {
                return false;
            }
        }

        private static Point2f[] EnsureClockwise(Point2f[] pts)
        {
            if (pts == null || pts.Length != 4) return pts;
            double signedArea2 = 0.0;
            for (int i = 0; i < 4; i++)
            {
                int j = (i + 1) % 4;
                signedArea2 += (double)pts[i].X * pts[j].Y - (double)pts[j].X * pts[i].Y;
            }
            if (signedArea2 < 0.0)
            {
                return new[] { pts[3], pts[2], pts[1], pts[0] };
            }
            return pts;
        }

        private static Point2f[] RBoxToPolygon(double cx, double cy, double w, double h, double angleRad)
        {
            double cosA = Math.Cos(angleRad);
            double sinA = Math.Sin(angleRad);
            double hw = w * 0.5;
            double hh = h * 0.5;
            var pts = new[]
            {
                new Point2f((float)(cx - hw * cosA + hh * sinA), (float)(cy - hw * sinA - hh * cosA)),
                new Point2f((float)(cx + hw * cosA + hh * sinA), (float)(cy + hw * sinA - hh * cosA)),
                new Point2f((float)(cx + hw * cosA - hh * sinA), (float)(cy + hw * sinA + hh * cosA)),
                new Point2f((float)(cx - hw * cosA - hh * sinA), (float)(cy - hw * sinA + hh * cosA))
            };
            return EnsureClockwise(pts);
        }

        private static Point2f[] XyxyToPolygon(double[] xyxy)
        {
            return new[]
            {
                new Point2f((float)xyxy[0], (float)xyxy[1]),
                new Point2f((float)xyxy[2], (float)xyxy[1]),
                new Point2f((float)xyxy[2], (float)xyxy[3]),
                new Point2f((float)xyxy[0], (float)xyxy[3])
            };
        }

        private static double[] PolygonAabb(Point2f[] pts)
        {
            double minX = pts[0].X;
            double minY = pts[0].Y;
            double maxX = pts[0].X;
            double maxY = pts[0].Y;
            for (int i = 1; i < pts.Length; i++)
            {
                minX = Math.Min(minX, pts[i].X);
                minY = Math.Min(minY, pts[i].Y);
                maxX = Math.Max(maxX, pts[i].X);
                maxY = Math.Max(maxY, pts[i].Y);
            }
            return new[] { minX, minY, maxX, maxY };
        }

        private static bool TryExtractBoxGeometry(JObject det, out BoxGeometry geom)
        {
            geom = null;
            if (det == null) return false;
            JToken bboxToken = det["bbox"];
            if (bboxToken is JArray arr)
            {
                if (arr.Count == 5)
                {
                    if (!TryReadFiniteDouble(arr[0], out double cx) ||
                        !TryReadFiniteDouble(arr[1], out double cy) ||
                        !TryReadFiniteDouble(arr[2], out double w) ||
                        !TryReadFiniteDouble(arr[3], out double h) ||
                        !TryReadFiniteDouble(arr[4], out double angleRad))
                    {
                        return false;
                    }
                    if (w <= 0.0 || h <= 0.0) return false;
                    Point2f[] poly = RBoxToPolygon(cx, cy, w, h, angleRad);
                    geom = new BoxGeometry
                    {
                        IsRotated = true,
                        Xyxy = null,
                        Polygon = poly,
                        Aabb = PolygonAabb(poly),
                        Area = w * h
                    };
                    return true;
                }
                if (arr.Count == 4)
                {
                    bool withAngle = det["with_angle"]?.Type == JTokenType.Boolean && det["with_angle"].Value<bool>();
                    if (withAngle && TryReadFiniteDouble(det["angle"], out double angleRad) && angleRad > -99.0)
                    {
                        if (!TryReadFiniteDouble(arr[0], out double cx) ||
                            !TryReadFiniteDouble(arr[1], out double cy) ||
                            !TryReadFiniteDouble(arr[2], out double w) ||
                            !TryReadFiniteDouble(arr[3], out double h))
                        {
                            return false;
                        }
                        if (w <= 0.0 || h <= 0.0) return false;
                        Point2f[] poly = RBoxToPolygon(cx, cy, w, h, angleRad);
                        geom = new BoxGeometry
                        {
                            IsRotated = true,
                            Xyxy = null,
                            Polygon = poly,
                            Aabb = PolygonAabb(poly),
                            Area = w * h
                        };
                        return true;
                    }
                    if (!TryExtractBboxXyxy(det, out double[] xyxy)) return false;
                    geom = new BoxGeometry
                    {
                        IsRotated = false,
                        Xyxy = xyxy,
                        Polygon = null,
                        Aabb = xyxy,
                        Area = BBoxArea(xyxy)
                    };
                    return true;
                }
                return false;
            }
            if (bboxToken is JObject obj &&
                obj["cx"] != null && obj["cy"] != null && obj["w"] != null && obj["h"] != null)
            {
                if (!TryReadFiniteDouble(obj["cx"], out double cx) ||
                    !TryReadFiniteDouble(obj["cy"], out double cy) ||
                    !TryReadFiniteDouble(obj["w"], out double w) ||
                    !TryReadFiniteDouble(obj["h"], out double h))
                {
                    return false;
                }
                double angleRad = 0.0;
                JToken angTok = obj["angle"] ?? obj["theta"];
                if (angTok != null && angTok.Type != JTokenType.Null)
                {
                    if (!TryReadFiniteDouble(angTok, out angleRad)) return false;
                }
                if (w <= 0.0 || h <= 0.0) return false;
                Point2f[] poly = RBoxToPolygon(cx, cy, w, h, angleRad);
                geom = new BoxGeometry
                {
                    IsRotated = true,
                    Xyxy = null,
                    Polygon = poly,
                    Aabb = PolygonAabb(poly),
                    Area = w * h
                };
                return true;
            }
            return false;
        }

        private static bool TryExtractBboxXyxy(JObject det, out double[] bbox)
        {
            bbox = null;
            var arr = det["bbox"] as JArray;
            if (arr == null || arr.Count != 4) return false;

            if (!TryReadFiniteDouble(arr[0], out double x) ||
                !TryReadFiniteDouble(arr[1], out double y) ||
                !TryReadFiniteDouble(arr[2], out double w) ||
                !TryReadFiniteDouble(arr[3], out double h))
            {
                return false;
            }

            double x1 = x;
            double y1 = y;
            double x2 = x + w;
            double y2 = y + h;

            if (x2 < x1)
            {
                double t = x1;
                x1 = x2;
                x2 = t;
            }
            if (y2 < y1)
            {
                double t = y1;
                y1 = y2;
                y2 = t;
            }
            if (x2 <= x1 || y2 <= y1) return false;

            bbox = new[] { x1, y1, x2, y2 };
            return true;
        }

        private static BoxGeometry TransformGeometryToGlobal(BoxGeometry geom, JToken transformToken)
        {
            if (geom == null) return null;
            var transform = transformToken as JObject;
            if (transform == null || IsIdentityTransform(transform)) return geom;
            if (!TryBuildCurrentToOriginal(transform, out double[] t)) return geom;

            bool hasRotOrShear = Math.Abs(t[1]) > 1e-6 || Math.Abs(t[3]) > 1e-6;
            if (geom.IsRotated || hasRotOrShear)
            {
                Point2f[] srcPoly = geom.Polygon ?? XyxyToPolygon(geom.Xyxy);
                var dstPoly = new Point2f[4];
                for (int i = 0; i < 4; i++)
                {
                    var p = TransformPoint(t, srcPoly[i].X, srcPoly[i].Y);
                    dstPoly[i] = new Point2f((float)p.Item1, (float)p.Item2);
                }
                dstPoly = EnsureClockwise(dstPoly);
                double area = Cv2.ContourArea(dstPoly);
                if (area <= 0.0 || !IsFinite(area)) return geom;
                return new BoxGeometry
                {
                    IsRotated = true,
                    Xyxy = null,
                    Polygon = dstPoly,
                    Aabb = PolygonAabb(dstPoly),
                    Area = area
                };
            }

            var points = new[]
            {
                TransformPoint(t, geom.Xyxy[0], geom.Xyxy[1]),
                TransformPoint(t, geom.Xyxy[2], geom.Xyxy[1]),
                TransformPoint(t, geom.Xyxy[2], geom.Xyxy[3]),
                TransformPoint(t, geom.Xyxy[0], geom.Xyxy[3])
            };
            double minX = points[0].Item1;
            double minY = points[0].Item2;
            double maxX = points[0].Item1;
            double maxY = points[0].Item2;
            for (int i = 1; i < points.Length; i++)
            {
                minX = Math.Min(minX, points[i].Item1);
                minY = Math.Min(minY, points[i].Item2);
                maxX = Math.Max(maxX, points[i].Item1);
                maxY = Math.Max(maxY, points[i].Item2);
            }
            var globalXyxy = new[] { minX, minY, maxX, maxY };
            return new BoxGeometry
            {
                IsRotated = false,
                Xyxy = globalXyxy,
                Polygon = null,
                Aabb = globalXyxy,
                Area = BBoxArea(globalXyxy)
            };
        }

        private static bool IsCandidateOverlapExceeded(Candidate cand, Candidate kept, double threshold, string metric)
        {
            double[] a1 = cand.Aabb;
            double[] a2 = kept.Aabb;
            if (a1[2] <= a2[0] || a2[2] <= a1[0] || a1[3] <= a2[1] || a2[3] <= a1[1])
            {
                return false;
            }

            if (!cand.IsRotated && !kept.IsRotated)
            {
                return IsOverlapExceeded(cand.Xyxy, kept.Xyxy, threshold, metric);
            }

            Point2f[] poly1 = cand.Polygon ?? XyxyToPolygon(cand.Xyxy);
            Point2f[] poly2 = kept.Polygon ?? XyxyToPolygon(kept.Xyxy);
            double area1 = cand.Area;
            double area2 = kept.Area;
            double minArea = Math.Min(area1, area2);
            if (minArea <= 0.0) return false;

            double interArea;
            try
            {
                interArea = Cv2.IntersectConvexConvex(poly1, poly2, out Point2f[] _);
                if (!IsFinite(interArea)) interArea = 0.0;
                interArea = Math.Max(0.0, Math.Min(interArea, minArea));
            }
            catch
            {
                return IsOverlapExceeded(a1, a2, threshold, metric);
            }

            if (metric == "ios")
            {
                return (interArea / minArea) > threshold;
            }
            double union = area1 + area2 - interArea;
            if (union <= 0.0) return false;
            return (interArea / union) > threshold;
        }

        private static bool TryBuildCurrentToOriginal(JObject transform, out double[] currentToOriginal)
        {
            currentToOriginal = null;
            if (transform == null) return false;

            double[] originalToCurrent;
            var flat = transform["affine_2x3"] as JArray;
            if (flat != null && flat.Count >= 6)
            {
                originalToCurrent = new[]
                {
                    SafeDouble(flat[0], 0.0),
                    SafeDouble(flat[1], 0.0),
                    SafeDouble(flat[2], 0.0),
                    SafeDouble(flat[3], 0.0),
                    SafeDouble(flat[4], 0.0),
                    SafeDouble(flat[5], 0.0)
                };
            }
            else
            {
                if (!TryReadCropBox(transform, out int cropX, out int cropY, out _, out _)) return false;
                var matrix = transform["affine_matrix"] as JArray;
                if (matrix == null || matrix.Count < 2) return false;
                var row0 = matrix[0] as JArray;
                var row1 = matrix[1] as JArray;
                if (row0 == null || row1 == null || row0.Count < 3 || row1.Count < 3) return false;

                double a00 = SafeDouble(row0[0], 0.0);
                double a01 = SafeDouble(row0[1], 0.0);
                double a02 = SafeDouble(row0[2], 0.0);
                double a10 = SafeDouble(row1[0], 0.0);
                double a11 = SafeDouble(row1[1], 0.0);
                double a12 = SafeDouble(row1[2], 0.0);
                originalToCurrent = new[]
                {
                    a00,
                    a01,
                    a02 - a00 * cropX - a01 * cropY,
                    a10,
                    a11,
                    a12 - a10 * cropX - a11 * cropY
                };
            }

            try
            {
                currentToOriginal = TransformationState.Inverse2x3(originalToCurrent);
                return true;
            }
            catch
            {
                currentToOriginal = null;
                return false;
            }
        }

        private static Tuple<double, double> TransformPoint(double[] t, double x, double y)
        {
            if (t == null || t.Length < 6) return Tuple.Create(x, y);
            return Tuple.Create(t[0] * x + t[1] * y + t[2], t[3] * x + t[4] * y + t[5]);
        }

        private static double BBoxArea(double[] bbox)
        {
            if (bbox == null || bbox.Length < 4) return 0.0;
            return Math.Max(0.0, bbox[2] - bbox[0]) * Math.Max(0.0, bbox[3] - bbox[1]);
        }

        private static string NormalizeMetric(string metricRaw)
        {
            string m = (metricRaw ?? "iou").Trim().ToLowerInvariant();
            if (m == "ios") return "ios";
            return "iou";
        }

        private static string NormalizeKeepStrategy(string strategyRaw)
        {
            string strategy = (strategyRaw ?? "large_area").Trim().ToLowerInvariant();
            if (strategy == "small_area" || strategy == "high_confidence") return strategy;
            return "large_area";
        }

        private static bool TryExtractScore(JObject det, out double score)
        {
            score = 0.0;
            if (det == null) return false;
            JToken token = det["score"];
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean) return false;
            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            {
                score = token.Value<double>();
            }
            else if (token.Type == JTokenType.String)
            {
                if (!double.TryParse(
                    token.Value<string>(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out score))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }
            if (double.IsNaN(score) || double.IsInfinity(score))
            {
                score = 0.0;
                return false;
            }
            return true;
        }

        private static double Clamp01(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0.0;
            if (v < 0.0) return 0.0;
            if (v > 1.0) return 1.0;
            return v;
        }

        private static bool IsOverlapExceeded(double[] bbox, double[] keptBbox, double threshold, string metric)
        {
            if (string.Equals(metric, "ios", StringComparison.OrdinalIgnoreCase))
            {
                return ComputeIoS(bbox, keptBbox) > threshold;
            }
            return ComputeIoU(bbox, keptBbox) > threshold;
        }

        private static double ComputeIoU(double[] a, double[] b)
        {
            double inter = IntersectionArea(a, b);
            if (inter <= 0.0) return 0.0;
            double areaA = BBoxArea(a);
            double areaB = BBoxArea(b);
            double union = areaA + areaB - inter;
            if (union <= 0.0) return 0.0;
            return inter / union;
        }

        private static double ComputeIoS(double[] a, double[] b)
        {
            double inter = IntersectionArea(a, b);
            if (inter <= 0.0) return 0.0;
            double areaA = BBoxArea(a);
            double areaB = BBoxArea(b);
            double smaller = Math.Min(areaA, areaB);
            if (smaller <= 0.0) return 0.0;
            return inter / smaller;
        }

        private static double IntersectionArea(double[] a, double[] b)
        {
            if (a == null || b == null || a.Length < 4 || b.Length < 4) return 0.0;
            double x1 = Math.Max(a[0], b[0]);
            double y1 = Math.Max(a[1], b[1]);
            double x2 = Math.Min(a[2], b[2]);
            double y2 = Math.Min(a[3], b[3]);
            double w = Math.Max(0.0, x2 - x1);
            double h = Math.Max(0.0, y2 - y1);
            return w * h;
        }
    }

    /// <summary>
    /// 模块名称：跨模型标签合并
    /// 对齐 Python: post_process/cross_model_label_merge
    /// </summary>
    public class CrossModelLabelMerge : BaseModule
    {
        static CrossModelLabelMerge()
        {
            ModuleRegistry.Register("post_process/cross_model_label_merge", typeof(CrossModelLabelMerge));
            ModuleRegistry.Register("features/cross_model_label_merge", typeof(CrossModelLabelMerge));
        }

        public CrossModelLabelMerge(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        protected override bool PreserveInputImages { get { return true; } }

        protected override List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            if (items == null || items.Count == 0 || ExtraInputsIn == null || ExtraInputsIn.Count == 0)
            {
                return items ?? new List<FlowItem>();
            }

            string fixedText = "";
            if (Properties != null && Properties.TryGetValue("fixed_text", out object ftObj) && ftObj != null)
            {
                fixedText = ftObj.ToString() ?? "";
            }

            var otherLookups = new List<FlowResultLookup>();
            foreach (var ch in ExtraInputsIn)
            {
                if (ch == null) continue;
                otherLookups.Add(LookupResults(
                    ch.ResultList ?? new JArray(),
                    ch.ImageList ?? new List<ModuleImage>(),
                    allowParent: false,
                    allowLegacyFallback: false));
            }
            if (otherLookups.Count == 0) return items;

            var outItems = new List<FlowItem>(items.Count);
            foreach (var item in items)
            {
                if (!item.HasLocalEntry)
                {
                    outItems.Add(item);
                    continue;
                }

                string baseLabel = ExtractFirstCategoryName(item.RawEntry);
                if (string.IsNullOrEmpty(baseLabel))
                {
                    outItems.Add(item);
                    continue;
                }

                var suffixes = new List<string>();
                for (int i = 0; i < otherLookups.Count; i++)
                {
                    var matched = otherLookups[i].MatchEntries(item);
                    for (int mi = 0; mi < matched.Count; mi++)
                    {
                        string suffix = ExtractFirstCategoryName(matched[mi]);
                        if (!string.IsNullOrEmpty(suffix))
                        {
                            suffixes.Add(suffix);
                            break;
                        }
                    }
                }

                if (suffixes.Count == 0)
                {
                    outItems.Add(item);
                    continue;
                }

                string mergedLabel = MergeCategoryNames(baseLabel, suffixes, fixedText);
                bool changed = false;
                JObject metaUpdates = null;
                if (item.RawEntry != null && item.RawEntry["category_name"] != null &&
                    item.RawEntry["category_name"].Type == JTokenType.String)
                {
                    metaUpdates = new JObject { ["category_name"] = mergedLabel };
                    changed = true;
                }

                var newDets = new List<JToken>(item.Results.Count);
                for (int di = 0; di < item.Results.Count; di++)
                {
                    var det = item.Results[di] as JObject;
                    if (det != null && det["category_name"] != null && det["category_name"].Type == JTokenType.String)
                    {
                        var detCopy = (JObject)det.DeepClone();
                        detCopy["category_name"] = mergedLabel;
                        newDets.Add(detCopy);
                        changed = true;
                    }
                    else
                    {
                        newDets.Add(item.Results[di]);
                    }
                }

                outItems.Add(changed ? item.WithResults(newDets, metaUpdates) : item);
            }

            return outItems;
        }

        private static string ExtractFirstCategoryName(JObject entry)
        {
            if (entry == null) return null;

            string entryName = ValidCategoryName(entry["category_name"]);
            if (entryName != null) return entryName;

            var dets = entry["sample_results"] as JArray;
            if (dets == null) return null;

            foreach (var detToken in dets)
            {
                var det = detToken as JObject;
                if (det == null) continue;

                string detName = ValidCategoryName(det["category_name"]);
                if (detName != null) return detName;
            }

            return null;
        }

        private static string ValidCategoryName(JToken token)
        {
            if (token == null || token.Type != JTokenType.String) return null;
            string value = token.Value<string>();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static string MergeCategoryNames(string baseName, List<string> suffixes, string fixedText)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(baseName);
            foreach (var s in suffixes)
            {
                if (!string.IsNullOrEmpty(s))
                {
                    sb.Append(fixedText);
                    sb.Append(s);
                }
            }
            return sb.ToString();
        }
    }
}
