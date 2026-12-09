using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DlcvModules;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class FlowIndexSelfTest
    {
        private sealed class EchoItemsModule : BaseModule
        {
            public EchoItemsModule(int nodeId, ExecutionContext context = null)
                : base(nodeId, "EchoItems", null, context)
            {
            }

            protected override List<FlowItem> ProcessItems(List<FlowItem> items)
            {
                var kept = new List<FlowItem>();
                foreach (var item in items)
                {
                    if (!item.HasLocalEntry) continue;
                    kept.Add(item.WithResults(item.Results));
                }
                return kept;
            }
        }

        private sealed class LegacyNoIdModule : BaseModule
        {
            static LegacyNoIdModule()
            {
                ModuleRegistry.Register("test/legacy_no_id", typeof(LegacyNoIdModule));
            }

            public LegacyNoIdModule(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
                : base(nodeId, title, properties, context)
            {
            }

            public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
            {
                var images = imageList ?? new List<ModuleImage>();
                var outResults = new JArray();
                for (int i = 0; i < images.Count; i++)
                {
                    outResults.Add(new JObject
                    {
                        ["type"] = "local",
                        ["index"] = i,
                        ["origin_index"] = images[i].OriginalIndex,
                        ["transform"] = images[i].TransformState != null ? JObject.FromObject(images[i].TransformState.ToDict()) : null,
                        ["sample_results"] = new JArray
                        {
                            new JObject
                            {
                                ["category_id"] = 1,
                                ["category_name"] = "legacy_" + i,
                                ["score"] = 0.9,
                                ["bbox"] = new JArray(2, 3, 10, 10),
                                ["with_bbox"] = true
                            }
                        }
                    });
                }
                return new ModuleIO(images, outResults);
            }
        }

        public static int Run()
        {
            Console.WriteLine("==== 流程唯一索引与统一匹配层自测 ====");
            try
            {
                TestImageIdThreadSafetyAndImmutability();
                TestDeriveCropVsDeriveTransform();
                TestChannelMatcherAndSiblingIsolation();
                TestFlowItemPackUnpackAndBaseModuleProcessItems();
                TestFlowResultLookupCrossBranchAndBidirectionalTransform();
                TestFlowResultLookupLegacyFallbackWithoutImageId();
                TestGraphExecutorAutoStamping();
                TestMergeResultsPreservesOriginIndex();
                TestFilterReorderAndCrossBranchModules();
                TestSlidingMergeAndReturnJsonIsolation();
                Console.WriteLine("流程唯一索引与统一匹配层自测全部通过");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("流程唯一索引与统一匹配层自测失败: " + ex.Message);
                Console.WriteLine(ex.StackTrace);
                return 1;
            }
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static JObject MakeDet(string category, double score, double x = 4, double y = 4, double w = 12, double h = 12)
        {
            return new JObject
            {
                ["category_id"] = 1,
                ["category_name"] = category,
                ["score"] = score,
                ["bbox"] = new JArray(x, y, w, h),
                ["with_bbox"] = true,
                ["with_angle"] = false,
                ["angle"] = -100.0
            };
        }

        private static void TestImageIdThreadSafetyAndImmutability()
        {
            var allocated = new ConcurrentBag<long>();
            Parallel.For(0, 2000, _ => allocated.Add(FlowIndex.AllocateImageId()));
            var distinct = new HashSet<long>(allocated);
            Require(distinct.Count == 2000, "并发分配 ImageId 存在重复");
            Require(distinct.All(id => id > 0), "ImageId 必须为正整数");

            using (var mat = new Mat(32, 32, MatType.CV_8UC3, Scalar.Black))
            {
                var img = new ModuleImage(mat, mat, new TransformationState(32, 32), originalIndex: 3);
                Require(img.ImageId > 0, "ModuleImage 未自动分配正整数 ImageId");
                Require(img.TargetId == img.ImageId, "根图 TargetId 应等于自身 ImageId");
                Require(img.ParentImageId == 0, "根图 ParentImageId 应为 0");
                Require(img.OriginalIndex == 3, "OriginalIndex 应保持传入值");
                var meta = img.ToMeta();
                Require(Convert.ToInt64(meta["image_id"]) == img.ImageId, "ToMeta 应包含 image_id");
            }
            Console.WriteLine("PASS ImageId 并发唯一性与只读元数据");
        }

        private static void TestDeriveCropVsDeriveTransform()
        {
            using (var rootMat = new Mat(100, 100, MatType.CV_8UC3, Scalar.Black))
            using (var cropMatA = new Mat(30, 30, MatType.CV_8UC3, Scalar.All(10)))
            using (var cropMatB = new Mat(30, 30, MatType.CV_8UC3, Scalar.All(20)))
            using (var rotMat = new Mat(30, 30, MatType.CV_8UC3, Scalar.All(30)))
            {
                var rootState = new TransformationState(100, 100);
                var root = new ModuleImage(rootMat, rootMat, rootState, originalIndex: 0);

                var stateA = rootState.DeriveChild(new double[] { 1, 0, -10, 0, 1, -10 }, 30, 30);
                var stateB = rootState.DeriveChild(new double[] { 1, 0, -50, 0, 1, -10 }, 30, 30);
                var cropA = root.DeriveCrop(cropMatA, stateA, uniqueId: "crop-a");
                var cropB = root.DeriveCrop(cropMatB, stateB, uniqueId: "crop-b");

                Require(cropA.ImageId != root.ImageId && cropB.ImageId != root.ImageId && cropA.ImageId != cropB.ImageId,
                    "裁图应分配各自独立的 ImageId");
                Require(cropA.ParentImageId == root.ImageId && cropB.ParentImageId == root.ImageId,
                    "裁图应记录 ParentImageId");
                Require(cropA.TargetId == cropA.ImageId && cropB.TargetId == cropB.ImageId && cropA.TargetId != cropB.TargetId,
                    "兄弟裁图应拥有独立 TargetId");

                var rotState = stateA.DeriveChild(new double[] { 0, 1, 0, -1, 0, 29 }, 30, 30);
                var cropARot = cropA.DeriveTransform(rotMat, rotState);
                Require(cropARot.ImageId != cropA.ImageId, "一对一变换应分配新 ImageId");
                Require(cropARot.TargetId == cropA.TargetId, "一对一变换应共享 TargetId");
                Require(cropARot.ParentImageId == cropA.ParentImageId, "一对一变换应继承 ParentImageId");
                Require(cropARot.UniqueId == "crop-a", "一对一变换应继承 UniqueId");
            }
            Console.WriteLine("PASS DeriveCrop 与 DeriveTransform 关系语义");
        }

        private static void TestChannelMatcherAndSiblingIsolation()
        {
            using (var rootMat = new Mat(100, 100, MatType.CV_8UC3, Scalar.Black))
            using (var matA = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(1)))
            using (var matB = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(2)))
            {
                var rel = new FlowRelations();
                var rootState = new TransformationState(100, 100);
                var root = new ModuleImage(rootMat, rootMat, rootState, 0);
                var cropA = root.DeriveCrop(matA, rootState.DeriveChild(new double[] { 1, 0, -10, 0, 1, -10 }, 20, 20));
                var cropB = root.DeriveCrop(matB, rootState.DeriveChild(new double[] { 1, 0, -40, 0, 1, -10 }, 20, 20));
                var cropARot = cropA.DeriveTransform(matA, cropA.TransformState.DeriveChild(new double[] { -1, 0, 19, 0, -1, 19 }, 20, 20));
                rel.RegisterImages(new[] { root, cropA, cropB, cropARot });

                // 通道中仅剩筛选后的兄弟裁图 cropB；来自 cropA 的结果即使 index=0 也必须被隔离
                var matcher = new ChannelMatcher(new[] { cropB }, rel);
                var entryFromA = FlowIndex.MakeLocalResult(cropA, new JArray(MakeDet("A", 0.9)), index: 0);
                bool anyId = matcher.HasAnyIdMatch(new JArray(entryFromA));
                Require(!anyId, "不同兄弟裁图不应产生 ID 命中");
                Require(matcher.IsFilteredOther(entryFromA, anyId), "同源兄弟裁图结果应被识别为被筛掉的其它项");
                int posA = matcher.MatchPos(entryFromA, strictId: matcher.IsFilteredOther(entryFromA, anyId), foldIndices: true);
                Require(posA == -1, "兄弟裁图隔离失败：cropA 的结果误绑定到 cropB");

                // 双向 target_id 匹配：通道含旋转后的 cropARot，来自 cropA 的结果按 TargetId 精确命中
                var matcherRot = new ChannelMatcher(new[] { cropARot }, rel);
                int posRot = matcherRot.MatchPos(entryFromA, strictId: true);
                Require(posRot == 0, "同目标变换图应按 TargetId 精确匹配");

                // indexExclusive 与 transformExclusive
                var entryBadIdx = new JObject
                {
                    ["type"] = "local",
                    ["index"] = 5,
                    ["origin_index"] = 0,
                    ["sample_results"] = new JArray()
                };
                Require(matcher.MatchPos(entryBadIdx, indexExclusive: true) == -1, "indexExclusive 下越界 index 不应回退 origin_index");
                var entryBadTf = new JObject
                {
                    ["type"] = "local",
                    ["index"] = 0,
                    ["origin_index"] = 0,
                    ["transform"] = JObject.FromObject(cropA.TransformState.ToDict()),
                    ["sample_results"] = new JArray()
                };
                Require(matcher.MatchPos(entryBadTf, preferTransform: true, transformExclusive: true) == -1,
                    "transformExclusive 下未命中 transform 不应回退 index");

                // 父图结果传入子图通道：虽无更上层祖先，但与子图存在血缘关系，不应误绑到子图
                var entryFromRoot = FlowIndex.MakeLocalResult(root, new JArray(MakeDet("ROOT", 0.9)), index: 0);
                bool anyRootId = matcher.HasAnyIdMatch(new JArray(entryFromRoot));
                Require(!anyRootId, "父图 image_id 在子图通道中不应命中");
                Require(matcher.IsFilteredOther(entryFromRoot, anyRootId), "父图结果进入子图通道时应识别为血缘相关且非当前帧");
                Require(matcher.MatchPos(entryFromRoot, strictId: matcher.IsFilteredOther(entryFromRoot, anyRootId), foldIndices: true) == -1,
                    "父图结果不应通过 index/origin_index 误绑到子图");

                // 外部独立重建的 ModuleImage（无血缘关系且通道无任何 ID 命中）仍允许历史回退
                using (var extMat = new Mat(20, 20, MatType.CV_8UC3, Scalar.All(9)))
                {
                    var extImg = new ModuleImage(extMat, extMat, new TransformationState(20, 20), 0);
                    var entryFromExt = FlowIndex.MakeLocalResult(extImg, new JArray(MakeDet("EXT", 0.9)), index: 0);
                    bool anyExtId = matcher.HasAnyIdMatch(new JArray(entryFromExt));
                    Require(!matcher.IsFilteredOther(entryFromExt, anyExtId), "无血缘关系的外部图像结果不应被误判为兄弟裁图");
                    Require(matcher.MatchPos(entryFromExt, strictId: matcher.IsFilteredOther(entryFromExt, anyExtId), foldIndices: true) == 0,
                        "外部无血缘关系重建图像在无 ID 命中时应允许历史回退");
                }

                // 混合带 ID 与无 ID 历史记录打包：无 ID 记录仍应按历史索引正常绑定，不被同通道的严格 ID 策略误伤
                var mixedResults = new JArray
                {
                    entryFromA,
                    new JObject
                    {
                        ["type"] = "local",
                        ["index"] = 0,
                        ["origin_index"] = 0,
                        ["sample_results"] = new JArray(MakeDet("LEGACY_MIX", 0.8))
                    }
                };
                var packedMixed = FlowIndex.PackFlowItems(new[] { cropB }, mixedResults, rel);
                Require(packedMixed.Items.Count == 2, "混合通道打包应保留两条 local 记录");
                Require(packedMixed.Items[0].Image == null, "被筛掉的兄弟裁图记录不应绑定到 cropB");
                Require(packedMixed.Items[1].Image == cropB, "同通道无 ID 历史记录应正常绑定到 cropB");

                // 同通道存在共享同一 TargetId 的双帧时，TargetId 映射需因歧义拒绝一对多匹配
                var cropARot2 = cropA.DeriveTransform(matA, cropA.TransformState.DeriveChild(new double[] { 0, -1, 19, 1, 0, 0 }, 20, 20));
                rel.RegisterImage(cropARot2);
                var ambigMatcher = new ChannelMatcher(new[] { cropARot, cropARot2 }, rel);
                Require(ambigMatcher.MatchIdPos(entryFromA) == -1, "同通道双帧共享 TargetId 时不应歧义命中");
                Require(!ambigMatcher.HasAnyIdMatch(new JArray(entryFromA)), "双帧共享 TargetId 时 HasAnyIdMatch 应为 false");
            }
            Console.WriteLine("PASS ChannelMatcher 优先级、兄弟裁图隔离与独占开关");
        }

        private static void TestFlowItemPackUnpackAndBaseModuleProcessItems()
        {
            using (var mat = new Mat(40, 40, MatType.CV_8UC3, Scalar.Black))
            {
                var ctx = new ExecutionContext();
                var img0 = new ModuleImage(mat, mat, new TransformationState(40, 40), originalIndex: 0);
                var img1 = new ModuleImage(mat, mat, new TransformationState(40, 40), originalIndex: 1);
                var results = new JArray
                {
                    FlowIndex.MakeLocalResult(img1, new JArray(MakeDet("cat1", 0.9)), index: 0),
                    new JObject { ["type"] = "custom_passthrough", ["tag"] = "keep" }
                };

                var mod = new EchoItemsModule(10, ctx);
                var io = mod.Process(new List<ModuleImage> { img0, img1 }, results);
                Require(io.ImageList.Count == 1 && io.ImageList[0].ImageId == img1.ImageId,
                    "ProcessItems 应只输出保留的 FlowItem 对应图像");
                Require(io.ResultList.Count == 2, "ProcessItems 应保留 local 结果与非 local 透传结果");
                var localOut = (JObject)io.ResultList[0];
                Require(localOut.Value<int>("index") == 0, "UnpackFlowItems 应自动重排 index");
                Require(localOut.Value<long>("image_id") == img1.ImageId, "UnpackFlowItems 应保留 image_id");
                Require(localOut.Value<int>("origin_index") == 1, "UnpackFlowItems 不应改写 origin_index");
                Require(io.ResultList[1].Value<string>("tag") == "keep", "非 local 结果应透传");
            }
            Console.WriteLine("PASS FlowItem 打包解包与 BaseModule.ProcessItems");
        }

        private static void TestFlowResultLookupCrossBranchAndBidirectionalTransform()
        {
            using (var rootMat = new Mat(100, 100, MatType.CV_8UC3, Scalar.Black))
            using (var cropMat = new Mat(30, 30, MatType.CV_8UC3, Scalar.All(10)))
            {
                var rel = new FlowRelations();
                var rootState = new TransformationState(100, 100);
                var root = new ModuleImage(rootMat, rootMat, rootState, 0);
                var cropA = root.DeriveCrop(cropMat, rootState.DeriveChild(new double[] { 1, 0, -5, 0, 1, -5 }, 30, 30));
                var cropB = root.DeriveCrop(cropMat, rootState.DeriveChild(new double[] { 1, 0, -40, 0, 1, -5 }, 30, 30));
                var cropARot = cropA.DeriveTransform(cropMat, cropA.TransformState.DeriveChild(new double[] { 0, 1, 0, -1, 0, 29 }, 30, 30));
                rel.RegisterImages(new[] { root, cropA, cropB, cropARot });

                // 1) 正向变换匹配：原裁图结果 -> 旋转后裁图查询
                var resFromA = new JArray(FlowIndex.MakeLocalResult(cropA, new JArray(MakeDet("OK_A", 0.95)), index: 0));
                var lookupA = new FlowResultLookup(resFromA, new[] { cropA }, rel, allowParent: true);
                Require(lookupA.Top1Label(cropARot) == "OK_A", "双向变换匹配失败（原图结果 -> 变换图查询）");
                Require(lookupA.Top1Label(cropB, targetIndex: 0) == null, "兄弟裁图隔离失败（cropA 结果泄露给 cropB）");

                // 2) 反向变换匹配：旋转后裁图结果 -> 原裁图查询
                var resFromARot = new JArray(FlowIndex.MakeLocalResult(cropARot, new JArray(MakeDet("ROT_A", 0.92)), index: 0));
                var lookupARot = new FlowResultLookup(resFromARot, new[] { cropARot }, rel, allowParent: true);
                Require(lookupARot.Top1Label(cropA) == "ROT_A", "双向变换匹配失败（变换图结果 -> 原图查询）");
                Require(lookupARot.Top1Label(cropB, targetIndex: 0) == null, "反向变换下兄弟裁图不应串图");

                // 3) 祖先父图广播：整图分类结果 -> 子裁图与旋转子裁图查询
                var resFromRoot = new JArray(FlowIndex.MakeLocalResult(root, new JArray(MakeDet("BOARD_A", 0.99)), index: 0));
                var lookupRoot = new FlowResultLookup(resFromRoot, new[] { root }, rel, allowParent: true);
                Require(lookupRoot.Top1Label(cropA) == "BOARD_A", "子裁图应继承父图结果");
                Require(lookupRoot.Top1Label(cropARot) == "BOARD_A", "子裁图变换后仍应继承祖先父图结果");
                var lookupRootNoParent = new FlowResultLookup(resFromRoot, new[] { root }, rel, allowParent: false);
                Require(lookupRootNoParent.Top1Label(cropA) == null, "allowParent=false 时不应匹配祖先父图");
            }
            Console.WriteLine("PASS FlowResultLookup 跨分支、双向变换、祖先继承与兄弟隔离");
        }

        private static void TestFlowResultLookupLegacyFallbackWithoutImageId()
        {
            using (var mat = new Mat(64, 64, MatType.CV_8UC3, Scalar.Black))
            {
                var st0 = new TransformationState(64, 64).DeriveChild(new double[] { 1, 0, -4, 0, 1, -4 }, 32, 32);
                var st1 = new TransformationState(64, 64).DeriveChild(new double[] { 1, 0, -20, 0, 1, -4 }, 32, 32);
                var legacyResults = new JArray
                {
                    new JObject
                    {
                        ["type"] = "local",
                        ["index"] = 0,
                        ["origin_index"] = 0,
                        ["transform"] = JObject.FromObject(st0.ToDict()),
                        ["sample_results"] = new JArray(MakeDet("LEGACY_0", 0.9))
                    },
                    new JObject
                    {
                        ["type"] = "local",
                        ["index"] = 1,
                        ["origin_index"] = 0,
                        ["transform"] = JObject.FromObject(st1.ToDict()),
                        ["sample_results"] = new JArray(MakeDet("LEGACY_1", 0.9))
                    }
                };

                var lookup = new FlowResultLookup(legacyResults);
                Require(!lookup.HasExplicitImageIds, "无 image_id 的历史结果不应标记 HasExplicitImageIds");

                var query1 = new JObject
                {
                    ["type"] = "local",
                    ["index"] = 0,
                    ["origin_index"] = 0,
                    ["transform"] = JObject.FromObject(st1.ToDict())
                };
                Require(lookup.Top1Label(query1) == "LEGACY_1", "无 ID 历史回退应按 (origin_index, transform) 精确匹配");
            }
            Console.WriteLine("PASS FlowResultLookup 无 image_id 惰性历史回退");
        }

        private static void TestGraphExecutorAutoStamping()
        {
            using (var mat = new Mat(32, 32, MatType.CV_8UC3, Scalar.Black))
            {
                // 触发静态构造注册 test/legacy_no_id
                _ = new LegacyNoIdModule(0);

                var nodes = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object>
                    {
                        ["id"] = 1,
                        ["order"] = 1,
                        ["type"] = "input/image",
                        ["inputs"] = new List<object>(),
                        ["outputs"] = new List<object>
                        {
                            new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["links"] = new List<object> { 10 } },
                            new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["links"] = new List<object> { 11 } }
                        }
                    },
                    new Dictionary<string, object>
                    {
                        ["id"] = 2,
                        ["order"] = 2,
                        ["type"] = "test/legacy_no_id",
                        ["inputs"] = new List<object>
                        {
                            new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan", ["link"] = 10 },
                            new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan", ["link"] = 11 }
                        },
                        ["outputs"] = new List<object>
                        {
                            new Dictionary<string, object> { ["name"] = "image", ["type"] = "image_chan" },
                            new Dictionary<string, object> { ["name"] = "results", ["type"] = "result_chan" }
                        }
                    }
                };
                var ctx = new ExecutionContext();
                ctx.Set("frontend_image_mats", new List<Mat> { mat });
                var executor = new GraphExecutor(nodes, ctx);
                var outputs = executor.Run();
                var nodeOut = outputs[2];
                var outImages = (List<ModuleImage>)nodeOut["image_list"];
                var outResults = (JArray)nodeOut["result_list"];
                Require(outImages.Count == 1 && outResults.Count == 1, "执行器应输出 1 帧图像与 1 条结果");
                var entry = (JObject)outResults[0];
                Require(entry.Value<long>("image_id") == outImages[0].ImageId && outImages[0].ImageId > 0,
                    "执行器出口应为无 image_id 的旧模块结果补齐 image_id");
                Require(entry.Value<int>("origin_index") == 0, "执行器不应篡改 origin_index");
            }
            Console.WriteLine("PASS GraphExecutor 出口自动登记与缺失 image_id 补齐");
        }

        private static void TestMergeResultsPreservesOriginIndex()
        {
            using (var matA = new Mat(40, 40, MatType.CV_8UC3, Scalar.All(10)))
            using (var matB = new Mat(40, 40, MatType.CV_8UC3, Scalar.All(20)))
            {
                var ctx = new ExecutionContext();
                var imgA = new ModuleImage(matA, matA, new TransformationState(40, 40), originalIndex: 0);
                var imgB = new ModuleImage(matB, matB, new TransformationState(40, 40), originalIndex: 0);

                var merge = new MergeResults(100, context: ctx);
                merge.ExtraInputsIn.Add(new ModuleChannel(
                    new List<ModuleImage> { imgB },
                    new JArray(FlowIndex.MakeLocalResult(imgB, new JArray(MakeDet("B", 0.9)), index: 0))));
                var merged = merge.Process(
                    new List<ModuleImage> { imgA },
                    new JArray(FlowIndex.MakeLocalResult(imgA, new JArray(MakeDet("A", 0.9)), index: 0)));

                Require(merged.ImageList.Count == 2, "不同 ImageId 图像合并后应保留 2 帧");
                Require(merged.ImageList[0].ImageId == imgA.ImageId && merged.ImageList[1].ImageId == imgB.ImageId,
                    "MergeResults 应按原 ImageId 保留图像对象");
                Require(merged.ImageList[0].OriginalIndex == 0 && merged.ImageList[1].OriginalIndex == 0,
                    "MergeResults 必须保持 OriginalIndex 只读不变");
                Require(merged.ResultList[0].Value<int>("index") == 0 && merged.ResultList[1].Value<int>("index") == 1,
                    "MergeResults 应更新结果 index 指向合并后槽位");
                Require(merged.ResultList[0].Value<int>("origin_index") == 0 && merged.ResultList[1].Value<int>("origin_index") == 0,
                    "MergeResults 必须保持 origin_index 不被改写");
                Require(merged.ResultList[0].Value<long>("image_id") == imgA.ImageId &&
                        merged.ResultList[1].Value<long>("image_id") == imgB.ImageId,
                    "MergeResults 应保留各自 image_id");
            }
            Console.WriteLine("PASS MergeResults 按 ImageId 去重且不改写 OriginalIndex/origin_index");
        }

        private static void TestFilterReorderAndCrossBranchModules()
        {
            using (var rootMat = new Mat(100, 100, MatType.CV_8UC3, Scalar.Black))
            using (var cropMat = new Mat(30, 30, MatType.CV_8UC3, Scalar.All(30)))
            {
                var ctx = new ExecutionContext();
                var rel = FlowIndex.GetFlowRelations(ctx);
                var rootState = new TransformationState(100, 100);
                var root = new ModuleImage(rootMat, rootMat, rootState, 0);
                var crop0 = root.DeriveCrop(cropMat, rootState.DeriveChild(new double[] { 1, 0, -5, 0, 1, -5 }, 30, 30), uniqueId: "u0");
                var crop1 = root.DeriveCrop(cropMat, rootState.DeriveChild(new double[] { 1, 0, -45, 0, 1, -5 }, 30, 30), uniqueId: "u1");
                var crop1Rot = crop1.DeriveTransform(cropMat, crop1.TransformState.DeriveChild(new double[] { 0, 1, 0, -1, 0, 29 }, 30, 30));
                rel.RegisterImages(new[] { root, crop0, crop1, crop1Rot });

                // ResultFilter 筛选掉 crop0，只留 crop1（index 重排为 0）
                var filter = new ResultFilter(201, properties: new Dictionary<string, object>
                {
                    ["categories"] = new List<object> { "KEEP" }
                }, context: ctx);
                var detResults = new JArray
                {
                    FlowIndex.MakeLocalResult(crop0, new JArray(MakeDet("DROP", 0.9)), index: 0),
                    FlowIndex.MakeLocalResult(crop1, new JArray(MakeDet("KEEP", 0.9)), index: 1)
                };
                var filtered = filter.Process(new List<ModuleImage> { crop0, crop1 }, detResults);
                Require(filtered.ImageList.Count == 1 && filtered.ImageList[0].ImageId == crop1.ImageId,
                    "ResultFilter 主路应仅保留 crop1");
                Require(filtered.ResultList[0].Value<int>("index") == 0 && filtered.ResultList[0].Value<long>("image_id") == crop1.ImageId,
                    "ResultFilter 重排后应保持 crop1 的 image_id");

                // ResultCategoryOverride：分类支路基于 crop1Rot（顺序与筛选前不同），精确覆盖 filtered（crop1）
                var clsResults = new JArray
                {
                    FlowIndex.MakeLocalResult(crop0, new JArray(MakeDet("CLS_ZERO", 0.99)), index: 0),
                    FlowIndex.MakeLocalResult(crop1Rot, new JArray(MakeDet("CLS_ONE", 0.98)), index: 1)
                };
                var overrideMod = new ResultCategoryOverride(202, context: ctx);
                overrideMod.ExtraInputsIn.Add(new ModuleChannel(new List<ModuleImage> { crop0, crop1Rot }, clsResults));
                var overridden = overrideMod.Process(filtered.ImageList, filtered.ResultList);
                var overriddenCat = overridden.ResultList[0]["sample_results"][0].Value<string>("category_name");
                Require(overriddenCat == "CLS_ONE", "ResultCategoryOverride 跨分支筛选重排+变换后应匹配 CLS_ONE，实际: " + overriddenCat);

                // ResultLabelMerge：分支 A 含两张裁图，分支 B 仅含筛选后的 crop1（数量不同仍能按关系校验并精确合并）
                var labelMerge = new ResultLabelMerge(203, properties: new Dictionary<string, object>
                {
                    ["fixed_text"] = "_"
                }, context: ctx);
                labelMerge.ExtraInputsIn.Add(new ModuleChannel(filtered.ImageList, filtered.ResultList));
                var labelMerged = labelMerge.Process(new List<ModuleImage> { crop0, crop1Rot }, clsResults);
                var mergedCat = labelMerged.ResultList[0]["sample_results"][0].Value<string>("category_name");
                Require(mergedCat == "CLS_ONE_KEEP", "ResultLabelMerge 跨分支筛选子集应拼出 CLS_ONE_KEEP，实际: " + mergedCat);

                // CrossModelLabelMerge：分支 1 含 crop1，分支 2 仅含 crop0（兄弟裁图隔离，不应误拼）
                var crossMerge = new CrossModelLabelMerge(204, properties: new Dictionary<string, object>
                {
                    ["fixed_text"] = "-"
                }, context: ctx);
                crossMerge.ExtraInputsIn.Add(new ModuleChannel(
                    new List<ModuleImage> { crop0 },
                    new JArray(FlowIndex.MakeLocalResult(crop0, new JArray(MakeDet("SIBLING_A", 0.9)), index: 0))));
                var crossOut = crossMerge.Process(filtered.ImageList, filtered.ResultList);
                var crossCat = crossOut.ResultList[0]["sample_results"][0].Value<string>("category_name");
                Require(crossCat == "KEEP", "CrossModelLabelMerge 不应把兄弟裁图标签拼到当前裁图，实际: " + crossCat);

                // ImageRotateByClassification：分类支路顺序与主路相反，按 image_id 精确驱动旋转并更新 image_id
                var rotMod = new ImageRotateByClassification(205, properties: new Dictionary<string, object>
                {
                    ["rotate90_labels"] = new List<object> { "R90" }
                }, context: ctx);
                rotMod.ExtraInputsIn.Add(new ModuleChannel(
                    new List<ModuleImage> { crop1, crop0 },
                    new JArray
                    {
                        FlowIndex.MakeLocalResult(crop1, new JArray(MakeDet("R90", 0.99)), index: 0),
                        FlowIndex.MakeLocalResult(crop0, new JArray(MakeDet("R0", 0.99)), index: 1)
                    }));
                var rotOut = rotMod.Process(new List<ModuleImage> { crop0, crop1 }, detResults);
                Require(rotOut.ImageList.Count == 2, "ImageRotateByClassification 应输出 2 张图");
                Require(rotOut.ImageList[0].ImageId == crop0.ImageId, "0 度图应保持原 ImageId");
                Require(rotOut.ImageList[1].ImageId != crop1.ImageId && rotOut.ImageList[1].TargetId == crop1.TargetId,
                    "90 度旋转图应分配新 ImageId 且共享 TargetId");
                Require(rotOut.ResultList[1].Value<long>("image_id") == rotOut.ImageList[1].ImageId,
                    "旋转后的检测结果应更新 image_id 为新图像");
            }
            Console.WriteLine("PASS 筛选重排、跨分支覆盖/标签合并/分类旋转端到端");
        }

        private static void TestSlidingMergeAndReturnJsonIsolation()
        {
            using (var rootMat = new Mat(100, 100, MatType.CV_8UC3, Scalar.Black))
            using (var winMat = new Mat(50, 50, MatType.CV_8UC3, Scalar.All(15)))
            {
                var ctx = new ExecutionContext();
                var rel = FlowIndex.GetFlowRelations(ctx);
                var rootState = new TransformationState(100, 100);
                var root = new ModuleImage(rootMat, rootMat, rootState, 0);

                var win0 = root.DeriveCrop(winMat, rootState.DeriveChild(new double[] { 1, 0, 0, 0, 1, 0 }, 50, 50),
                    slidingMeta: new JObject { ["slice_index"] = new JArray(0, 0), ["grid_x"] = 0, ["grid_y"] = 0 });
                var win1 = root.DeriveCrop(winMat, rootState.DeriveChild(new double[] { 1, 0, -50, 0, 1, 0 }, 50, 50),
                    slidingMeta: new JObject { ["slice_index"] = new JArray(0, 1), ["grid_x"] = 1, ["grid_y"] = 0 });
                rel.RegisterImages(new[] { root, win0, win1 });

                // SlidingMergeResults 合并后重建原图，TargetId 应指回 root.TargetId
                var mergeMod = new SlidingMergeResults(301, context: ctx);
                var winRes = new JArray
                {
                    FlowIndex.MakeLocalResult(win0, new JArray(MakeDet("DEFECT", 0.9, 10, 10, 10, 10)), index: 0),
                    FlowIndex.MakeLocalResult(win1, new JArray(MakeDet("DEFECT", 0.85, 5, 10, 10, 10)), index: 1)
                };
                var merged = mergeMod.Process(new List<ModuleImage> { win0, win1 }, winRes);
                Require(merged.ImageList.Count == 1, "SlidingMergeResults 应合并为 1 张原图");
                Require(merged.ImageList[0].TargetId == root.TargetId, "SlidingMergeResults 重建原图应继承父图 TargetId");
                Require(merged.ResultList[0].Value<long>("image_id") == merged.ImageList[0].ImageId,
                    "SlidingMergeResults 输出结果应携带合并原图 image_id");

                // ReturnJson：筛选后通道仅有 win1，结果列表仅有 win0（index=0），必须严格隔离不串图
                var retJson = new ReturnJson(302, context: ctx);
                var filteredRes = new JArray(FlowIndex.MakeLocalResult(win0, new JArray(MakeDet("LEAK", 0.9, 10, 10, 10, 10)), index: 0));
                retJson.Process(new List<ModuleImage> { win1 }, filteredRes);
                var frontendJson = ctx.Get<Dictionary<string, object>>("frontend_json", null);
                var last = (Dictionary<string, object>)frontendJson["last"];
                var byImage = (List<Dictionary<string, object>>)last["by_image"];
                Require(byImage.Count == 1, "ReturnJson 应输出 1 张图");
                var outDets = (List<Dictionary<string, object>>)byImage[0]["results"];
                Require(outDets.Count == 0, "ReturnJson 不应把被筛掉的兄弟裁图结果绑定到 win1");
            }
            Console.WriteLine("PASS SlidingMergeResults TargetId 衔接与 ReturnJson 兄弟隔离");
        }
    }
}
