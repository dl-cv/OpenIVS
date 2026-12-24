using System;
using System.Collections.Generic;
using DlcvModules;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class CategoryAreaSelfTest
    {
        public static int Run()
        {
            int failures = 0;
            Action<string, Action> check = (name, test) =>
            {
                try { test(); Console.WriteLine("通过 " + name); }
                catch (Exception ex) { failures++; Console.WriteLine("失败 " + name + ": " + ex.Message); }
            };

            check("注册与别名", TestRegistry);
            check("纯计算模式无ok与reason", TestPureMode);
            check("空类别统计全部并使用星号键", TestEmptyCategory);
            check("仅最大面积阈值判定", TestMaxAreaMode);
            check("仅最小面积阈值与缺失条目补齐", TestMinAreaAndMissingEntry);
            check("区间判定与粘性NG", TestRangeAndStickyNg);
            check("多节点串联保留category_areas", TestChainedNodes);
            check("面积提取优先级与多种框格式", TestAreaPriorityAndBboxFormats);
            check("非法参数抛出异常", TestInvalidParams);
            check("同源图多entry汇总", TestGroupMultipleEntries);
            check("完整流程图ReturnJson输出", TestEndToEndReturnJson);

            Console.WriteLine(failures == 0 ? "计算类别面积节点自测通过" : "计算类别面积节点自测失败: " + failures);
            return failures == 0 ? 0 : 1;
        }

        private static void Require(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        private static bool Near(double a, double b)
        {
            return Math.Abs(a - b) < 1e-6;
        }

        private static JObject MakeEntry(int index, int originIndex, JArray dets, bool? ok = null, JToken reason = null, JObject extraInfo = null)
        {
            var entry = new JObject
            {
                ["type"] = "local",
                ["index"] = index,
                ["origin_index"] = originIndex,
                ["sample_results"] = dets ?? new JArray()
            };
            if (ok.HasValue) entry["ok"] = ok.Value;
            if (reason != null) entry["reason"] = reason;
            if (extraInfo != null) entry["extra_info"] = extraInfo;
            return entry;
        }

        private static void TestRegistry()
        {
            GraphExecutor.EnsureModulesRegistered();
            Require(ModuleRegistry.Get("post_process/category_area") == typeof(CategoryArea), "未注册 post_process/category_area");
            Require(ModuleRegistry.Get("features/category_area") == typeof(CategoryArea), "未注册 features/category_area");
        }

        private static void TestPureMode()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var dets = new JArray
                {
                    new JObject { ["category_name"] = "划痕", ["area"] = 120.5 },
                    new JObject { ["category_name"] = "划痕", ["area"] = 79.5 },
                    new JObject { ["category_name"] = "污渍", ["area"] = 500.0 }
                };
                var entry = MakeEntry(0, 0, dets);
                var mod = new CategoryArea(1, properties: new Dictionary<string, object>
                {
                    ["category_name"] = "划痕",
                    ["min_area"] = "",
                    ["max_area"] = ""
                });
                var io = mod.Process(new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) }, new JArray { entry });
                var res = io.ResultList[0] as JObject;
                Require((res["sample_results"] as JArray)?.Count == 3, "sample_results 未完整透传");
                Require(res["ok"] == null, "纯计算模式不应写入 ok");
                Require(res["reason"] == null, "纯计算模式不应写入 reason");
                Require(Near(res["extra_info"]["category_area"].Value<double>(), 200.0), "category_area 应为 200");
                Require(Near(res["extra_info"]["category_areas"]["划痕"].Value<double>(), 200.0), "category_areas[划痕] 应为 200");
                Require(!mod.ScalarOutputsByName.ContainsKey("ok"), "纯计算模式不应输出标量 ok");
                Require(entry["extra_info"] == null, "不应原地修改输入 entry");
            }
        }

        private static void TestEmptyCategory()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var dets = new JArray
                {
                    new JObject { ["category_name"] = "划痕", ["area"] = 100 },
                    new JObject { ["category_name"] = "污渍", ["area"] = 50 }
                };
                var mod = new CategoryArea(1, properties: new Dictionary<string, object> { ["category_name"] = "  " });
                var io = mod.Process(new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) }, new JArray { MakeEntry(0, 0, dets) });
                var extra = io.ResultList[0]["extra_info"] as JObject;
                Require(Near(extra["category_area"].Value<double>(), 150.0), "空类别应汇总全部");
                Require(Near(extra["category_areas"]["*"].Value<double>(), 150.0), "空类别键应为 *");
            }
        }

        private static void TestMaxAreaMode()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var images = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) };
                var results = new JArray
                {
                    MakeEntry(0, 0, new JArray
                    {
                        new JObject { ["category_name"] = "划痕", ["area"] = 100 },
                        new JObject { ["category_name"] = "划痕", ["area"] = 50.25 }
                    })
                };

                var okMod = new CategoryArea(1, properties: new Dictionary<string, object>
                {
                    ["category_name"] = "划痕",
                    ["max_area"] = "150.25"
                });
                var ioOk = okMod.Process(images, results);
                Require(ioOk.ResultList[0]["ok"].Value<bool>() == true, "等于上限应为 OK");
                Require(ioOk.ResultList[0]["reason"].Type == JTokenType.Null, "OK 时 reason 应为 null");

                var ngMod = new CategoryArea(2, properties: new Dictionary<string, object>
                {
                    ["category_name"] = "划痕",
                    ["max_area"] = "150"
                });
                var ioNg = ngMod.Process(images, results);
                Require(ioNg.ResultList[0]["ok"].Value<bool>() == false, "超过上限应为 NG");
                Require(ioNg.ResultList[0]["reason"][0].ToString() == "类别划痕总面积为 150.25 > 最大阈值 150", "NG 原因格式不符");
                Require(Convert.ToBoolean(ngMod.ScalarOutputsByName["ok"]) == false, "标量 ok 应为 false");
            }
        }

        private static void TestMinAreaAndMissingEntry()
        {
            using (var img0 = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            using (var img1 = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var wrap0 = new ModuleImage(img0, img0, new TransformationState(64, 64), 0);
                var wrap1 = new ModuleImage(img1, img1, new TransformationState(64, 64), 1);
                var mod = new CategoryArea(1, properties: new Dictionary<string, object>
                {
                    ["category_name"] = "焊盘",
                    ["min_area"] = 200
                });
                var io = mod.Process(
                    new List<ModuleImage> { wrap0, wrap1 },
                    new JArray { MakeEntry(0, 0, new JArray { new JObject { ["category_name"] = "焊盘", ["area"] = 300 } }) });
                Require(io.ResultList.Count == 2, "缺省 local 应补齐");
                Require(io.ResultList[0]["ok"].Value<bool>() == true, "图0 应为 OK");
                Require(io.ResultList[1]["ok"].Value<bool>() == false, "图1 应为 NG");
                Require(Near(io.ResultList[1]["extra_info"]["category_area"].Value<double>(), 0.0), "图1 面积应为 0");
                Require(io.ResultList[1]["image_id"].Value<long>() == wrap1.ImageId, "补齐 entry 应带 image_id");
                Require(io.ResultList[1]["reason"][0].ToString() == "类别焊盘总面积为 0 < 最小阈值 200", "图1 原因错误");
            }
        }

        private static void TestRangeAndStickyNg()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var images = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) };
                var entry = MakeEntry(
                    0,
                    0,
                    new JArray { new JObject { ["category_name"] = "焊盘", ["area"] = 250 } },
                    ok: false,
                    reason: new JArray("上游缺陷"),
                    extraInfo: new JObject { ["custom"] = 1 });

                var pure = new CategoryArea(1, properties: new Dictionary<string, object> { ["category_name"] = "焊盘" });
                var ioPure = pure.Process(images, new JArray { entry });
                Require(ioPure.ResultList[0]["ok"].Value<bool>() == false, "纯计算模式应保留上游 NG");
                Require(ioPure.ResultList[0]["extra_info"]["custom"].Value<int>() == 1, "应保留上游 extra_info");

                var range = new CategoryArea(2, properties: new Dictionary<string, object>
                {
                    ["category_name"] = "焊盘",
                    ["min_area"] = "200",
                    ["max_area"] = "300"
                });
                var ioRange = range.Process(images, new JArray { entry });
                Require(ioRange.ResultList[0]["ok"].Value<bool>() == false, "区间判定通过不能覆盖上游 NG");
                Require(ioRange.ResultList[0]["reason"][0].ToString() == "上游缺陷", "应保留上游原因");
            }
        }

        private static void TestChainedNodes()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var images = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) };
                var results = new JArray
                {
                    MakeEntry(0, 0, new JArray
                    {
                        new JObject { ["category_name"] = "划痕", ["area"] = 80 },
                        new JObject { ["category_name"] = "污渍", ["area"] = 200 }
                    })
                };
                var n1 = new CategoryArea(1, properties: new Dictionary<string, object> { ["category_name"] = "划痕", ["max_area"] = "50" });
                var io1 = n1.Process(images, results);
                var n2 = new CategoryArea(2, properties: new Dictionary<string, object> { ["category_name"] = "污渍", ["max_area"] = "100" });
                var io2 = n2.Process(io1.ImageList, io1.ResultList);

                var extra = io2.ResultList[0]["extra_info"] as JObject;
                Require(Near(extra["category_area"].Value<double>(), 200.0), "后置节点应更新 category_area");
                Require(Near(extra["category_areas"]["划痕"].Value<double>(), 80.0), "应保留划痕面积");
                Require(Near(extra["category_areas"]["污渍"].Value<double>(), 200.0), "应记录污渍面积");
                var reasons = io2.ResultList[0]["reason"] as JArray;
                Require(reasons != null && reasons.Count == 2, "应合并两条失败原因");
            }
        }

        private static void TestAreaPriorityAndBboxFormats()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var maskRle = new JObject
                {
                    ["width"] = 10,
                    ["height"] = 10,
                    ["runs"] = new JArray(0, 20, 80) // 前景 20 px
                };
                var dets = new JArray
                {
                    new JObject { ["category_name"] = "A", ["area"] = 12.5, ["mask_area"] = 99, ["mask_rle"] = maskRle },
                    new JObject { ["category_name"] = "A", ["area"] = 0, ["mask_area"] = 15.0, ["mask_rle"] = maskRle },
                    new JObject { ["category_name"] = "A", ["area"] = 0, ["mask_rle"] = maskRle, ["bbox"] = new JArray(0, 0, 100, 100) },
                    new JObject { ["category_name"] = "A", ["area"] = 0, ["bbox"] = new JArray(0, 0, 100, 100) },
                    new JObject { ["category_name"] = "A", ["bbox"] = new JArray(10, 20, 30, 40) }, // xywh: 30*40=1200
                    new JObject { ["category_name"] = "A", ["bbox"] = new JArray(50, 50, 10, 8, 0.5) }, // rbox: 80
                    new JObject { ["category_name"] = "A", ["bbox"] = new JObject { ["x1"] = 0, ["y1"] = 0, ["x2"] = 5, ["y2"] = 6 } }, // 30
                    new JObject { ["category_name"] = "A", ["bbox"] = new JObject { ["cx"] = 10, ["cy"] = 10, ["w"] = 3, ["h"] = 7 } } // 21
                };
                var mod = new CategoryArea(1, properties: new Dictionary<string, object> { ["category_name"] = "A" });
                var io = mod.Process(new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) }, new JArray { MakeEntry(0, 0, dets) });
                double expected = 12.5 + 15.0 + 20.0 + 0.0 + 1200.0 + 80.0 + 30.0 + 21.0;
                double actual = io.ResultList[0]["extra_info"]["category_area"].Value<double>();
                Require(Near(actual, expected), "面积提取优先级不符: actual=" + actual + " expected=" + expected);
            }
        }

        private static void TestInvalidParams()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var images = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) };
                var cases = new[]
                {
                    new Dictionary<string, object> { ["min_area"] = -1 },
                    new Dictionary<string, object> { ["max_area"] = -0.1 },
                    new Dictionary<string, object> { ["min_area"] = "abc" },
                    new Dictionary<string, object> { ["max_area"] = "NaN" },
                    new Dictionary<string, object> { ["min_area"] = true },
                    new Dictionary<string, object> { ["min_area"] = 100, ["max_area"] = 50 }
                };
                foreach (var props in cases)
                {
                    bool threw = false;
                    try
                    {
                        var mod = new CategoryArea(1, properties: props);
                        mod.Process(images, new JArray());
                    }
                    catch (ArgumentException) { threw = true; }
                    Require(threw, "非法参数应抛出 ArgumentException");
                }

                bool extraThrew = false;
                try
                {
                    var mod = new CategoryArea(1);
                    mod.Process(images, new JArray { new JObject { ["type"] = "local", ["index"] = 0, ["origin_index"] = 0, ["sample_results"] = new JArray(), ["extra_info"] = "bad" } });
                }
                catch (ArgumentException) { extraThrew = true; }
                Require(extraThrew, "非对象 extra_info 应抛出 ArgumentException");
            }
        }

        private static void TestGroupMultipleEntries()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var mod = new CategoryArea(1, properties: new Dictionary<string, object>
                {
                    ["category_name"] = "划痕",
                    ["min_area"] = 90,
                    ["max_area"] = 110
                });
                var io = mod.Process(
                    new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) },
                    new JArray
                    {
                        MakeEntry(0, 0, new JArray { new JObject { ["category_name"] = "划痕", ["area"] = 40 } }),
                        MakeEntry(1, 0, new JArray { new JObject { ["category_name"] = "划痕", ["area"] = 60 } })
                    });
                Require(Near(io.ResultList[0]["extra_info"]["category_area"].Value<double>(), 100.0), "entry0 汇总面积错误");
                Require(Near(io.ResultList[1]["extra_info"]["category_area"].Value<double>(), 100.0), "entry1 汇总面积错误");
                Require(io.ResultList[0]["ok"].Value<bool>() && io.ResultList[1]["ok"].Value<bool>(), "汇总面积应在区间内 OK");
            }
        }

        private static void TestEndToEndReturnJson()
        {
            using (var image = new Mat(40, 40, MatType.CV_8UC3, Scalar.Black))
            {
                var wrap = new ModuleImage(image, image, new TransformationState(40, 40), 0);
                var entry = MakeEntry(0, 0, new JArray { new JObject { ["category_name"] = "划痕", ["area"] = 42 } });

                // 纯计算模式
                var ctxPure = new ExecutionContext();
                var nPure = new CategoryArea(1, properties: new Dictionary<string, object> { ["category_name"] = "划痕" }, context: ctxPure);
                var rPure = new ReturnJson(2, context: ctxPure);
                var ioPure = nPure.Process(new List<ModuleImage> { wrap }, new JArray { entry });
                rPure.Process(ioPure.ImageList, ioPure.ResultList);
                var lastPure = ctxPure.Get<Dictionary<string, object>>("frontend_json", null)["last"] as Dictionary<string, object>;
                var byImgPure = lastPure["by_image"] as List<Dictionary<string, object>>;
                Require(!lastPure.ContainsKey("okng"), "纯计算模式不应输出 okng");
                Require(!byImgPure[0].ContainsKey("ok"), "纯计算模式不应输出 by_image[0].ok");
                var extraPure = byImgPure[0]["extra_info"] as JObject;
                Require(Near(extraPure["category_area"].Value<double>(), 42.0), "纯计算 extra_info 面积应为 42");

                // 阈值判定模式
                var ctxThr = new ExecutionContext();
                var nThr = new CategoryArea(1, properties: new Dictionary<string, object> { ["category_name"] = "划痕", ["max_area"] = 40 }, context: ctxThr);
                var rThr = new ReturnJson(2, context: ctxThr);
                var ioThr = nThr.Process(new List<ModuleImage> { wrap }, new JArray { entry });
                rThr.Process(ioThr.ImageList, ioThr.ResultList);
                var lastThr = ctxThr.Get<Dictionary<string, object>>("frontend_json", null)["last"] as Dictionary<string, object>;
                var byImgThr = lastThr["by_image"] as List<Dictionary<string, object>>;
                Require(string.Equals(lastThr["okng"]?.ToString(), "NG", StringComparison.Ordinal), "阈值模式应输出 NG");
                Require((byImgThr[0]["ok"] as bool?) == false, "by_image[0].ok 应为 false");
                var extraThr = byImgThr[0]["extra_info"] as JObject;
                Require(Near(extraThr["category_area"].Value<double>(), 42.0), "阈值模式 extra_info 面积应为 42");
            }
        }
    }
}
