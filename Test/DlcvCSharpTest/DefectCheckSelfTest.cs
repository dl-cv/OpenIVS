using System;
using System.Collections.Generic;
using DlcvModules;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class DefectCheckSelfTest
    {
        public static int Run()
        {
            int failures = 0;
            Action<string, Action> check = (name, test) =>
            {
                try { test(); Console.WriteLine("通过 " + name); }
                catch (Exception ex) { failures++; Console.WriteLine("失败 " + name + ": " + ex.Message); }
            };

            check("注册与空检出OK", TestEmptyDetectionsOk);
            check("任意检出NG", TestAnyDetectionNg);
            check("同源图多entry汇总", TestGroupMultipleEntriesSameOrigin);
            check("多图批次分别判定", TestMultiImageBatch);
            check("粘性ok_false保留", TestStickyOkFalsePreserved);
            check("缺省local补齐与空输入", TestMissingEntryAndEmptyInputs);
            check("完整流程图ReturnJson输出", TestEndToEndFlow);

            Console.WriteLine(failures == 0 ? "缺陷判定节点自测通过" : "缺陷判定节点自测失败: " + failures);
            return failures == 0 ? 0 : 1;
        }

        private static void Require(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        private static JObject MakeEntry(int index, int originIndex, JArray dets, bool? ok = null, JToken reason = null)
        {
            return new JObject
            {
                ["type"] = "local",
                ["index"] = index,
                ["origin_index"] = originIndex,
                ["sample_results"] = dets ?? new JArray(),
                ["ok"] = ok.HasValue ? (JToken)ok.Value : JValue.CreateNull(),
                ["reason"] = reason ?? JValue.CreateNull()
            };
        }

        private static JObject MakeDet(string categoryName)
        {
            return new JObject
            {
                ["category_name"] = categoryName,
                ["category_id"] = 0,
                ["score"] = 0.9,
                ["bbox"] = new JArray(10, 10, 30, 30)
            };
        }

        private static void TestEmptyDetectionsOk()
        {
            GraphExecutor.EnsureModulesRegistered();
            Type moduleType = ModuleRegistry.Get("post_process/defect_check");
            Require(moduleType == typeof(DefectCheck), "未注册 post_process/defect_check");

            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var mod = new DefectCheck(1);
                var images = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) };
                var results = new JArray { MakeEntry(0, 0, new JArray()) };
                var io = mod.Process(images, results);
                var entry = io.ResultList[0] as JObject;
                Require(entry["ok"]?.Value<bool>() == true, "0检出应为OK");
                Require(entry["reason"] == null || entry["reason"].Type == JTokenType.Null, "OK时reason应为null");
                Require(Convert.ToBoolean(mod.ScalarOutputsByName["ok"]) == true, "标量ok应为true");
                Require(string.Equals(mod.ScalarOutputsByName["reason"]?.ToString(), string.Empty, StringComparison.Ordinal), "标量reason应为空");
            }
        }

        private static void TestAnyDetectionNg()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var mod = new DefectCheck(1);
                var images = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) };
                var results = new JArray { MakeEntry(0, 0, new JArray { MakeDet("划痕"), MakeDet("黑点") }) };
                var io = mod.Process(images, results);
                var entry = io.ResultList[0] as JObject;
                Require(entry["ok"]?.Value<bool>() == false, "有检出应为NG");
                var reasonArr = entry["reason"] as JArray;
                Require(reasonArr != null && reasonArr.Count == 1 && reasonArr[0].ToString() == "检测到 2 个缺陷", "NG原因错误");
                Require(Convert.ToBoolean(mod.ScalarOutputsByName["ok"]) == false, "标量ok应为false");
                Require(mod.ScalarOutputsByName["reason"]?.ToString() == "检测到 2 个缺陷", "标量reason错误");
            }
        }

        private static void TestGroupMultipleEntriesSameOrigin()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var mod = new DefectCheck(1);
                var images = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) };
                var results = new JArray
                {
                    MakeEntry(0, 0, new JArray()),
                    MakeEntry(1, 0, new JArray { MakeDet("污渍"), MakeDet("破损") })
                };
                var io = mod.Process(images, results);
                Require(io.ResultList[0]["ok"]?.Value<bool>() == false, "entry0应为NG");
                Require(io.ResultList[1]["ok"]?.Value<bool>() == false, "entry1应为NG");
                Require(io.ResultList[0]["reason"]?[0]?.ToString() == "检测到 2 个缺陷", "entry0汇总reason错误");
                Require(io.ResultList[1]["reason"]?[0]?.ToString() == "检测到 2 个缺陷", "entry1汇总reason错误");
            }
        }

        private static void TestMultiImageBatch()
        {
            using (var img0 = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            using (var img1 = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var mod = new DefectCheck(1);
                var images = new List<ModuleImage>
                {
                    new ModuleImage(img0, img0, new TransformationState(64, 64), 0),
                    new ModuleImage(img1, img1, new TransformationState(64, 64), 1)
                };
                var results = new JArray
                {
                    MakeEntry(0, 0, new JArray { MakeDet("毛刺") }),
                    MakeEntry(1, 1, new JArray())
                };
                var io = mod.Process(images, results);
                Require(io.ResultList[0]["ok"]?.Value<bool>() == false, "图0应为NG");
                Require(io.ResultList[1]["ok"]?.Value<bool>() == true, "图1应为OK");
                Require(Convert.ToBoolean(mod.ScalarOutputsByName["ok"]) == false, "批次标量ok应为false");
            }
        }

        private static void TestStickyOkFalsePreserved()
        {
            using (var image = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var mod = new DefectCheck(1);
                var images = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(64, 64), 0) };

                var ioPass = mod.Process(images, new JArray { MakeEntry(0, 0, new JArray(), false, new JArray("上游失败")) });
                Require(ioPass.ResultList[0]["ok"]?.Value<bool>() == false, "上游NG应保持");
                Require((ioPass.ResultList[0]["reason"] as JArray)?.Count == 1 && ioPass.ResultList[0]["reason"][0].ToString() == "上游失败", "上游原因应保留");

                var ioFail = mod.Process(images, new JArray { MakeEntry(0, 0, new JArray { MakeDet("裂纹") }, false, new JArray("上游失败")) });
                var reasons = ioFail.ResultList[0]["reason"] as JArray;
                Require(reasons != null && reasons.Count == 2 && reasons[0].ToString() == "上游失败" && reasons[1].ToString() == "检测到 1 个缺陷", "失败原因应追加");
            }
        }

        private static void TestMissingEntryAndEmptyInputs()
        {
            using (var image = new Mat(32, 48, MatType.CV_8UC3, Scalar.Black))
            {
                var mod = new DefectCheck(1);
                var images = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(48, 32), 0) };
                var io = mod.Process(images, new JArray());
                Require(io.ResultList.Count == 1, "缺省local应补齐1条");
                Require(io.ResultList[0]["ok"]?.Value<bool>() == true, "补齐空entry应为OK");
                Require(io.ResultList[0]["origin_index"]?.Value<int>() == 0, "补齐origin_index应为0");
                Require(Convert.ToBoolean(mod.ScalarOutputsByName["ok"]) == true, "空结果标量ok应为true");

                var emptyIo = mod.Process(new List<ModuleImage>(), new JArray());
                Require(emptyIo.ImageList.Count == 0 && emptyIo.ResultList.Count == 0, "全空输入应返回空");
                Require(Convert.ToBoolean(mod.ScalarOutputsByName["ok"]) == true, "全空输入标量ok应为true");
            }
        }

        private static void TestEndToEndFlow()
        {
            using (var image = new Mat(40, 40, MatType.CV_8UC3, Scalar.Black))
            {
                var wrap = new ModuleImage(image, image, new TransformationState(40, 40), 0);

                var ctxNg = new ExecutionContext();
                var checkerNg = new DefectCheck(2, context: ctxNg);
                var retNg = new ReturnJson(3, context: ctxNg);
                var ioNg = checkerNg.Process(new List<ModuleImage> { wrap }, new JArray { MakeEntry(0, 0, new JArray { MakeDet("缺口") }) });
                retNg.Process(ioNg.ImageList, ioNg.ResultList);
                var fjNg = ctxNg.Get<Dictionary<string, object>>("frontend_json", null);
                var lastNg = fjNg["last"] as Dictionary<string, object>;
                var byImgNg = lastNg["by_image"] as List<Dictionary<string, object>>;
                Require(string.Equals(lastNg["okng"]?.ToString(), "NG", StringComparison.Ordinal), "ReturnJson NG 错误");
                Require(byImgNg != null && byImgNg.Count == 1 && (byImgNg[0]["ok"] as bool?) == false, "ReturnJson by_image[0].ok 错误");
                var reasonNg = byImgNg[0]["reason"] as JArray;
                Require(reasonNg != null && reasonNg.Count == 1 && reasonNg[0].ToString() == "检测到 1 个缺陷", "ReturnJson NG reason 错误");

                var ctxOk = new ExecutionContext();
                var checkerOk = new DefectCheck(2, context: ctxOk);
                var retOk = new ReturnJson(3, context: ctxOk);
                var ioOk = checkerOk.Process(new List<ModuleImage> { wrap }, new JArray { MakeEntry(0, 0, new JArray()) });
                retOk.Process(ioOk.ImageList, ioOk.ResultList);
                var fjOk = ctxOk.Get<Dictionary<string, object>>("frontend_json", null);
                var lastOk = fjOk["last"] as Dictionary<string, object>;
                var byImgOk = lastOk["by_image"] as List<Dictionary<string, object>>;
                Require(string.Equals(lastOk["okng"]?.ToString(), "OK", StringComparison.Ordinal), "ReturnJson OK 错误");
                Require(byImgOk != null && byImgOk.Count == 1 && (byImgOk[0]["ok"] as bool?) == true, "ReturnJson OK by_image[0].ok 错误");
                var reasonOkToken = byImgOk[0].ContainsKey("reason") ? byImgOk[0]["reason"] as JToken : null;
                Require(reasonOkToken == null || reasonOkToken.Type == JTokenType.Null, "ReturnJson OK reason 应为空");
            }
        }
    }
}
