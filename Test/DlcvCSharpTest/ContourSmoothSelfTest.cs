using System;
using System.Collections.Generic;
using DlcvModules;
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
                Require(Math.Abs(polyOut[0][0].Value<double>() - 21.232488949) < 1e-6 &&
                        Math.Abs(polyOut[0][1].Value<double>() - 21.232489632) < 1e-6, "pt[0] 与 Python 数值一致校验失败");
                Require(Math.Abs(polyOut[32][0].Value<double>() - 99.956477494) < 1e-6 &&
                        Math.Abs(polyOut[32][1].Value<double>() - 22.043522506) < 1e-6, "pt[32] 与 Python 数值一致校验失败");
                Require(Math.Abs(polyOut[64][0].Value<double>() - 102.767510326) < 1e-6 &&
                        Math.Abs(polyOut[64][1].Value<double>() - 98.767511093) < 1e-6, "pt[64] 与 Python 数值一致校验失败");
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
