using System;
using System.Collections.Generic;
using System.Linq;
using DlcvModules;
using dlcv_infer_csharp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class FlowOverheadSelfTest
    {
        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static JObject Entry(JArray samples, int index = 0) => new JObject
        {
            ["type"] = "local", ["index"] = index, ["origin_index"] = 0,
            ["sample_results"] = samples, ["custom"] = new JObject { ["v"] = 7 }
        };

        private static JObject Det(double x, double y, double w, double h, double score = 1) => new JObject
        {
            ["category_id"] = 1, ["category_name"] = "a", ["score"] = score,
            ["bbox"] = new JArray(x, y, w, h), ["with_bbox"] = true
        };

        private static List<ModuleImage> Images(Mat mat, int count = 1)
        {
            var images = new List<ModuleImage>();
            for (int i = 0; i < count; i++)
                images.Add(new ModuleImage(mat, mat, new TransformationState(mat.Width, mat.Height), i));
            return images;
        }

        private static void Grid(Mat mat)
        {
            var random = new Random(52);
            var samples = new JArray();
            var expected = new JArray();
            var prior = new List<Rect>();
            for (int i = 0; i < 900; i++)
            {
                var b = i < 2 ? new Rect(-50000, -50000, 100000, 100000) :
                    new Rect(random.Next(-800, 800), random.Next(-700, 700), random.Next(1, 300), random.Next(1, 300));
                if (i == 2) b.Width = 0;
                var det = Det(b.X, b.Y, b.Width, b.Height, 1 - i / 1000.0);
                samples.Add(det);
                bool duplicate = false;
                foreach (var p in prior)
                {
                    double inter = (double)Math.Max(0, Math.Min(b.Right, p.Right) - Math.Max(b.X, p.X))
                        * Math.Max(0, Math.Min(b.Bottom, p.Bottom) - Math.Max(b.Y, p.Y));
                    if (inter / ((double)b.Width * b.Height + (double)p.Width * p.Height - inter) > 0.2)
                    { duplicate = true; break; }
                }
                if (!duplicate) { prior.Add(b); expected.Add(det); }
            }
            var op = new BBoxIoUDedup(1, properties: new Dictionary<string, object> { ["keep_strategy"] = "high_confidence" });
            var input = new JArray(Entry(samples));
            var before = input.DeepClone();
            var images = Images(mat, 2);
            var result = op.Process(images, input).ResultList;
            Check(JToken.DeepEquals(result[0]["sample_results"], expected) && JToken.DeepEquals(input, before), "grid");
            op.Context.OwnsResults = true;
            Check(JToken.DeepEquals(op.Process(images, input).ResultList, result), "owned grid");
            Check(ReferenceEquals(op.Process(images, input).ResultList, input), "grid reuse");
            var first = Entry(new JArray(Det(7, 9, 10, 11)));
            var second = (JObject)first.DeepClone();
            second["origin_index"] = 1;
            var repeated = new JArray(first, second);
            op.Context.OwnsResults = false;
            Check(!op.Process(images, repeated).ResultList[1]["sample_results"].HasValues, "fingerprint reuse");
            using (var other = new Mat(mat.Size(), mat.Type(), Scalar.Black))
            {
                images[1] = Images(other)[0];
                Check(JToken.DeepEquals(op.Process(images, repeated).ResultList, repeated), "distinct original");
            }
        }

        private static void Branches(Mat mat)
        {
            var images = Images(mat);
            var props = new Dictionary<string, object>
            {
                ["mapping"] = new JObject { ["a"] = "new" }, ["categories"] = new JArray("a", "b"),
                ["body_category"] = "a"
            };
            var samples = new JArray(Det(65, 70, 60, 20), Det(120, 80, 20, 20));
            samples[1]["category_name"] = "b";
            var input = new JArray(Entry(samples));
            var original = input.DeepClone();
            var packed = FlowIndex.PackFlowItems(images, input);
            var only = packed.Items[0].WithResults(new[] { samples[1] }).ToLocalEntry(0);
            Check(only["sample_results"].Count() == 1 && (int)only["custom"]["v"] == 7, "entry metadata");
            foreach (var module in new BaseModule[] { new PadPostProcess(1, properties: props), new MergeResults(2),
                new TextReplacement(3, properties: props), new ResultFilter(4, properties: new Dictionary<string, object> { ["categories"] = new JArray("a") }),
                new MultiCategoryFilter(5, properties: props) })
            {
                var shared = module.Process(images, input).ResultList;
                var extra = new JArray(module.ExtraOutputs.Select(p => p.ResultList.DeepClone()));
                var ownedInput = (JArray)input.DeepClone();
                var det = ownedInput[0]["sample_results"][0];
                module.Context.OwnsResults = true;
                var owned = module.Process(images, ownedInput).ResultList;
                Check(JToken.DeepEquals(owned, shared) && JToken.DeepEquals(original, input)
                    && JToken.DeepEquals(extra, new JArray(module.ExtraOutputs.Select(p => p.ResultList.DeepClone()))),
                    module.GetType().Name);
                Check(ReferenceEquals(owned[0]["sample_results"][0], det), "transfer " + module.GetType().Name);
                owned[0]["sample_results"][0]["score"] = 0;
                Check(JToken.DeepEquals(original, input), "sibling");
            }
        }

        private static void Crops(Mat mat)
        {
            var rand = new Random(456);
            var samples = new JArray();
            for (int i = 0; i < 140; i++)
            {
                var det = Det(rand.NextDouble() * (mat.Width + 60) - 30,
                    rand.NextDouble() * (mat.Height + 60) - 30, 57.25, 43.75);
                det["angle"] = i == 0 ? 0 : rand.NextDouble() * 6.28 - 3.14;
                det["with_angle"] = true;
                samples.Add(det);
            }
            var output = new ImageGeneration(1).Process(Images(mat), new JArray(Entry(samples)));
            Check(output.ImageList.Count == samples.Count, "crop count");
            for (int i = 0; i < samples.Count; i++)
            {
                double x = (double)samples[i]["bbox"][0], y = (double)samples[i]["bbox"][1];
                using (var transform = Cv2.GetRotationMatrix2D(new Point2f((float)x, (float)y),
                    (float)((double)samples[i]["angle"] * 180 / Math.PI), 1))
                using (var expected = new Mat())
                using (var actual = output.ImageList[i].ImageObject)
                {
                    transform.Set(0, 2, transform.At<double>(0, 2) + 57.25 / 2 - x);
                    transform.Set(1, 2, transform.At<double>(1, 2) + 43.75 / 2 - y);
                    Cv2.WarpAffine(mat, expected, transform, new Size(57, 43));
                    Check(Cv2.Norm(actual, expected, NormTypes.INF) == 0, "warp pixels " + i);
                }
            }
        }

        private static JArray ReferenceBox(Mat mask)
        {
            using (var labels = new Mat())
            using (var stats = new Mat())
            using (var centers = new Mat())
            using (var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2, 2)))
            using (var largest = new Mat())
            {
                int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers,
                    PixelConnectivity.Connectivity8, MatType.CV_32S);
                int best = Enumerable.Range(1, count - 1).OrderByDescending(k => stats.At<int>(k, 4)).First();
                Cv2.Compare(labels, Scalar.All(best), largest, CmpType.EQ);
                if (stats.At<int>(best, 4) > 100) Cv2.Erode(largest, largest, kernel);
                Check(MaskRleUtils.TryComputeMinAreaRect(largest, out var rect), "stats baseline");
                float w = rect.Size.Width, h = rect.Size.Height, angle = rect.Angle;
                if (w < h) { float tmp = w; w = h; h = tmp; angle += 90; }
                double rad = (angle * Math.PI / 180 + Math.PI / 2) % Math.PI - Math.PI / 2;
                return new JArray(rect.Center.X + 10, rect.Center.Y + 12, w, h, rad);
            }
        }

        private static void Masks(Mat image)
        {
            var native = new List<Mat>();
            using (var store = new FlowMaskStore())
            {
                var ctx = new ExecutionContext { Masks = store };
                var samples = new JArray();
                var encoded = new JArray();
                var expected = new JArray();
                for (int i = 0; i < 20; ++i)
                {
                    var mask = new Mat(80, 80, MatType.CV_8UC1, Scalar.Black);
                    native.Add(mask);
                    var white = Scalar.All(i % 2 == 0 ? 1 : 255);
                    Cv2.Rectangle(mask, new Rect(2, 3, 51, 45), white, -1);
                    if (i % 4 == 1) Cv2.Rectangle(mask, new Rect(62, 10, 15, 30), white, -1);
                    if (i % 4 >= 2) Cv2.Rectangle(mask, new Rect(4, 6, 45, 37), Scalar.Black, -1);
                    if (i % 4 == 3) Cv2.Rectangle(mask, new Rect(8, 10, 36, 27), white, -1);
                    var obj = new Utils.CSharpObjectResult(i, "a", 1, 0, new List<double> {10, 12, 80, 80}, true, mask, true);
                    var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> {obj});
                    encoded.Add(DetModel.ConvertToLocalSamples(sample)[0]);
                    var det = (JObject)DetModel.ConvertToLocalSamplesInternal(sample, true, store)[0];
                    Check(sample.Results[0].Mask == null && ReferenceEquals(store.Read(det), mask) && det["mask_rle"] == null, "store");
                    samples.Add(det);
                    expected.Add(ReferenceBox(mask));
                }
                var original = new JArray(Entry(samples));
                var legacy = new JArray(Entry(encoded));
                var copy = (JArray)original.DeepClone();
                store.Materialize(copy);
                Check(JToken.DeepEquals(copy, legacy), "materialize");
                var images = Images(image);
                var boxes = new MaskToRBox(1, context: ctx).Process(images, original).ResultList;
                Check(JToken.DeepEquals(boxes, new MaskToRBox(1).Process(images, legacy).ResultList), "mask fallback");
                Check(!boxes.ToString().Contains("_mask_id") && boxes[0]["sample_results"].Count() == expected.Count, "mask count");
                for (int i = 0; i < expected.Count; ++i)
                    Check(expected[i].ToString() == boxes[0]["sample_results"][i]["bbox"].ToString(), "stats " + i);
                foreach (bool include in new[] { true, false })
                {
                    ctx.Set("infer_params", new JObject { ["with_mask"] = include });
                    new ReturnJson(1, context: ctx).Process(images, (JArray)original.DeepClone());
                    var payload = JObject.FromObject(ctx.Get<Dictionary<string, object>>("frontend_json"));
                    Check(!payload.ToString().Contains("_mask_id") && payload.ToString().Contains("mask_rle") == include, "output");
                }
                var props = new Dictionary<string, object> { ["merge_mode"] = "min_area_rect" };
                var sliding = new SlidingMergeResults(1, properties: props, context: ctx);
                var parallel = sliding.Process(images, original).ResultList;
                var serial = new JArray();
                foreach (var det in encoded)
                {
                    var one = sliding.Process(images, new JArray(Entry(new JArray(det)))).ResultList;
                    serial.Add(one[0]["sample_results"][0]);
                }
                Check(JToken.DeepEquals(parallel[0]["sample_results"], serial) && !parallel.ToString().Contains("_mask_id"), "serial");
                images.Add(Images(image)[0]);
                for (int i = 0; i < 2; i++) images[i].SlidingMeta = new JObject { ["grid_x"] = i, ["grid_y"] = 0 };
                foreach (var pair in new[] { original, legacy })
                {
                    foreach (var item in pair[0]["sample_results"]) item["bbox"][2] = 65;
                    var entry = (JObject)pair[0].DeepClone();
                    entry["index"] = 1;
                    pair.Add(entry);
                    for (int i = 0; i < 2; i++) pair[i]["image_id"] = images[i].ImageId;
                }
                var merged = sliding.Process(images, original).ResultList;
                Check(merged[0]["sample_results"].Count() == 20 &&
                    JToken.DeepEquals(merged[0]["sample_results"], sliding.Process(images, legacy).ResultList[0]["sample_results"]), "overlap");
                var union = new SlidingMergeResults(2, context: ctx).Process(images, original).ResultList;
                var standard = new SlidingMergeResults(2).Process(images, legacy).ResultList;
                store.Materialize(union);
                Check(JToken.DeepEquals(union[0]["sample_results"], standard[0]["sample_results"]), "mask union");
            }
            Check(native.All(mask => mask.IsDisposed), "dispose");
        }

        private sealed class Source : BaseModule
        {
            internal Mat Mask;
            internal bool Fail;
            internal Source() : base(0) { }
            public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
            {
                var det = Det(0, 0, 8, 8);
                if (Context.Masks != null)
                {
                    Mask = new Mat(8, 8, MatType.CV_8UC1, Scalar.White);
                    det["_mask_id"] = Context.Masks.Add(Mask);
                }
                if (Fail) throw new ApplicationException();
                return new ModuleIO(new List<ModuleImage>(), new JArray(Entry(new JArray(det))));
            }
        }

        private static void Graph()
        {
            var outputs = new NodeExecOutput { Main = new ModuleChannel(new List<ModuleImage>(), new JArray()) };
            outputs.Extra.Add(new ModuleChannel(new List<ModuleImage>(), outputs.Main.ResultList));
            outputs.Extra.Add(new ModuleChannel(new List<ModuleImage>(), new JArray()));
            Check(outputs.SharesResults(0) && outputs.SharesResults(1) && !outputs.SharesResults(2), "channel alias");
            var nodes = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> { ["id"] = 0, ["type"] = "source",
                    ["outputs"] = JArray.Parse("[{type:'result_chan',links:[10,11]}]") }
            };
            for (int i = 0; i < 2; i++)
                nodes.Add(new Dictionary<string, object> { ["id"] = i+1,
                    ["type"] = i == 0 ? "post_process/text_replacement" : "features/contour_smooth",
                    ["inputs"] = new JArray(new JObject { ["type"] = "result_chan", ["link"] = 10+i }),
                    ["properties"] = new JObject { ["mapping"] = new JObject { ["a"] = "b" } } });
            var plan = GraphExecutor.Compile(nodes);
            var session = new GraphExecutionSession(plan);
            var source = new Source();
            session.Modules[0] = source;
            session.Modules[2] = new BaseModule(2);
            var ctx = new ExecutionContext();
            GraphExecutor.RunCompiled(plan, session, ctx, false);
            Check(plan.Nodes[1].ChannelInputs[0].SrcOutPairConsumerCount == 2, "consumer count");
            var first = session.NodeOutputs[1].Main.ResultList[0]["sample_results"][0];
            var sibling = session.NodeOutputs[2].Main.ResultList[0]["sample_results"][0];
            Check((string)first["category_name"] == "b" && (string)sibling["category_name"] == "a"
                && sibling["mask_rle"] != null && sibling["_mask_id"] == null, "graph sibling");
            Check(source.Mask.IsDisposed && ctx.Masks == null, "graph dispose");
            var pub = GraphExecutor.RunCompiled(plan, session, ctx, true);
            Check(!JObject.FromObject(pub[0]).ToString().Contains("_mask_id") &&
                (string)((JArray)pub[0]["result_list"])[0]["sample_results"][0]["category_name"] == "a", "public output");
            source.Fail = true;
            try { GraphExecutor.RunCompiled(plan, session, ctx, false); throw new Exception("missing exception"); }
            catch (ApplicationException) { Check(source.Mask.IsDisposed && ctx.Masks == null, "exception cleanup"); }
        }

        private static void Results()
        {
            var node = new DetModel(1);
            var parameters = new JObject { ["batch_size"] = 3 };
            Check(node.ApplyMaskPolicy(parameters, false, true).Value<bool?>("with_mask") == false
                && node.ApplyMaskPolicy(parameters, true, true)["with_mask"] == null
                && node.ApplyMaskPolicy(parameters, false, false)["with_mask"] == null, "native policy");
            node.Context.Set("infer_params", new JObject { ["with_mask"] = true });
            Check(node.ApplyMaskPolicy(parameters, false, true)["with_mask"] == null
                && parameters.Count == 1, "override");
            var det = Det(1, 2.125, 4, 8);
            var raw = new JObject { ["sample_results"] = new JArray(new JObject { ["results"] = new JArray(det) }) };
            using (var model = new Model())
            {
                var parsed = model.ParseToStructResultInternal(raw, true);
                var fast = model.ParseToStructResultInternal(raw, true, false);
                Check(parsed.JsonText == raw.ToString(Formatting.Indented) && fast.JsonText == null &&
                    fast.SampleResults[0].Results[0].Bbox.SequenceEqual(det["bbox"].ToObject<List<double>>()), "parse");
                var malformed = (JObject)raw.DeepClone();
                var box = (JArray)malformed["sample_results"][0]["results"][0]["bbox"];
                box[1] = new JObject();
                Type error = null;
                try { box.ToObject<List<double>>(); } catch (Exception ex) { error = ex.GetType(); }
                try { model.ParseToStructResultInternal(malformed, true, false); throw new Exception("missing bbox error"); }
                catch (Exception ex) { Check(error == ex.GetType(), "bbox error"); }
                parsed.SampleResults[0].Results[0].Mask?.Dispose();
                fast.SampleResults[0].Results[0].Mask?.Dispose();
            }
            var ctx = new ExecutionContext();
            var byImage = new List<Dictionary<string, object>>();
            var payload = new Dictionary<string, object> { ["by_image"] = byImage };
            ctx.Set("frontend_json_by_node", new Dictionary<string, object> { ["1"] = payload });
            byImage.Add(new Dictionary<string, object> { ["results"] = new JArray(det, det), ["origin_index"] = 0 });
            for (int i = 0; i < 2; ++i)
            {
                var lists = new List<JArray> { new JArray() };
                FlowGraphModel.AggregateFrontendResults(ctx, lists, null);
                Check(lists[0].Count == 1+i && JToken.DeepEquals(lists[0][0], det), "aggregation");
                byImage.Add(new Dictionary<string, object> { ["results"] = new JArray(det, Det(1, 2.25, 4, 8)), ["origin_index"] = 1 });
            }
            using (var graph = new FlowGraphModel())
            {
                var root = new JObject { ["result_list"] = new JArray(det) };
                var converted = graph.ConvertFlowResultsToCSharp((JArray)root["result_list"], false, root);
                var field = typeof(Utils.CSharpResult).GetField("_deferred",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                var lazy = (Lazy<string>)field.GetValue(converted);
                Check(!lazy.IsValueCreated && converted.JsonText == root.ToString(Formatting.None) && lazy.IsValueCreated, "lazy");
                converted.JsonText = "override";
                Check(converted.JsonText == "override", "setter");
                converted.SampleResults[0].Results[0].Mask?.Dispose();
            }
        }

        internal static int Run()
        {
            using (var mat = new Mat(317, 509, MatType.CV_8UC3))
            {
                Cv2.Randu(mat, Scalar.All(0), Scalar.All(255));
                Grid(mat);
                Branches(mat);
                Crops(mat);
                Masks(mat);
            }
            Graph();
            Results();
            Console.WriteLine("flow-overhead-selftest passed");
            return 0;
        }
    }
}
