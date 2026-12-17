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
            double cropExpand = KeepInstanceMask ? 4.0 : 0.0;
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
            var cropSpecs = new List<CropWorkSpec>();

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
                    var bbox = srObj["bbox"] as JArray;
                    bool withAngle = srObj["with_angle"]?.Value<bool>() ?? false;
                    double angle = srObj["angle"]?.Value<double?>() ?? -100.0;
                    bool withBbox = srObj["with_bbox"]?.Value<bool?>() ?? (bbox != null && bbox.Count > 0);
                    if (!withBbox || bbox == null || bbox.Count < 4) continue;

                    cropSpecs.Add(new CropWorkSpec
                    {
                        ParentWrap = parentWrap,
                        BaseMat = baseMat,
                        SrObj = srObj,
                        WithAngle = withAngle && angle != -100.0,
                        Angle = angle,
                        B0 = bbox[0].Value<double>(),
                        B1 = bbox[1].Value<double>(),
                        B2 = Math.Abs(bbox[2].Value<double>()),
                        B3 = Math.Abs(bbox[3].Value<double>())
                    });
                }
            }

            if (cropSpecs.Count >= 16)
            {
                Parallel.For(0, cropSpecs.Count, idx =>
                {
                    ExecuteCropWork(cropSpecs[idx], cropW, cropH, minSize, resolveExpand);
                });
            }
            else
            {
                for (int idx = 0; idx < cropSpecs.Count; idx++)
                {
                    ExecuteCropWork(cropSpecs[idx], cropW, cropH, minSize, resolveExpand);
                }
            }

            var imagesOut = new List<ModuleImage>(cropSpecs.Count);
            var resultsOut = new JArray();
            int outIndex = 0;
            bool keepMaskFlag = KeepInstanceMask;

            for (int idx = 0; idx < cropSpecs.Count; idx++)
            {
                var spec = cropSpecs[idx];
                if (spec.Cropped == null) continue;

                var parentWrap = spec.ParentWrap;
                var baseMat = spec.BaseMat;
                var srObj = spec.SrObj;

                var parentState = parentWrap.TransformState ?? new TransformationState(baseMat.Width, baseMat.Height);
                var childState = parentState.DeriveChild(spec.ChildA2x3, spec.Cw, spec.Ch);
                var childWrap = parentWrap.DeriveCrop(spec.Cropped, childState, uniqueId: Guid.NewGuid().ToString());
                imagesOut.Add(childWrap);

                bool keepMask = keepMaskFlag && !spec.WithAngle && srObj["mask_rle"] is JObject;
                bool keepPoly = keepMaskFlag && !spec.WithAngle && ResultFilterRegion.HasPolygon(srObj);
                var outDet = new JObject();
                foreach (var prop in srObj.Properties())
                {
                    string pn = prop.Name;
                    if (pn == "mask_array" || pn == "mask" || pn == "poly") continue;
                    if (pn == "mask_rle" && !keepMask) continue;
                    if (pn == "polygon") continue;
                    outDet[pn] = prop.Value.DeepClone();
                }
                if (keepPoly)
                    outDet["polygon"] = ResultFilterRegion.MapPolygon(ResultFilterRegion.ReadPolygon(srObj["polygon"]), spec.ChildA2x3);
                outDet["with_mask"] = keepMask;
                if (spec.RebuiltWithBbox)
                {
                    outDet["bbox"] = new JArray(spec.Rbx0, spec.Rbx1, spec.Rbx2, spec.Rbx3);
                }
                outDet["with_bbox"] = spec.RebuiltWithBbox;
                outDet["with_angle"] = spec.RebuiltWithAngle;
                outDet["angle"] = spec.RebuiltWithAngle ? spec.RebuiltAngle : -100.0;

                var outEntry = MakeLocalResult(
                    childWrap,
                    new JArray(outDet),
                    index: outIndex,
                    originatingModule: "pre_process/image_generation",
                    originIndex: parentWrap.OriginalIndex);
                resultsOut.Add(outEntry);
                outIndex += 1;
            }

            GetFlowRelations().RegisterImages(imagesOut);
            return new ModuleIO(imagesOut, resultsOut);
        }

        private sealed class CropWorkSpec
        {
            public ModuleImage ParentWrap;
            public Mat BaseMat;
            public JObject SrObj;
            public bool WithAngle;
            public double Angle;
            public double B0, B1, B2, B3;
            public Mat Cropped;
            public double[] ChildA2x3;
            public int Cw, Ch;
            public double Rbx0, Rbx1, Rbx2, Rbx3;
            public double RebuiltAngle;
            public bool RebuiltWithAngle;
            public bool RebuiltWithBbox;
        }

        private static void ExecuteCropWork(
            CropWorkSpec spec,
            int? cropW,
            int? cropH,
            int minSize,
            Func<double, double, Tuple<double, double>> resolveExpand)
        {
            var baseMat = spec.BaseMat;
            if (spec.WithAngle)
            {
                double cx = spec.B0;
                double cy = spec.B1;
                double w = spec.B2;
                double h = spec.B3;
                double angle = spec.Angle;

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
                    double m00 = rotMat.Get<double>(0, 0);
                    double m01 = rotMat.Get<double>(0, 1);
                    double m02 = rotMat.Get<double>(0, 2) + (w2 / 2.0) - cx;
                    double m10 = rotMat.Get<double>(1, 0);
                    double m11 = rotMat.Get<double>(1, 1);
                    double m12 = rotMat.Get<double>(1, 2) + (h2 / 2.0) - cy;

                    // 计算输出画布四角逆映射回 baseMat 的紧致轴对齐 ROI，避免在大图上整图 WarpAffine。
                    double minOx = double.MaxValue, maxOx = double.MinValue;
                    double minOy = double.MaxValue, maxOy = double.MinValue;
                    for (int ci = 0; ci < 4; ci++)
                    {
                        double dx = (ci & 1) == 0 ? 0.0 : iw;
                        double dy = (ci & 2) == 0 ? 0.0 : ih;
                        double tx = dx - m02;
                        double ty = dy - m12;
                        double ox = m00 * tx + m10 * ty;
                        double oy = m01 * tx + m11 * ty;
                        if (ox < minOx) minOx = ox;
                        if (ox > maxOx) maxOx = ox;
                        if (oy < minOy) minOy = oy;
                        if (oy > maxOy) maxOy = oy;
                    }

                    int rx1 = Math.Max(0, (int)Math.Floor(minOx) - 4);
                    int ry1 = Math.Max(0, (int)Math.Floor(minOy) - 4);
                    int rx2 = Math.Min(baseMat.Width, (int)Math.Ceiling(maxOx) + 4);
                    int ry2 = Math.Min(baseMat.Height, (int)Math.Ceiling(maxOy) + 4);

                    var dst = new Mat();
                    if (rx2 > rx1 && ry2 > ry1)
                    {
                        using (var roiView = new Mat(baseMat, new OpenCvSharp.Rect(rx1, ry1, rx2 - rx1, ry2 - ry1)))
                        using (var localRot = new Mat(2, 3, MatType.CV_64FC1))
                        {
                            localRot.Set<double>(0, 0, m00);
                            localRot.Set<double>(0, 1, m01);
                            localRot.Set<double>(0, 2, m02 + m00 * rx1 + m01 * ry1);
                            localRot.Set<double>(1, 0, m10);
                            localRot.Set<double>(1, 1, m11);
                            localRot.Set<double>(1, 2, m12 + m10 * rx1 + m11 * ry1);
                            Cv2.WarpAffine(roiView, dst, localRot, new Size(iw, ih));
                        }
                    }
                    else
                    {
                        dst.Create(ih, iw, baseMat.Type());
                        dst.SetTo(Scalar.All(0));
                    }

                    spec.Cropped = dst;
                    spec.Cw = iw;
                    spec.Ch = ih;
                    spec.ChildA2x3 = new double[] { m00, m01, m02, m10, m11, m12 };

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
                            double nx = m00 * ox + m01 * oy + m02;
                            double ny = m10 * ox + m11 * oy + m12;
                            ptsNew[pi] = new Point2f((float)nx, (float)ny);
                        }

                        var rr = Cv2.MinAreaRect(ptsNew);
                        spec.Rbx0 = rr.Center.X;
                        spec.Rbx1 = rr.Center.Y;
                        spec.Rbx2 = Math.Max(1.0, Math.Abs(rr.Size.Width));
                        spec.Rbx3 = Math.Max(1.0, Math.Abs(rr.Size.Height));
                        spec.RebuiltAngle = rr.Angle * Math.PI / 180.0;
                    }
                    catch
                    {
                        spec.Rbx0 = w2 / 2.0;
                        spec.Rbx1 = h2 / 2.0;
                        spec.Rbx2 = Math.Max(1.0, w);
                        spec.Rbx3 = Math.Max(1.0, h);
                        spec.RebuiltAngle = angle;
                    }

                    spec.RebuiltWithBbox = true;
                    spec.RebuiltWithAngle = true;
                }
            }
            else
            {
                int W = baseMat.Width;
                int H = baseMat.Height;

                double x = spec.B0;
                double y = spec.B1;
                double bw = spec.B2;
                double bh = spec.B3;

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
                spec.Cropped = new Mat(baseMat, rect).Clone();
                spec.Cw = rect.Width;
                spec.Ch = rect.Height;
                spec.ChildA2x3 = new double[] { 1, 0, -nx1, 0, 1, -ny1 };

                spec.Rbx0 = x - nx1;
                spec.Rbx1 = y - ny1;
                spec.Rbx2 = bw;
                spec.Rbx3 = bh;
                spec.RebuiltAngle = -100.0;
                spec.RebuiltWithBbox = true;
                spec.RebuiltWithAngle = false;
            }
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
