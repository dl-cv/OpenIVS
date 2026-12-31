using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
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
        protected virtual bool KeepInstanceMask => false;

        private bool _resultOutputConsumed = true;
        internal void SetResultOutputConsumed(bool consumed) => _resultOutputConsumed = consumed;
        static ImageGeneration()
        {
            ModuleRegistry.Register("pre_process/image_generation", typeof(ImageGeneration));
            ModuleRegistry.Register("features/image_generation", typeof(ImageGeneration));
        }

        public ImageGeneration(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        // 在逆映射中减去整数偏移，保留用于结果坐标的原矩阵。
        internal static void WarpCrop(Mat src, Mat dst, Mat transform, Size size)
        {
            using (var inverse = new Mat())
            {
                Cv2.InvertAffineTransform(transform, inverse);
                double a = inverse.At<double>(0, 0), b = inverse.At<double>(0, 1), x = inverse.At<double>(0, 2);
                double c = inverse.At<double>(1, 0), d = inverse.At<double>(1, 1), y = inverse.At<double>(1, 2);
                double w = size.Width - 1, h = size.Height - 1;
                int left = (int)Math.Max(0, Math.Floor(x + Math.Min(0, a*w) + Math.Min(0, b*h)) - 2);
                int top = (int)Math.Max(0, Math.Floor(y + Math.Min(0, c*w) + Math.Min(0, d*h)) - 2);
                int right = (int)Math.Min(src.Cols, Math.Ceiling(x + Math.Max(0, a*w) + Math.Max(0, b*h)) + 3);
                int bottom = (int)Math.Min(src.Rows, Math.Ceiling(y + Math.Max(0, c*w) + Math.Max(0, d*h)) + 3);
                // OpenCV 线性插值按行将平移量量化到 1/1024。临界舍入或坐标饱和时保留整图路径。
                bool safe = left >= 0 && top >= 0 && right > left && bottom > top &&
                    src.Cols < 32767 && src.Rows < 32767 && w < 32767 && h < 32767;
                // 仅在单位纵轴且坐标界内使用常数阶判定，确保浮点舍入误差远小于 1e-7；其余保留逐行核验。
                if (safe && Math.Abs(b) < 1e-12 && Math.Abs(d) == 1.0 && Math.Abs(x) < 32767 && Math.Abs(y) < 32767)
                {
                    bool Stable(double start, double step) => Math.Abs(start * 1024 - Math.Round(start * 1024))
                        + Math.Abs(step * h * 1024) < 0.5 - 1e-7;
                    safe = Stable(x, b) && Stable(y, 0);
                }
                else for (int i = 0; safe && i < size.Height; i++)
                    safe = Math.Round((b*i + x) * 1024) - left * 1024 == Math.Round((b*i + (x-left)) * 1024)
                        && Math.Round((d*i + y) * 1024) - top * 1024 == Math.Round((d*i + (y-top)) * 1024);
                if (!safe)
                {
                    Cv2.WarpAffine(src, dst, transform, size);
                    return;
                }
                inverse.Set(0, 2, x - left);
                inverse.Set(1, 2, y - top);
                using (var view = new Mat(src, new Rect(left, top, right - left, bottom - top)))
                    Cv2.WarpAffine(view, dst, inverse, size, InterpolationFlags.Linear | InterpolationFlags.WarpInverseMap);
            }
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            return ProcessCrops(imageList, resultList, new List<Mat[]>());
        }

        internal ModuleIO ProcessCrops(List<ModuleImage> imageList, JArray resultList, List<Mat[]> pending)
        {
            try
            {
                var result = GenerateCrops(imageList, resultList, pending);
                pending.Clear();
                return result;
            }
            catch
            {
                foreach (var batch in pending)
                    foreach (var crop in batch) crop?.Dispose();
                throw;
            }
        }

        private ModuleIO GenerateCrops(List<ModuleImage> imageList, JArray resultList, List<Mat[]> pending)
        {
            var imagesIn = imageList ?? new List<ModuleImage>();
            var resultsIn = resultList ?? new JArray();

            // 与 Python 侧一致的裁剪参数
            bool keepInstanceMask = KeepInstanceMask;
            bool canParallelize = GetType() == typeof(ImageGeneration) || GetType() == typeof(InstanceCrop);
            double cropExpand = keepInstanceMask ? 4.0 : 0.0;
            string cropExpandMode = "pixel";
            double cropExpandPercent = 0.0;
            double cropExpandPercentLimit = 32.0;
            int? cropW = null;
            int? cropH = null;
            int minSize = 1;
            if (Properties != null)
            {
                cropExpand = Math.Max(0.0, GetDouble(Properties, "crop_expand", cropExpand));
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

                var crops = new Mat[sampleResults.Count];
                pending.Add(crops);
                var transforms = new double[sampleResults.Count][];
                var detections = _resultOutputConsumed ? new JObject[sampleResults.Count] : null;
                void Generate(int slot)
                {
                    if (!(sampleResults[slot] is JObject srObj)) return;
                    // 每个 sr 应为一个对象结果，可能含 bbox、with_angle/angle、with_bbox
                    var bbox = srObj["bbox"] as JArray;
                    bool withAngle = srObj["with_angle"]?.Value<bool>() ?? false;
                    double angle = srObj["angle"]?.Value<double?>() ?? -100.0;
                    bool withBbox = srObj["with_bbox"]?.Value<bool?>() ?? (bbox != null && bbox.Count > 0);
                    if (!withBbox || bbox == null || bbox.Count < 4) return;

                    Mat cropped = null;
                    double[] childA2x3 = null;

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

                        using (var rotMat = Cv2.GetRotationMatrix2D(new Point2f((float)cx, (float)cy), (float)(angle * 180.0 / Math.PI), 1.0))
                        {
                            rotMat.Set<double>(0, 2, rotMat.Get<double>(0, 2) + (w2 / 2.0) - cx);
                            rotMat.Set<double>(1, 2, rotMat.Get<double>(1, 2) + (h2 / 2.0) - cy);

                            cropped = crops[slot] = new Mat();
                            WarpCrop(baseMat, cropped, rotMat, new Size(iw, ih));

                            childA2x3 = new double[]
                            {
                                rotMat.Get<double>(0, 0), rotMat.Get<double>(0, 1), rotMat.Get<double>(0, 2),
                                rotMat.Get<double>(1, 0), rotMat.Get<double>(1, 1), rotMat.Get<double>(1, 2),
                            };
                        }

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
                                double nx = childA2x3[0] * ox + childA2x3[1] * oy + childA2x3[2];
                                double ny = childA2x3[3] * ox + childA2x3[4] * oy + childA2x3[5];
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
                        if (rw <= 0 || rh <= 0) return;

                        var rect = new OpenCvSharp.Rect(nx1, ny1, rw, rh);
                        using (var view = new Mat(baseMat, rect)) cropped = crops[slot] = view.Clone();
                        childA2x3 = new double[] { 1, 0, -nx1, 0, 1, -ny1 };

                        rbx0 = x - nx1;
                        rbx1 = y - ny1;
                        rbx2 = bw;
                        rbx3 = bh;
                        rebuiltAngle = -100.0;
                        rebuiltWithBbox = true;
                        rebuiltWithAngle = false;
                    }

                    if (cropped == null) return;

                    transforms[slot] = childA2x3;
                    if (!_resultOutputConsumed) return;
                    var outDet = (JObject)srObj.DeepClone();
                    if (outDet["mask_array"] != null) outDet.Remove("mask_array");
                    bool keepMask = keepInstanceMask && !withAngle && outDet["mask_rle"] is JObject;
                    if (!keepMask) outDet.Remove("mask_rle");
                    outDet.Remove("_mask_id");
                    if (outDet["mask"] != null) outDet.Remove("mask");
                    if (keepInstanceMask && !withAngle && ResultFilterRegion.HasPolygon(srObj))
                        outDet["polygon"] = ResultFilterRegion.MapPolygon(ResultFilterRegion.ReadPolygon(srObj["polygon"]), childA2x3);
                    else outDet.Remove("polygon");
                    if (outDet["poly"] != null) outDet.Remove("poly");
                    outDet["with_mask"] = keepMask;
                    if (rebuiltWithBbox)
                    {
                        outDet["bbox"] = new JArray(rbx0, rbx1, rbx2, rbx3);
                    }
                    outDet["with_bbox"] = rebuiltWithBbox;
                    outDet["with_angle"] = rebuiltWithAngle;
                    outDet["angle"] = rebuiltWithAngle ? rebuiltAngle : -100.0;

                    detections[slot] = outDet;
                }

                if (!canParallelize || sampleResults.Count == 1)
                {
                    for (int i = 0; i < sampleResults.Count; i++) Generate(i);
                }
                else
                {
                    var errors = new System.Runtime.ExceptionServices.ExceptionDispatchInfo[sampleResults.Count];
                    Parallel.For(0, sampleResults.Count,
                        new ParallelOptions { MaxDegreeOfParallelism = FlowParallel.Degree },
                        (i, state) =>
                        {
                            try { Generate(i); }
                            catch (Exception ex)
                            {
                                errors[i] = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                                state.Break();
                            }
                        });
                    for (int i = 0; i < errors.Length; i++) errors[i]?.Throw();
                }
                var parentState = parentWrap.TransformState ?? new TransformationState(baseMat.Width, baseMat.Height);
                for (int i = 0; i < crops.Length; i++)
                {
                    var cropped = crops[i];
                    if (cropped == null) continue;
                    var childState = parentState.DeriveChild(transforms[i], cropped.Width, cropped.Height);
                    var childWrap = parentWrap.DeriveCrop(cropped, childState, uniqueId: Guid.NewGuid().ToString());
                    imagesOut.Add(childWrap);
                    if (!_resultOutputConsumed) continue;
                    var outDet = detections[i];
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
    public sealed class InstanceCrop : ImageGeneration
    {
        static InstanceCrop() => ModuleRegistry.Register("other/instance_crop", typeof(InstanceCrop));
        protected override bool KeepInstanceMask => true;

        public InstanceCrop(int nodeId, string title = null, Dictionary<string, object> properties = null,
            ExecutionContext context = null) : base(nodeId, title, properties, context) { }
    }
}
