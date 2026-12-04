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
                try
                {
                    test();
                    Console.WriteLine("通过 " + name);
                }
                catch (Exception ex)
                {
                    failures++;
                    Console.WriteLine("失败 " + name + ": " + ex.ToString());
                }
            };

            check("模块注册与默认输出", TestRegisterAndBasicBright);
            check("纯色全等图返回全黑", TestUniformImageReturnsEmpty);
            check("暗目标与手动阈值", TestDarkPolarityAndManualThreshold);
            check("自适应局部阈值", TestAdaptiveThreshold);
            check("形态学开运算与闭运算", TestMorphologyOpenClose);
            check("孔洞填充与保留及 CComp 轮廓", TestHoleFillRetainAndCComp);
            check("面积过滤、排序与数量截断", TestAreaFilterSortAndMaxResults);
            check("4连通与8连通差异", TestConnectivity4Vs8);
            check("类别名空白回退与非法参数拒绝", TestCategoryFallbackAndInvalidParams);
            check("完整流程图端口路由与 WithScore", TestEndToEndFlowGraph);

            Console.WriteLine(failures == 0 ? "斑点分析节点自测通过" : "斑点分析节点自测失败: " + failures);
            return failures == 0 ? 0 : 1;
        }

        private static void Require(bool cond, string msg)
        {
            if (!cond) throw new Exception(msg);
        }

        private static ModuleImage WrapMat(Mat mat, int origIdx = 0)
        {
            return new ModuleImage(mat, mat, new TransformationState(mat.Cols, mat.Rows), origIdx);
        }

        private static void TestRegisterAndBasicBright()
        {
            GraphExecutor.EnsureModulesRegistered();
            Require(ModuleRegistry.Get("pre_process/blob_analysis") == typeof(BlobAnalysis), "未注册 pre_process/blob_analysis");

            using (var gray = new Mat(60, 60, MatType.CV_8UC1, Scalar.Black))
            using (var rgb = new Mat())
            {
                Cv2.Rectangle(gray, new Rect(10, 10, 12, 12), Scalar.All(220), -1);
                Cv2.CvtColor(gray, rgb, ColorConversionCodes.GRAY2RGB);

                var mod = new BlobAnalysis(1, "斑点分析", new Dictionary<string, object>());
                var io = mod.Process(new List<ModuleImage> { WrapMat(rgb) }, new JArray());

                Require(io.ImageList.Count == 1, "应透传输入图像");
                Require(io.ResultList.Count == 1, "结果条目数量应为 1");
                Require(mod.ExtraOutputs.Count == 1 && mod.ExtraOutputs[0].ImageList.Count == 1, "应输出 binary_image 通道");
                Require(Convert.ToInt32(mod.ScalarOutputsByName["count"]) == 1, "count 标量应为 1");

                var dets = io.ResultList[0]["sample_results"] as JArray;
                Require(dets != null && dets.Count == 1, "应检出 1 个斑点");
                var det = dets[0] as JObject;
                Require(det.Value<string>("category_name") == "斑点", "默认类别应为 斑点");
                Require(det.Value<bool>("with_score") == false, "with_score 应为 false");
                Require(det.Value<int>("area") == 144, "面积应为 144");
                var bbox = det["bbox"] as JArray;
                Require(bbox != null && bbox[0].Value<int>() == 10 && bbox[1].Value<int>() == 10 && bbox[2].Value<int>() == 12 && bbox[3].Value<int>() == 12, "bbox 应为 [10,10,12,12]");

                Mat binImg = mod.ExtraOutputs[0].ImageList[0].ImageObject;
                Require(binImg.Channels() == 3 && binImg.Rows == 60 && binImg.Cols == 60, "binary_image 应为 60x60 3通道");
            }
        }

        private static void TestUniformImageReturnsEmpty()
        {
            using (var uniform = new Mat(32, 32, MatType.CV_8UC3, new Scalar(120, 120, 120)))
            {
                foreach (string mode in new[] { "auto", "adaptive" })
                {
                    var mod = new BlobAnalysis(2, "斑点", new Dictionary<string, object> { ["threshold_mode"] = mode });
                    var io = mod.Process(new List<ModuleImage> { WrapMat(uniform) });
                    Require(Convert.ToInt32(mod.ScalarOutputsByName["count"]) == 0, $"{mode} 纯色图应返回 0");
                    var dets = io.ResultList[0]["sample_results"] as JArray;
                    Require(dets.Count == 0, $"{mode} 纯色图应无结果");
                    using (var binGray = new Mat())
                    {
                        Cv2.CvtColor(mod.ExtraOutputs[0].ImageList[0].ImageObject, binGray, ColorConversionCodes.RGB2GRAY);
                        Require(Cv2.CountNonZero(binGray) == 0, $"{mode} 纯色图 binary_image 应全黑");
                    }
                }
            }
        }

        private static void TestDarkPolarityAndManualThreshold()
        {
            using (var gray = new Mat(50, 50, MatType.CV_8UC1, Scalar.All(200)))
            {
                Cv2.Rectangle(gray, new Rect(5, 8, 10, 10), Scalar.All(40), -1);
                var mod = new BlobAnalysis(3, "斑点", new Dictionary<string, object>
                {
                    ["polarity"] = "dark",
                    ["threshold_mode"] = "manual",
                    ["threshold"] = 100
                });
                var io = mod.Process(new List<ModuleImage> { WrapMat(gray) });
                var dets = io.ResultList[0]["sample_results"] as JArray;
                Require(dets.Count == 1 && dets[0].Value<int>("area") == 100, "暗目标手动阈值应检出 100 像素区域");
            }
        }

        private static void TestAdaptiveThreshold()
        {
            using (var gray = new Mat(80, 80, MatType.CV_8UC1))
            {
                // 平缓渐变背景（每像素梯度 ~1，远小于 adaptive_offset=15）
                for (int y = 0; y < 80; y++)
                {
                    for (int x = 0; x < 80; x++)
                    {
                        gray.Set<byte>(y, x, (byte)(50 + x));
                    }
                }
                Cv2.Rectangle(gray, new Rect(10, 10, 6, 6), Scalar.All(105), -1);
                Cv2.Rectangle(gray, new Rect(55, 50, 6, 6), Scalar.All(180), -1);

                var mod = new BlobAnalysis(4, "斑点", new Dictionary<string, object>
                {
                    ["threshold_mode"] = "adaptive",
                    ["adaptive_block_size"] = 20, // 偶数应自动调整为 21
                    ["adaptive_offset"] = 15,
                    ["min_area"] = 10
                });
                var io = mod.Process(new List<ModuleImage> { WrapMat(gray) });
                var dets = io.ResultList[0]["sample_results"] as JArray;
                Require(dets.Count == 2, "自适应阈值应同时检出左右两处局部亮斑，实际为 " + dets.Count);
            }
        }

        private static void TestMorphologyOpenClose()
        {
            using (var gray = new Mat(40, 40, MatType.CV_8UC1, Scalar.Black))
            {
                // 一个 10x10 主体和孤立 1x1 噪点
                Cv2.Rectangle(gray, new Rect(5, 5, 10, 10), Scalar.All(255), -1);
                gray.Set<byte>(30, 30, 255);

                var openMod = new BlobAnalysis(5, "开运算", new Dictionary<string, object>
                {
                    ["threshold_mode"] = "manual",
                    ["threshold"] = 128,
                    ["morph_mode"] = "open",
                    ["morph_kernel_size"] = 2, // 偶数自动取 3
                    ["min_area"] = 1
                });
                var openIo = openMod.Process(new List<ModuleImage> { WrapMat(gray) });
                Require((openIo.ResultList[0]["sample_results"] as JArray).Count == 1, "开运算应去除孤立噪点");

                // 两个距离 1 像素的块，闭运算连接为 1 个
                using (var two = new Mat(40, 40, MatType.CV_8UC1, Scalar.Black))
                {
                    Cv2.Rectangle(two, new Rect(5, 5, 6, 6), Scalar.All(255), -1);
                    Cv2.Rectangle(two, new Rect(12, 5, 6, 6), Scalar.All(255), -1);
                    var closeMod = new BlobAnalysis(6, "闭运算", new Dictionary<string, object>
                    {
                        ["threshold_mode"] = "manual",
                        ["threshold"] = 128,
                        ["morph_mode"] = "close",
                        ["morph_kernel_size"] = 3,
                        ["min_area"] = 1
                    });
                    var closeIo = closeMod.Process(new List<ModuleImage> { WrapMat(two) });
                    Require((closeIo.ResultList[0]["sample_results"] as JArray).Count == 1, "闭运算应连接相邻区域");
                }
            }
        }

        private static void TestHoleFillRetainAndCComp()
        {
            using (var gray = new Mat(50, 50, MatType.CV_8UC1, Scalar.Black))
            {
                // 30x30 外方块，中间 10x10 镂空孔洞 -> 面积 900 - 100 = 800
                Cv2.Rectangle(gray, new Rect(10, 10, 30, 30), Scalar.All(255), -1);
                Cv2.Rectangle(gray, new Rect(20, 20, 10, 10), Scalar.Black, -1);

                var wrap = WrapMat(gray);

                var fillMod = new BlobAnalysis(7, "填洞", new Dictionary<string, object>
                {
                    ["threshold_mode"] = "manual",
                    ["threshold"] = 128,
                    ["hole_mode"] = "fill"
                });
                var fillIo = fillMod.Process(new List<ModuleImage> { wrap });
                var fillDet = (fillIo.ResultList[0]["sample_results"] as JArray)[0] as JObject;
                Require(fillDet.Value<int>("area") == 900, "hole_mode=fill 后面积应为 900");

                var retainMod = new BlobAnalysis(8, "留洞", new Dictionary<string, object>
                {
                    ["threshold_mode"] = "manual",
                    ["threshold"] = 128,
                    ["hole_mode"] = "retain"
                });
                var retainIo = retainMod.Process(new List<ModuleImage> { wrap });
                var retainDet = (retainIo.ResultList[0]["sample_results"] as JArray)[0] as JObject;
                Require(retainDet.Value<int>("area") == 800, "hole_mode=retain 后面积应为 800");

                // 经过 ReturnJson (emit_poly=true) 时，with_score=false 应使用 RetrievalModes.CComp 保留孔洞轮廓
                var ctx = new ExecutionContext();
                ctx.Set("return_json_emit_poly", true);
                var retMod = new ReturnJson(9, "输出", new Dictionary<string, object>(), ctx);
                retMod.Process(retainIo.ImageList, retainIo.ResultList);

                var feJson = ctx.Get<Dictionary<string, object>>("frontend_json", null);
                var lastPayload = feJson["last"] as Dictionary<string, object>;
                var byImage = lastPayload["by_image"] as List<Dictionary<string, object>>;
                var outRes = (byImage[0]["results"] as List<Dictionary<string, object>>)[0];
                Require((bool)outRes["with_score"] == false, "ReturnJson 应透传 with_score=false");
                var poly = outRes["poly"] as List<object>;
                Require(poly != null && poly.Count == 2, "RETR_CCOMP 应提取外轮廓+内孔洞共 2 个多边形环，实际为 " + (poly == null ? 0 : poly.Count));
            }
        }

        private static void TestAreaFilterSortAndMaxResults()
        {
            using (var gray = new Mat(60, 60, MatType.CV_8UC1, Scalar.Black))
            {
                Cv2.Rectangle(gray, new Rect(2, 2, 4, 4), Scalar.All(255), -1);   // 面积 16
                Cv2.Rectangle(gray, new Rect(20, 2, 6, 6), Scalar.All(255), -1);  // 面积 36
                Cv2.Rectangle(gray, new Rect(10, 30, 5, 5), Scalar.All(255), -1); // 面积 25
                Cv2.Rectangle(gray, new Rect(30, 30, 5, 5), Scalar.All(255), -1); // 面积 25

                var mod = new BlobAnalysis(10, "过滤排序", new Dictionary<string, object>
                {
                    ["threshold_mode"] = "manual",
                    ["threshold"] = 128,
                    ["min_area"] = 20,
                    ["max_area"] = 30,
                    ["max_results"] = 2
                });
                var io = mod.Process(new List<ModuleImage> { WrapMat(gray) });
                var dets = io.ResultList[0]["sample_results"] as JArray;
                Require(dets.Count == 2, "面积 [20, 30] 截断后应为 2 个");
                Require(dets[0].Value<int>("area") == 25 && dets[0]["bbox"][0].Value<int>() == 10, "同等面积应按位置升序排在前面");
                Require(dets[1].Value<int>("area") == 25 && dets[1]["bbox"][0].Value<int>() == 30, "第二个应为 x=30");
            }
        }

        private static void TestConnectivity4Vs8()
        {
            using (var gray = new Mat(20, 20, MatType.CV_8UC1, Scalar.Black))
            {
                // 两个仅在对角点相连的 3x3 方块
                Cv2.Rectangle(gray, new Rect(2, 2, 3, 3), Scalar.All(255), -1); // [2..4, 2..4]
                Cv2.Rectangle(gray, new Rect(5, 5, 3, 3), Scalar.All(255), -1); // [5..7, 5..7]

                var mod8 = new BlobAnalysis(11, "8连通", new Dictionary<string, object>
                {
                    ["threshold_mode"] = "manual",
                    ["threshold"] = 128,
                    ["connectivity"] = 8,
                    ["min_area"] = 1
                });
                Require((mod8.Process(new List<ModuleImage> { WrapMat(gray) }).ResultList[0]["sample_results"] as JArray).Count == 1, "8 连通应合并为 1 个");

                var mod4 = new BlobAnalysis(12, "4连通", new Dictionary<string, object>
                {
                    ["threshold_mode"] = "manual",
                    ["threshold"] = 128,
                    ["connectivity"] = 4,
                    ["min_area"] = 1
                });
                Require((mod4.Process(new List<ModuleImage> { WrapMat(gray) }).ResultList[0]["sample_results"] as JArray).Count == 2, "4 连通应拆分为 2 个");
            }
        }

        private static void TestCategoryFallbackAndInvalidParams()
        {
            using (var gray = new Mat(20, 20, MatType.CV_8UC1, Scalar.Black))
            {
                Cv2.Rectangle(gray, new Rect(2, 2, 6, 6), Scalar.All(255), -1);
                var blankMod = new BlobAnalysis(13, "空白类名", new Dictionary<string, object>
                {
                    ["category_name"] = "   ",
                    ["threshold_mode"] = "manual",
                    ["threshold"] = 128
                });
                var io = blankMod.Process(new List<ModuleImage> { WrapMat(gray) });
                var det = (io.ResultList[0]["sample_results"] as JArray)[0] as JObject;
                Require(det.Value<string>("category_name") == "斑点", "空白 category_name 应回退为 斑点");

                foreach (var badProps in new[]
                {
                    new Dictionary<string, object> { ["polarity"] = "unknown" },
                    new Dictionary<string, object> { ["connectivity"] = 6 },
                    new Dictionary<string, object> { ["min_area"] = -5 },
                    new Dictionary<string, object> { ["threshold_mode"] = "invalid" }
                })
                {
                    bool threw = false;
                    try
                    {
                        new BlobAnalysis(14, "非法", badProps).Process(new List<ModuleImage> { WrapMat(gray) });
                    }
                    catch (ArgumentException)
                    {
                        threw = true;
                    }
                    Require(threw, "非法参数应抛出 ArgumentException");
                }
            }
        }

        private static void TestEndToEndFlowGraph()
        {
            GraphExecutor.EnsureModulesRegistered();
            var nodes = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object>
                {
                    ["id"] = 1,
                    ["order"] = 1,
                    ["type"] = "input/image",
                    ["properties"] = new Dictionary<string, object>(),
                    ["inputs"] = new List<object>(),
                    ["outputs"] = new List<object>
                    {
                        new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["links"] = new List<object> { 1 } },
                        new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["links"] = new List<object> { 2 } }
                    }
                },
                new Dictionary<string, object>
                {
                    ["id"] = 2,
                    ["order"] = 2,
                    ["type"] = "pre_process/blob_analysis",
                    ["properties"] = new Dictionary<string, object>
                    {
                        ["hole_mode"] = "retain",
                        ["category_name"] = "气泡"
                    },
                    ["inputs"] = new List<object>
                    {
                        new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["link"] = 1 },
                        new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["link"] = 2 }
                    },
                    ["outputs"] = new List<object>
                    {
                        new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["links"] = new List<object> { 3 } },
                        new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["links"] = new List<object> { 4 } },
                        new Dictionary<string, object> { ["name"] = "binary_image", ["type"] = "image_chan", ["links"] = new List<object>() },
                        new Dictionary<string, object> { ["name"] = "count", ["type"] = "int", ["links"] = new List<object>() }
                    }
                },
                new Dictionary<string, object>
                {
                    ["id"] = 3,
                    ["order"] = 3,
                    ["type"] = "output/return_json",
                    ["properties"] = new Dictionary<string, object>(),
                    ["inputs"] = new List<object>
                    {
                        new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["link"] = 3 },
                        new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["link"] = 4 }
                    },
                    ["outputs"] = new List<object>()
                }
            };

            using (var gray = new Mat(60, 60, MatType.CV_8UC1, Scalar.Black))
            using (var rgb = new Mat())
            {
                Cv2.Rectangle(gray, new Rect(10, 10, 24, 24), Scalar.All(255), -1);
                Cv2.Rectangle(gray, new Rect(18, 18, 8, 8), Scalar.Black, -1);
                Cv2.CvtColor(gray, rgb, ColorConversionCodes.GRAY2RGB);

                var ctx = new ExecutionContext();
                ctx.Set("frontend_image_mats", new List<Mat> { rgb });
                var executor = new GraphExecutor(nodes, ctx);
                var outputs = executor.Run();
                var blobScalars = outputs[2]["scalars"] as Dictionary<int, object>;
                Require(blobScalars != null && Convert.ToInt32(blobScalars[3]) == 1, "GraphExecutor 应导出 count=1");

                // 通过 FlowGraphModel 验证 WithScore=false 与 Mask 孔洞还原
                var flowModel = new FlowGraphModel();
                var rootDict = new Dictionary<string, object> { ["nodes"] = nodes };
                // 利用 ParseNewFormatEntry 验证公开数据结构转换
                var feJson = ctx.Get<Dictionary<string, object>>("frontend_json", null);
                var last = JObject.FromObject(feJson["last"]);
                var byImg = last["by_image"] as JArray;
                var firstItem = byImg[0]["results"][0] as JObject;
                Require(firstItem.Value<bool>("with_score") == false, "Flow JSON 应保留 with_score=false");
                Require(firstItem.Value<string>("category_name") == "气泡", "类别名应为 气泡");
                using (var decodedMask = MaskRleUtils.MaskInfoToMat(firstItem["mask_rle"]))
                {
                    Require(decodedMask.At<byte>(12, 12) == 0, "孔洞中心 (22,22) 在局部坐标 (12,12) 应为 0");
                    Require(decodedMask.At<byte>(2, 2) == 255, "环形实体像素应为 255");
                    var obj = new Utils.CSharpObjectResult(0, "气泡", 1.0f, 512, new List<double> { 10, 10, 24, 24 }, true, decodedMask, true, false, -100, null, false);
                    Require(!obj.ToString().Contains("Score:"), "WithScore=false 时 ToString 不应包含 Score");
                }
            }
        }
    }
}
