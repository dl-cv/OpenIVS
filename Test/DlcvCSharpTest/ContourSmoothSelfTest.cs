using System;
using System.Collections.Generic;
using DlcvModules;
using dlcv_infer_csharp;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class ContourSmoothSelfTest
    {
        private static void Require(bool cond, string message)
        {
            if (!cond) throw new InvalidOperationException(message);
        }

        public static int Run()
        {
            Console.WriteLine("==== ContourSmooth C# 自测 ====");
            try
            {
                // 确保静态构造函数先触发注册，或通过构造函数实例化
                var bootstrap = new ContourSmooth(0);
                Require(bootstrap != null, "ContourSmooth instantiation failed");
                Require(ModuleRegistry.Get("post_process/contour_smooth") == typeof(ContourSmooth),
                    "post_process/contour_smooth 未注册");
                Require(ModuleRegistry.Get("features/contour_smooth") == typeof(ContourSmooth),
                    "features/contour_smooth 别名未注册");

            using (var pixels = new Mat(160, 160, MatType.CV_8UC3, Scalar.Black))
            {
                var image = new ModuleImage(pixels, pixels, new TransformationState(160, 160), 0);
                var ring = JArray.Parse("[[50,30],[100,30],[120,50],[120,100],[100,120],[50,120],[30,100],[30,50]]");
                var entry = new JObject {
                    ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                    ["sample_results"] = new JArray {
                        new JObject { ["category_name"] = "8边形", ["polygon"] = ring },
                        new JObject { ["category_name"] = "other", ["polygon"] = ring }
                    }
                };
                var fit = new ShapeFit(1, context: new ExecutionContext());
                var io = fit.Process(new List<ModuleImage> { image }, new JArray { entry });
                var results = io.ResultList[0]["sample_results"];
                Require(((JArray)results[0]["polygon"]).Count == 8 && results[0]["area"].Value<double>() == 7300,
                    "八边形面积或顶点错误");
                Require(results[1]["area"] == null, "未映射类别被修改");
            }

            // 1. 带孔洞与局部凸起的掩码平滑测试
            using (var mask = new Mat(160, 160, MatType.CV_8UC1, Scalar.Black))
            using (var imgMat = new Mat(240, 240, MatType.CV_8UC3, Scalar.Black))
            {
                Cv2.Circle(mask, new Point(80, 80), 60, Scalar.White, -1);
                Cv2.Rectangle(mask, new Rect(75, 18, 10, 4), Scalar.White, -1);
                Cv2.Circle(mask, new Point(80, 80), 22, Scalar.Black, -1);

                double areaVal = Cv2.CountNonZero(mask);
                var det = new JObject
                {
                    ["category_id"] = 1,
                    ["category_name"] = "pad",
                    ["score"] = 0.95,
                    ["bbox"] = new JArray(20.0, 30.0, 160.0, 160.0),
                    ["with_bbox"] = true,
                    ["with_mask"] = true,
                    ["mask_rle"] = MaskRleUtils.MatToMaskInfo(mask),
                    ["mask_area"] = areaVal,
                    ["area"] = areaVal
                };
                var entry = new JObject
                {
                    ["type"] = "local",
                    ["index"] = 0,
                    ["origin_index"] = 0,
                    ["sample_results"] = new JArray { det }
                };

                var modImg = new ModuleImage(imgMat, imgMat, new TransformationState(240, 240), 0);
                var props = new Dictionary<string, object>
                {
                    ["cutoff"] = 16.0,
                    ["sample_points"] = 256,
                    ["mask_threshold"] = 127
                };
                var mod = new ContourSmooth(1, "ContourSmooth", props, new ExecutionContext());
                var io = mod.Process(new List<ModuleImage> { modImg }, new JArray { entry });
                var outDet = io.ResultList[0]["sample_results"][0] as JObject;
                Require(outDet != null && outDet["mask_rle"] is JObject, "输出缺少 mask_rle");

                using (var newMask = MaskRleUtils.MaskInfoToMat(outDet["mask_rle"] as JObject))
                {
                    Require(newMask != null && !newMask.Empty(), "更新后 mask_rle 解码失败");
                    var newBox = outDet["bbox"] as JArray;
                    Require(newBox != null && newBox.Count == 4, "bbox 必须为 4 元 xywh");
                    Require(newMask.Cols == (int)Math.Round(newBox[2].Value<double>()), "新掩码宽与 bbox 不一致");
                    Require(newMask.Rows == (int)Math.Round(newBox[3].Value<double>()), "新掩码高与 bbox 不一致");

                    int cx = (int)Math.Round(100.0 - newBox[0].Value<double>());
                    int cy = (int)Math.Round(110.0 - newBox[1].Value<double>());
                    Require(newMask.At<byte>(cy, cx) == 0, "中心空洞应保持为 0");
                    Require(Math.Abs(outDet["mask_area"].Value<double>() - Cv2.CountNonZero(newMask)) < 1e-6,
                        "mask_area 应与非零像素数一致");
                }

                using (var store = new FlowMaskStore())
                {
                    det.Remove("mask_rle");
                    det["_mask_id"] = store.Add(mask.Clone());
                    var samples = (JArray)entry["sample_results"];
                    for (int i = 1; i < 32; i++) samples.Add(det);
                    var ctx = new ExecutionContext { Masks = store };
                    var parallel = new ContourSmooth(1, properties: props, context: ctx)
                        .Process(new List<ModuleImage> { modImg }, new JArray(entry)).ResultList;
                    GC.Collect(2, GCCollectionMode.Forced, true, true);
                    var rows = (JArray)parallel[0]["sample_results"];
                    Require(rows.Count == 32 && rows[0]["mask_rle"] == null && store.Read((JObject)rows[0]) != null,
                        "平滑结果未直通内存掩膜");
                    FlowMaskStore.Normalize(parallel, store);
                    foreach (var row in rows) Require(JToken.DeepEquals(row, outDet), "并行内存掩膜与串行 RLE 结果不一致");
                    Require(Cv2.Norm(store.Read(det), mask, NormTypes.INF) == 0, "平滑修改了共享输入");
                    var gcStress = new ContourSmooth(1, properties: props, context: ctx);
                    var gcTask = System.Threading.Tasks.Task.Run(() =>
                        gcStress.Process(new List<ModuleImage> { modImg }, new JArray(entry)).ResultList);
                    while (!gcTask.IsCompleted)
                    {
                        _ = new byte[65536];
                        GC.Collect();
                    }
                    var gcRows = (JArray)gcTask.GetAwaiter().GetResult()[0]["sample_results"];
                    FlowMaskStore.Normalize(gcTask.Result, store);
                    foreach (var row in gcRows) Require(JToken.DeepEquals(row, outDet), "GC 压缩后并行平滑结果不一致");
                }
            }

            // 2. polygon 平滑与 target_categories 过滤测试
            using (var imgMat = new Mat(200, 200, MatType.CV_8UC3, Scalar.Black))
            {
                var pts = new JArray
                {
                    new JArray(20.0, 20.0), new JArray(100.0, 20.0),
                    new JArray(100.0, 24.0), new JArray(104.0, 24.0),
                    new JArray(104.0, 100.0), new JArray(20.0, 100.0)
                };
                var detPad = new JObject
                {
                    ["category_id"] = 1,
                    ["category_name"] = "Pad",
                    ["score"] = 0.9,
                    ["bbox"] = new JArray(20.0, 20.0, 84.0, 80.0),
                    ["polygon"] = pts,
                    ["poly"] = new JArray { pts.DeepClone() }
                };
                var detBody = new JObject
                {
                    ["category_id"] = 2,
                    ["category_name"] = "Body",
                    ["score"] = 0.9,
                    ["bbox"] = new JArray(10.0, 10.0, 40.0, 40.0),
                    ["polygon"] = new JArray
                    {
                        new JArray(10.0, 10.0), new JArray(50.0, 10.0),
                        new JArray(50.0, 50.0), new JArray(10.0, 50.0)
                    }
                };
                var entry = new JObject
                {
                    ["type"] = "local",
                    ["index"] = 0,
                    ["origin_index"] = 0,
                    ["sample_results"] = new JArray { detPad, detBody }
                };
                var modImg = new ModuleImage(imgMat, imgMat, new TransformationState(200, 200), 0);
                var props = new Dictionary<string, object>
                {
                    ["cutoff"] = 16.0,
                    ["sample_points"] = 128,
                    ["target_categories"] = new[] { "pad" }
                };
                var mod = new ContourSmooth(2, "ContourSmooth", props, new ExecutionContext());
                var io = mod.Process(new List<ModuleImage> { modImg }, new JArray { entry });
                var outDets = io.ResultList[0]["sample_results"] as JArray;
                Require(((JArray)outDets[0]["polygon"]).Count == 128, "平滑后 polygon 应为 128 点");
                Require(((JArray)outDets[0]["poly"][0]).Count == 128, "平滑后 poly 环应为 128 点");
                Require(((JArray)outDets[1]["polygon"]).Count == 4, "未命中 target_categories 的目标应原样透传");
                var polyOut = (JArray)outDets[0]["polygon"];
                Require(Math.Abs(polyOut[0][0].Value<double>() - 21.165154277) < 1e-6 &&
                        Math.Abs(polyOut[0][1].Value<double>() - 21.170107186) < 1e-6, "pt[0] 与 Python 数值一致校验失败");
                Require(Math.Abs(polyOut[32][0].Value<double>() - 100.021082878) < 1e-6 &&
                        Math.Abs(polyOut[32][1].Value<double>() - 21.978917122) < 1e-6, "pt[32] 与 Python 数值一致校验失败");
                Require(Math.Abs(polyOut[64][0].Value<double>() - 102.834844998) < 1e-6 &&
                        Math.Abs(polyOut[64][1].Value<double>() - 98.829893539) < 1e-6, "pt[64] 与 Python 数值一致校验失败");
            }

            // 3. 浮点 bbox 匹配整数像素网格掩膜时不收缩、不偏移、无平切
            using (var model = new Model())
            using (var mask = new Mat(101, 101, MatType.CV_8UC1, Scalar.Black))
            using (var imgMat = new Mat(180, 180, MatType.CV_8UC3, Scalar.Black))
            {
                for (int y = 0; y < 101; y++)
                {
                    for (int x = 0; x < 101; x++)
                    {
                        double dx = x - 50.0;
                        double dy = y - 50.0;
                        if (dx * dx + dy * dy <= 48.2 * 48.2)
                        {
                            mask.Set<byte>(y, x, 255);
                        }
                    }
                }
                int origArea = Cv2.CountNonZero(mask);
                using (var origCrop = new Mat(mask, new Rect(2, 2, 97, 97)))
                {
                    var modImg = new ModuleImage(imgMat, imgMat, new TransformationState(180, 180), 0);
                    // 从 DVT 指针结果走流程解析和模型节点的 RLE 转换。
                    var obj = new JObject
                    {
                        ["category_id"] = 1, ["category_name"] = "pad", ["score"] = 0.96,
                        ["bbox"] = new JArray(20.8, 30.75, 99.3, 99.45), ["with_mask"] = true,
                        ["mask"] = new JObject { ["width"] = mask.Cols, ["height"] = mask.Rows, ["mask_ptr"] = mask.Data.ToInt64() }
                    };
                    var raw = new JObject { ["sample_results"] = new JArray(new JObject { ["results"] = new JArray(obj) }) };
                    var sample = model.ParseToStructResultInternal(raw, preserveOriginalMask: true).SampleResults[0];
                    JArray detections;
                    using (var parsed = sample.Results[0].Mask)
                    {
                        Require(parsed.Size() == mask.Size() && Cv2.Norm(parsed, mask, NormTypes.INF) == 0,
                                "流程模型应原样保留 101x101 掩膜");
                        detections = DetModel.ConvertToLocalSamples(sample);
                    }
                    foreach (double cutoff in new[] { 4.0, 8.0, 16.0 })
                    {
                        var entry = new JObject
                        {
                            ["type"] = "local",
                            ["index"] = 0,
                            ["origin_index"] = 0,
                            ["sample_results"] = detections.DeepClone()
                        };
                        var props = new Dictionary<string, object>
                        {
                            ["cutoff"] = cutoff,
                            ["sample_points"] = 256
                        };
                        var mod = new ContourSmooth(3, "ContourSmooth", props, new ExecutionContext());
                        var io = mod.Process(new List<ModuleImage> { modImg }, new JArray { entry });
                        var outDet = io.ResultList[0]["sample_results"][0] as JObject;
                        Require(outDet != null && outDet["polygon"] == null, "仅含 mask_rle 的输入不应生成 polygon");
                        var box = outDet["bbox"] as JArray;
                        Require(box != null && box.Count == 4 &&
                                Math.Abs(box[0].Value<double>() - 22.0) < 1e-6 &&
                                Math.Abs(box[1].Value<double>() - 32.0) < 1e-6 &&
                                Math.Abs(box[2].Value<double>() - 97.0) < 1e-6 &&
                                Math.Abs(box[3].Value<double>() - 97.0) < 1e-6,
                                "浮点 bbox 整数网格对齐结果异常");

                        using (var newMask = MaskRleUtils.MaskInfoToMat(outDet["mask_rle"] as JObject))
                        using (var interMat = new Mat())
                        using (var unionMat = new Mat())
                        {
                            Require(newMask.Cols == 97 && newMask.Rows == 97, "输出掩码尺寸应保持 97x97");
                            Cv2.BitwiseAnd(newMask, origCrop, interMat);
                            Cv2.BitwiseOr(newMask, origCrop, unionMat);
                            double iou = (double)Cv2.CountNonZero(interMat) / Math.Max(1, Cv2.CountNonZero(unionMat));
                            Require(iou > 0.994, $"浮点 bbox 掩膜 IoU 过低: {iou:F4}");
                            double areaRatio = (double)Cv2.CountNonZero(newMask) / origArea;
                            Require(Math.Abs(areaRatio - 1.0) < 0.003, $"圆形面积偏差过大: {areaRatio:F4}");
                            Require(Cv2.CountNonZero(newMask.Row(0)) <= 11 && Cv2.CountNonZero(newMask.Row(96)) <= 11 &&
                                    Cv2.CountNonZero(newMask.Col(0)) <= 11 && Cv2.CountNonZero(newMask.Col(96)) <= 11,
                                    "圆形边缘出现异常平切");
                        }
                    }
                }
            }

            Console.WriteLine("[PASS] ContourSmooth C# 自测通过。");
            return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[FAIL] " + ex.GetType().FullName + ": " + ex.Message);
                Console.Error.WriteLine(ex.StackTrace);
                return 1;
            }
        }
    }
}
