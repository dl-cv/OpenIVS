using System;
using System.Collections.Generic;
using DlcvModules;
using dlcv_infer_csharp;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class BlobAnalysisSelfTest
    {
        public static int Run()
        {
            int failures = 0;
            Action<string, Action> check = (name, test) =>
            {
                try { test(); Console.WriteLine("通过 " + name); }
                catch (Exception ex) { failures++; Console.WriteLine("失败 " + name + ": " + ex.Message); }
            };

            check("注册与默认亮斑输出", TestBasicAndUniform);
            check("暗目标与手动/自适应阈值", TestModesAndPolarity);
            check("形态学开闭运算与连通性", TestMorphAndConnectivity);
            check("孔洞填补保留与 mask_rle 透传", TestHolesAndMaskRle);
            check("面积过滤排序截断与参数校验", TestFilterSortAndValidation);
            check("完整流程图端口路由与 extra_info", TestEndToEndFlow);

            Console.WriteLine(failures == 0 ? "斑点分析节点自测通过" : "斑点分析节点自测失败: " + failures);
            return failures == 0 ? 0 : 1;
        }

        private static void Require(bool cond, string msg) { if (!cond) throw new Exception(msg); }
        private static ModuleImage Wrap(Mat m) => new ModuleImage(m, m, new TransformationState(m.Cols, m.Rows), 0);
        private static JArray RunBlob(Mat m, Dictionary<string, object> p, out BlobAnalysis mod)
        {
            mod = new BlobAnalysis(1, "斑点", p ?? new Dictionary<string, object>());
            return mod.Process(new List<ModuleImage> { Wrap(m) }, new JArray()).ResultList[0]["sample_results"] as JArray;
        }

        private static void TestBasicAndUniform()
        {
            GraphExecutor.EnsureModulesRegistered();
            Require(ModuleRegistry.Get("pre_process/blob_analysis") == typeof(BlobAnalysis), "未注册 pre_process/blob_analysis");

            using (var gray = new Mat(60, 60, MatType.CV_8UC1, Scalar.Black))
            using (var rgb = new Mat())
            {
                Cv2.Rectangle(gray, new Rect(10, 10, 12, 12), Scalar.All(220), -1);
                Cv2.CvtColor(gray, rgb, ColorConversionCodes.GRAY2RGB);
                var dets = RunBlob(rgb, null, out var mod);
                Require(dets.Count == 1 && dets[0].Value<int>("area") == 144 && dets[0].Value<bool>("with_score") == false, "默认亮斑结果错误");
                Require(dets[0].Value<string>("category_name") == "斑点" && Convert.ToInt32(mod.ScalarOutputsByName["count"]) == 1, "类别或 count 错误");
                Require(mod.ExtraOutputs.Count == 1 && mod.ExtraOutputs[0].ImageList[0].ImageObject.Channels() == 3, "binary_image 输出错误");
                var bb = dets[0]["bbox"] as JArray;
                Require(bb[0].Value<int>() == 10 && bb[1].Value<int>() == 10 && bb[2].Value<int>() == 12 && bb[3].Value<int>() == 12, "bbox 错误");
            }

            using (var uniform = new Mat(32, 32, MatType.CV_8UC3, new Scalar(120, 120, 120)))
            {
                foreach (string mode in new[] { "auto", "adaptive" })
                {
                    var dets = RunBlob(uniform, new Dictionary<string, object> { ["threshold_mode"] = mode }, out var mod);
                    Require(dets.Count == 0 && Convert.ToInt32(mod.ScalarOutputsByName["count"]) == 0, $"{mode} 纯色图应为 0");
                }
            }
        }

        private static void TestModesAndPolarity()
        {
            using (var dark = new Mat(50, 50, MatType.CV_8UC1, Scalar.All(200)))
            {
                Cv2.Rectangle(dark, new Rect(5, 8, 10, 10), Scalar.All(40), -1);
                var dets = RunBlob(dark, new Dictionary<string, object> { ["polarity"] = "dark", ["threshold_mode"] = "manual", ["threshold"] = 100 }, out _);
                Require(dets.Count == 1 && dets[0].Value<int>("area") == 100, "暗目标手动阈值错误");
            }

            using (var grad = new Mat(80, 80, MatType.CV_8UC1))
            {
                for (int y = 0; y < 80; y++) for (int x = 0; x < 80; x++) grad.Set<byte>(y, x, (byte)(50 + x));
                Cv2.Rectangle(grad, new Rect(10, 10, 6, 6), Scalar.All(105), -1);
                Cv2.Rectangle(grad, new Rect(55, 50, 6, 6), Scalar.All(180), -1);
                var dets = RunBlob(grad, new Dictionary<string, object> { ["threshold_mode"] = "adaptive", ["adaptive_block_size"] = 20, ["adaptive_offset"] = 15 }, out _);
                Require(dets.Count == 2, "自适应阈值应检出 2 处局部亮斑");
            }
        }

        private static void TestMorphAndConnectivity()
        {
            using (var m1 = new Mat(40, 40, MatType.CV_8UC1, Scalar.Black))
            {
                Cv2.Rectangle(m1, new Rect(5, 5, 10, 10), Scalar.All(255), -1);
                m1.Set<byte>(30, 30, 255);
                Require(RunBlob(m1, new Dictionary<string, object> { ["threshold_mode"] = "manual", ["morph_mode"] = "open", ["morph_kernel_size"] = 2, ["min_area"] = 1 }, out _).Count == 1, "开运算应去噪");
            }

            using (var m2 = new Mat(40, 40, MatType.CV_8UC1, Scalar.Black))
            {
                Cv2.Rectangle(m2, new Rect(5, 5, 6, 6), Scalar.All(255), -1);
                Cv2.Rectangle(m2, new Rect(12, 5, 6, 6), Scalar.All(255), -1);
                Require(RunBlob(m2, new Dictionary<string, object> { ["threshold_mode"] = "manual", ["morph_mode"] = "close", ["morph_kernel_size"] = 3, ["min_area"] = 1 }, out _).Count == 1, "闭运算应连接");
            }

            using (var diag = new Mat(20, 20, MatType.CV_8UC1, Scalar.Black))
            {
                Cv2.Rectangle(diag, new Rect(2, 2, 3, 3), Scalar.All(255), -1);
                Cv2.Rectangle(diag, new Rect(5, 5, 3, 3), Scalar.All(255), -1);
                Require(RunBlob(diag, new Dictionary<string, object> { ["threshold_mode"] = "manual", ["connectivity"] = 8, ["min_area"] = 1 }, out _).Count == 1, "8连通应合并");
                Require(RunBlob(diag, new Dictionary<string, object> { ["threshold_mode"] = "manual", ["connectivity"] = 4, ["min_area"] = 1 }, out _).Count == 2, "4连通应拆分");
            }
        }

        private static void TestHolesAndMaskRle()
        {
            using (var ring = new Mat(50, 50, MatType.CV_8UC1, Scalar.Black))
            {
                Cv2.Rectangle(ring, new Rect(10, 10, 30, 30), Scalar.All(255), -1);
                Cv2.Rectangle(ring, new Rect(20, 20, 10, 10), Scalar.Black, -1);
                Require(RunBlob(ring, new Dictionary<string, object> { ["threshold_mode"] = "manual", ["hole_mode"] = "fill" }, out _)[0].Value<int>("area") == 900, "fill 面积应为 900");

                var mod = new BlobAnalysis(2, "留洞", new Dictionary<string, object> { ["threshold_mode"] = "manual", ["hole_mode"] = "retain" });
                var io = mod.Process(new List<ModuleImage> { Wrap(ring) });
                Require((io.ResultList[0]["sample_results"] as JArray)[0].Value<int>("area") == 800, "retain 面积应为 800");

                var ctx = new ExecutionContext();
                new ReturnJson(3, "输出", null, ctx).Process(io.ImageList, io.ResultList);
                var byImg = (ctx.Get<Dictionary<string, object>>("frontend_json")["last"] as Dictionary<string, object>)["by_image"] as List<Dictionary<string, object>>;
                var res = (byImg[0]["results"] as List<Dictionary<string, object>>)[0];
                var extra = res["extra_info"] as JObject;
                Require((bool)res["with_score"] == false && extra != null && extra.Value<bool>("with_score") == false, "应透传 with_score=false");
                using (var m = MaskRleUtils.MaskInfoToMat(res["mask_rle"] as JToken))
                {
                    Require(m.At<byte>(15, 15) == 0 && m.At<byte>(2, 2) == 255, "mask_rle 应完整保留内部孔洞");
                }
            }
        }

        private static void TestFilterSortAndValidation()
        {
            using (var m = new Mat(60, 60, MatType.CV_8UC1, Scalar.Black))
            {
                Cv2.Rectangle(m, new Rect(2, 2, 4, 4), Scalar.All(255), -1);
                Cv2.Rectangle(m, new Rect(20, 2, 6, 6), Scalar.All(255), -1);
                Cv2.Rectangle(m, new Rect(10, 30, 5, 5), Scalar.All(255), -1);
                Cv2.Rectangle(m, new Rect(30, 30, 5, 5), Scalar.All(255), -1);
                var dets = RunBlob(m, new Dictionary<string, object> { ["threshold_mode"] = "manual", ["min_area"] = 20, ["max_area"] = 30, ["max_results"] = 2, ["category_name"] = "  " }, out _);
                Require(dets.Count == 2 && dets[0]["bbox"][0].Value<int>() == 10 && dets[1]["bbox"][0].Value<int>() == 30 && dets[0].Value<string>("category_name") == "斑点", "过滤排序或类别回退错误");

                foreach (var bad in new[] { new Dictionary<string, object> { ["polarity"] = "x" }, new Dictionary<string, object> { ["connectivity"] = 6 }, new Dictionary<string, object> { ["min_area"] = -1 } })
                {
                    bool threw = false;
                    try { RunBlob(m, bad, out _); } catch (ArgumentException) { threw = true; }
                    Require(threw, "非法参数未拒绝");
                }
            }
        }

        private static void TestEndToEndFlow()
        {
            var nodes = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> { ["id"] = 1, ["order"] = 1, ["type"] = "input/image", ["properties"] = new Dictionary<string, object>(), ["inputs"] = new List<object>(), ["outputs"] = new List<object> { new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["links"] = new List<object> { 1 } }, new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["links"] = new List<object> { 2 } } } },
                new Dictionary<string, object> { ["id"] = 2, ["order"] = 2, ["type"] = "pre_process/blob_analysis", ["properties"] = new Dictionary<string, object> { ["hole_mode"] = "retain", ["category_name"] = "气泡" }, ["inputs"] = new List<object> { new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["link"] = 1 }, new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["link"] = 2 } }, ["outputs"] = new List<object> { new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["links"] = new List<object> { 3 } }, new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["links"] = new List<object> { 4 } }, new Dictionary<string, object> { ["name"] = "binary_image", ["type"] = "image_chan", ["links"] = new List<object>() }, new Dictionary<string, object> { ["name"] = "count", ["type"] = "int", ["links"] = new List<object>() } } },
                new Dictionary<string, object> { ["id"] = 3, ["order"] = 3, ["type"] = "output/return_json", ["properties"] = new Dictionary<string, object>(), ["inputs"] = new List<object> { new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["link"] = 3 }, new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["link"] = 4 } }, ["outputs"] = new List<object>() }
            };

            using (var gray = new Mat(60, 60, MatType.CV_8UC1, Scalar.Black))
            using (var rgb = new Mat())
            {
                Cv2.Rectangle(gray, new Rect(10, 10, 24, 24), Scalar.All(255), -1);
                Cv2.Rectangle(gray, new Rect(18, 18, 8, 8), Scalar.Black, -1);
                Cv2.CvtColor(gray, rgb, ColorConversionCodes.GRAY2RGB);
                var ctx = new ExecutionContext();
                ctx.Set("frontend_image_mats", new List<Mat> { rgb });
                var outputs = new GraphExecutor(nodes, ctx).Run();
                Require(Convert.ToInt32((outputs[2]["scalars"] as Dictionary<int, object>)[3]) == 1, "GraphExecutor count 应为 1");

                var item = (JObject.FromObject(ctx.Get<Dictionary<string, object>>("frontend_json")["last"])["by_image"][0]["results"][0]) as JObject;
                Require(item.Value<bool>("with_score") == false && item["extra_info"].Value<bool>("with_score") == false && item.Value<string>("category_name") == "气泡", "Flow 输出字段错误");
                using (var mask = MaskRleUtils.MaskInfoToMat(item["mask_rle"]))
                {
                    Require(mask.At<byte>(12, 12) == 0 && mask.At<byte>(2, 2) == 255, "孔洞 RLE 还原错误");
                }
            }
        }
    }
}
