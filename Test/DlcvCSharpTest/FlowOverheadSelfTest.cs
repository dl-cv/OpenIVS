using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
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

        private static void Grid(Mat mat, int count, double threshold)
        {
            var random = new Random(52);
            var samples = new JArray();
            var expected = new JArray();
            var prior = new List<Rect>();
            for (int i = 0; i < count; i++)
            {
                var b = i < 2 ? new Rect(-50000, -50000, 100000, 100000) :
                    new Rect(random.Next(-800, 800), random.Next(-700, 700), random.Next(1, 300), random.Next(1, 300));
                if (i == 2) b.Width = 0;
                if (threshold > .9 && i > 2)
                    b = new Rect(i % 100, i % 73, 2100, 2100);
                var det = Det(b.X, b.Y, b.Width, b.Height, 1 - i / 1000.0);
                samples.Add(det);
                bool duplicate = false;
                foreach (var p in prior)
                {
                    double inter = (double)Math.Max(0, Math.Min(b.Right, p.Right) - Math.Max(b.X, p.X))
                        * Math.Max(0, Math.Min(b.Bottom, p.Bottom) - Math.Max(b.Y, p.Y));
                    if (inter / ((double)b.Width * b.Height + (double)p.Width * p.Height - inter) > threshold)
                    { duplicate = true; break; }
                }
                if (!duplicate) { prior.Add(b); expected.Add(det); }
            }
            var op = new BBoxIoUDedup(1, properties: new Dictionary<string, object> { ["keep_strategy"] = "high_confidence", ["iou_threshold"] = threshold });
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

        private static void ShiftedBatch(Mat mat)
        {
            // 过滤掉原图 0 后，槽位 0、1 分别来自原图 1、2。原图 2 的第二个分支仍要去重。
            using (var other = new Mat(mat.Size(), mat.Type(), Scalar.Black))
            {
                var state = new TransformationState(mat.Width, mat.Height);
                var a = new ModuleImage(mat, mat, state, 1);
                var b = new ModuleImage(other, other, state, 2);
                var branch = new ModuleImage(other, other, state, 2);
                var images = new List<ModuleImage> { a, b };
                var op = new BBoxIoUDedup(1);
                var first = Entry(new JArray(Det(7, 9, 10, 11)));
                var second = Entry(new JArray(Det(7, 9, 10, 11)), 1);
                first["origin_index"] = 1;
                second["origin_index"] = 2;
                var input = new JArray(first, second);
                Check(JToken.DeepEquals(op.Process(images, input).ResultList, input), "shifted origins");
                first.Remove("origin_index");
                second.Remove("origin_index");
                Check(JToken.DeepEquals(op.Process(images, input).ResultList, input), "slots only");
                first["image_id"] = a.ImageId;
                second["image_id"] = b.ImageId;
                second["index"] = 0;
                var duplicate = Entry(new JArray(Det(7, 9, 10, 11)), 2);
                duplicate["image_id"] = branch.ImageId;
                duplicate["origin_index"] = 2;
                input.Add(duplicate);
                images.Add(branch);
                var output = op.Process(images, input).ResultList;
                Check(JToken.DeepEquals(output[0], first) && JToken.DeepEquals(output[1], second) &&
                    !output[2]["sample_results"].HasValues, "image id before stale slot and same original across branches");
                second["index"] = 1;
                second["image_id"] = a.ImageId;
                var copiedIds = new JArray(first, second);
                var copy = new ModuleImage(other, other, state, 2, a.ImageId);
                Check(JToken.DeepEquals(op.Process(new List<ModuleImage> { a, copy }, copiedIds).ResultList, copiedIds),
                    "copied image id");
                var orphan = new JArray(Entry(new JArray(Det(7, 9, 10, 11))), Entry(new JArray(Det(7, 9, 10, 11))));
                orphan[1]["origin_index"] = 1;
                var original = Images(mat);
                Check(JToken.DeepEquals(op.Process(original, orphan).ResultList, orphan), "filtered original");
                original.Insert(0, b);
                orphan[0]["index"] = orphan[1]["index"] = 1;
                Check(JToken.DeepEquals(op.Process(original, orphan).ResultList, orphan), "reordered orphan");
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
            foreach (double x in new[] { -3000.0, 2000.0, .5, 211.5 + 0.5 / 1024, 211.5 - 0.5 / 1024 })
            foreach (int size in new[] { 1, 63, 650 })
                samples.Add(new JObject { ["bbox"] = new JArray(x, 120.5, size, size),
                    ["angle"] = 0.0, ["with_angle"] = true, ["with_bbox"] = true });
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
                    double w = (double)samples[i]["bbox"][2], h = (double)samples[i]["bbox"][3];
                    transform.Set(0, 2, transform.At<double>(0, 2) + w / 2 - x);
                    transform.Set(1, 2, transform.At<double>(1, 2) + h / 2 - y);
                    Cv2.WarpAffine(mat, expected, transform, new Size((int)w, (int)h));
                    Check(Cv2.Norm(actual, expected, NormTypes.INF) == 0, "warp pixels " + i);
                }
            }
        }

        private sealed class DerivedCrop : ImageGeneration
        {
            internal DerivedCrop() : base(1) { }
            internal int Reads;
            protected override bool KeepInstanceMask { get { Reads++; return true; } }
        }

        private static void CropFailure(Mat mat)
        {
            var det = Det(1, 2, 10, 12);
            var bad = (JObject)det.DeepClone();
            bad["polygon"] = new JArray(1, 2); // 在裁图分配后触发多边形校验失败。
            var badBox = (JObject)det.DeepClone();
            badBox["bbox"] = new JArray("bad", 2, 10, 12);
            var input = new JArray(Entry(new JArray(det)), Entry(new JArray(det, det, bad), 1));
            var multiFault = new JArray(Entry(new JArray(det, badBox, det, det, det, det, det, det, bad)));
            var derived = new DerivedCrop();
            foreach (var crop in new ImageGeneration[] { derived, new InstanceCrop(1) })
            {
                foreach (var batch in new[] { new JArray(Entry(new JArray(bad))), input })
                {
                    var pending = new List<Mat[]>();
                    try
                    {
                        crop.ProcessCrops(Images(mat, batch.Count), batch, pending);
                        throw new Exception("expected crop failure");
                    }
                    catch (ArgumentException ex)
                    {
                        Check(!string.IsNullOrEmpty(ex.StackTrace), "crop stack");
                    }
                    Check(pending.Count == batch.Count && (batch.Count < 2 || pending[0][0] != null) &&
                        pending.SelectMany(items => items).All(x => x == null || x.IsDisposed) && !mat.IsDisposed, "crop release");
                }
                var multiPending = new List<Mat[]>();
                try
                {
                    crop.ProcessCrops(Images(mat, 1), multiFault, multiPending);
                    throw new Exception("expected lowest-index failure");
                }
                catch (FormatException ex)
                {
                    Check(!string.IsNullOrEmpty(ex.StackTrace), "lowest-index stack");
                }
                Check(multiPending.SelectMany(items => items).All(x => x == null || x.IsDisposed) && !mat.IsDisposed, "multi fault release");
            }
            Check(derived.Reads == 3, "read virtual crop option once per call");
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
                    if (i == 4 || i == 8)
                        for (int j = 0; j < i / 2; ++j)
                            Cv2.Circle(mask, new Point(8 + j * 11, 19), 4, Scalar.Black, -1);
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
                FlowMaskStore.Normalize(copy, store);
                Check(JToken.DeepEquals(copy, legacy), "materialize");
                var images = Images(image);
                var statistics = new ForegroundBackgroundStatistics(2, properties: new Dictionary<string, object> { ["median"] = true }, context: ctx);
                var measured = statistics.Process(images, original).ResultList;
                FlowMaskStore.Normalize(measured, store);
                Check(JToken.DeepEquals(measured, statistics.Process(images, legacy).ResultList), "内存掩码与游程编码的统计结果不一致");
                var boxes = new MaskToRBox(1, context: ctx).Process(images, original).ResultList;
                Check(JToken.DeepEquals(boxes, new MaskToRBox(1).Process(images, legacy).ResultList), "mask fallback");
                Check(!boxes.ToString().Contains("_mask_id") && boxes[0]["sample_results"].Count() == expected.Count, "mask count");
                for (int i = 0; i < expected.Count; ++i)
                    Check(expected[i].ToString() == boxes[0]["sample_results"][i]["bbox"].ToString(), "stats " + i);
                InvalidBoxes(images, (JObject)encoded[0], expected[0]);
                var forOutput = (JArray)original.DeepClone();
                var first = forOutput[0]["sample_results"][0];
                forOutput[0]["sample_results"][1] = encoded[1];
                first["area"] = 123;
                first["extra_info"] = new JObject { ["tag"] = 9 };
                foreach (bool include in new[] { true, false })
                {
                    ctx.Set("infer_params", new JObject { ["with_mask"] = include });
                    var before = forOutput.DeepClone();
                    var forwarded = new ReturnJson(1, context: ctx).Process(images, forOutput).ResultList;
                    Check(JToken.DeepEquals(before, forOutput) && ReferenceEquals(forwarded, forOutput), "read-only output");
                    var frontend = ctx.Get<Dictionary<string, object>>("frontend_json");
                    var last = (Dictionary<string, object>)frontend["last"];
                    var row = ((List<Dictionary<string, object>>)last["by_image"])[0];
                    var results = (List<Dictionary<string, object>>)row["results"];
                    if (include) Check(((JToken)results[1]["mask_rle"]).Parent == null, "detached standard mask");
                    var published = results[0];
                    Check(!(published["area"] is JToken) && Convert.ToInt32(published["area"]) == 123 &&
                        published["extra_info"] is JObject extra && extra.Parent == null &&
                        JToken.DeepEquals(extra, first["extra_info"]), "detached output fields");
                    var payload = JObject.FromObject(frontend);
                    Check(!payload.ToString().Contains("_mask_id") && payload.ToString().Contains("mask_rle") == include, "output");
                }
                var bad = Det(0, 0, 3, 3);
                bad["bbox"][0] = "invalid";
                bad["mask_rle"] = new JObject { ["runs"] = new JArray() };
                var mixed = (JArray)legacy.DeepClone();
                ((JArray)mixed[0]["sample_results"]).Insert(0, bad);
                Check(JToken.DeepEquals(new MaskToRBox(2).Process(images, mixed).ResultList, boxes), "invalid mask and bbox");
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
                var single = new JArray(Entry(new JArray(original[0]["sample_results"][0])), Entry(new JArray(), 1));
                for (int i = 0; i < 2; i++) single[i]["image_id"] = images[i].ImageId;
                var reused = new SlidingMergeResults(2, context: ctx).Process(images, single).ResultList[0]["sample_results"][0];
                Check(ReferenceEquals(store.Read((JObject)reused), native[0]) && (int)reused["area"] == Cv2.CountNonZero(native[0]),
                    "aligned single mask reuse");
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
                FlowMaskStore.Normalize(union, store);
                Check(JToken.DeepEquals(union[0]["sample_results"], standard[0]["sample_results"]), "mask union");
                var noMask = new SlidingMergeResults(2, context: ctx);
                noMask.SetDownstreamNeedsMask(false);
                var boxesOnly = noMask.Process(images, original).ResultList[0]["sample_results"];
                Check(boxesOnly.Count() == union[0]["sample_results"].Count(), "mask IoU grouping");
                for (int i = 0; i < boxesOnly.Count(); i++)
                {
                    var det = boxesOnly[i];
                    Check(!(bool)det["with_mask"] && det["_mask_id"] == null && det["mask_rle"] == null &&
                        det["mask_array"] == null && det["mask_area"] == null, "unused union mask");
                    foreach (string field in new[] { "bbox", "score", "category_id", "category_name" })
                        Check(JToken.DeepEquals(det[field], union[0]["sample_results"][i][field]), "union " + field);
                }
            }
            Check(native.All(mask => mask.IsDisposed), "dispose");
        }

        private static void InvalidBoxes(List<ModuleImage> images, JObject valid, JToken expected)
        {
            JArray ConvertBoxes(JArray input) => (JArray)new MaskToRBox(1)
                .Process(images, new JArray(Entry(input))).ResultList[0]["sample_results"];
            var invalid = new JArray();
            foreach (var value in new JArray(double.NaN, double.PositiveInfinity, double.NegativeInfinity,
                double.MaxValue, -double.MaxValue, "bad"))
            {
                var det = (JObject)valid.DeepClone();
                det["bbox"][invalid.Count % 4] = value;
                invalid.Add(det);
            }
            Check(ConvertBoxes(invalid).Count == 0, "valid mask with invalid coordinates");
            var badMask = (JObject)valid.DeepClone();
            badMask["mask_rle"] = new JObject { ["runs"] = new JArray() };
            Check(ConvertBoxes(new JArray(badMask)).Count == 0, "invalid mask with valid coordinates");
            foreach (int repeats in new[] { 1, 3 })
            {
                var mixed = new JArray();
                for (int i = 0; i < repeats; i++)
                {
                    foreach (var bad in invalid) mixed.Add(bad);
                    var good = (JObject)valid.DeepClone();
                    good["category_id"] = i;
                    mixed.Add(good);
                    mixed.Add(badMask);
                }
                var kept = ConvertBoxes(mixed);
                Check(kept.Count == repeats, "mixed masks");
                for (int i = 0; i < repeats; i++)
                    Check((int)kept[i]["category_id"] == i && kept[i]["bbox"].ToString() == expected.ToString(), "valid geometry");
            }
        }

        // 两个同源窗口经内置滑窗合并后产生真实的请求内掩膜编号。
        private sealed class Source : BaseModule
        {
            private readonly Mat image;
            internal Source(Mat image) : base(0) { this.image = image; }
            public Source(int id, string title, Dictionary<string, object> properties, ExecutionContext context)
                : base(id, title, properties, context) { }

            public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
            {
                Check(Context.Masks == null, "source isolation");
                var input = image ?? Context.Get<Mat>("frontend_image_mat");
                var images = Images(input);
                images.Add(Images(input)[0]);
                var entries = new JArray();
                using (var mask = new Mat(8, 8, MatType.CV_8UC1, Scalar.White))
                for (int i = 0; i < images.Count; i++)
                {
                    images[i].SlidingMeta = new JObject { ["grid_x"] = i, ["grid_y"] = 0 };
                    var det = Det(0, 0, 8, 8);
                    det["mask_rle"] = MaskRleUtils.MatToMaskInfo(mask);
                    var entry = Entry(new JArray(det), i);
                    entry["image_id"] = images[i].ImageId;
                    entries.Add(entry);
                }
                return new ModuleIO(images, entries);
            }
        }

        private sealed class DerivedMerge : SlidingMergeResults
        {
            public DerivedMerge(int id, string title, Dictionary<string, object> properties, ExecutionContext context)
                : base(id, title, properties, context) { }

            public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
            {
                var output = base.Process(imageList, resultList);
                var det = output.ResultList[0]["sample_results"][0];
                Check(Context.Masks == null && det["_mask_id"] == null &&
                    MaskRleUtils.CalculateMaskArea(det["mask_rle"]) == 64, "derived merge isolation");
                det["_mask_id"] = 0;
                return output;
            }
        }

        private sealed class CustomOutput : ReturnJson
        {
            internal bool Fail;
            internal JToken RetainedMain;
            internal JToken RetainedExtra;

            public CustomOutput(int id, string title, Dictionary<string, object> properties, ExecutionContext context)
                : base(id, title, properties, context) { }

            public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
            {
                var sample = resultList[0]["sample_results"][0];
                Check(sample["_mask_id"] == null && MaskRleUtils.CalculateMaskArea(sample["mask_rle"]) == 64, "extension input");
                Check(Context.Masks == null, "output isolation");
                if (Fail) throw new ApplicationException();
                base.Process(imageList, resultList);
                var frontend = Context.Get<Dictionary<string, object>>("frontend_json");
                var last = (Dictionary<string, object>)frontend["last"];
                var row = ((List<Dictionary<string, object>>)last["by_image"])[0];
                var published = (JObject)((List<Dictionary<string, object>>)row["results"])[0]["mask_rle"];
                var original = (JObject)sample["mask_rle"];
                Check(published.Parent == null && JToken.DeepEquals(published, original), "derived output mask");
                published["published"] = true;
                original["original"] = true;
                Check(original["published"] == null && published["original"] == null, "independent masks");
                var extra = JObject.Parse("{nested:[{_mask_id:0,ok:true}]}");
                ((JObject)sample).Remove("mask_rle");
                sample["_mask_id"] = 0;
                sample["extra_info"] = extra;
                RetainedMain = sample;
                var extraResults = (JArray)resultList.DeepClone();
                RetainedExtra = extraResults[0]["sample_results"][0];
                ExtraOutputs.Clear();
                ExtraOutputs.Add(new ModuleChannel(imageList, extraResults));
                var byImage = new List<Dictionary<string, object>>
                {
                    new Dictionary<string, object> { ["results"] = resultList[0]["sample_results"], ["extra_info"] = extra }
                };
                Context.Get<Dictionary<string, object>>("frontend_json_by_node")[NodeId.ToString()] =
                    new Dictionary<string, object> { ["by_image"] = byImage };
                return new ModuleIO(imageList, resultList);
            }
        }

        private static Dictionary<string, object> Node(int id, string type, params int[] sources)
        {
            var inputs = new JArray();
            foreach (int source in sources)
            {
                inputs.Add(new JObject { ["type"] = "image_chan", ["link"] = source * 2 + 2 });
                inputs.Add(new JObject { ["type"] = "result_chan", ["link"] = source * 2 + 3 });
            }
            return new Dictionary<string, object>
            {
                ["id"] = id, ["type"] = type, ["inputs"] = inputs,
                ["outputs"] = new JArray(
                    new JObject { ["type"] = "image_chan", ["links"] = new JArray(id * 2 + 2) },
                    new JObject { ["type"] = "result_chan", ["links"] = new JArray(id * 2 + 3) })
            };
        }

        private static void Extension(Mat image)
        {
            const string name = "output/return_json";
            const string model = "model/instance_seg";
            var original = ModuleRegistry.Get(name);
            var originalModel = ModuleRegistry.Get(model);
            try
            {
                ModuleRegistry.Register(model, typeof(DerivedMerge));
                foreach (var sources in new[] { new[] { 0 }, new[] { 0, 0 } })
                {
                    var plan = GraphExecutor.Compile(new List<Dictionary<string, object>>
                        { Node(0, "source"), Node(1, model, sources) });
                    var session = new GraphExecutionSession(plan);
                    session.Modules[0] = new Source(image);
                    GraphExecutor.RunCompiled(plan, session, new ExecutionContext(), false);
                    var output = session.NodeOutputs[1];
                    Check(output.Extra.Count == sources.Length - 1, "lane count");
                    foreach (var channel in output.Extra.Concat(new[] { output.Main }))
                    {
                        var det = channel.ResultList[0]["sample_results"][0];
                        Check(det["_mask_id"] == null && det["mask_rle"] != null, "lane output");
                    }
                }

                ModuleRegistry.Register(name, typeof(CustomOutput));
                foreach (int custom in new[] { 2, 3 })
                {
                    var nodes = new List<Dictionary<string, object>>
                    {
                        Node(0, "source"), Node(1, "post_process/sliding_merge", 0),
                        Node(2, "post_process/text_replacement", 1), Node(3, "post_process/text_replacement", 1),
                        Node(4, "post_process/result_filter", custom), Node(5, "features/contour_smooth", 4)
                    };
                    nodes[custom]["type"] = name;
                    nodes[5 - custom]["properties"] = new JObject { ["mapping"] = new JObject { ["a"] = "b" } };
                    var plan = GraphExecutor.Compile(nodes);
                    Check(plan.Nodes[2].ChannelInputs[1].SrcOutPairConsumerCount == 2, "consumer count");
                    Check(plan.Nodes[1].DownstreamNeedsMaskAlways, "extension demand");
                    var session = new GraphExecutionSession(plan);
                    session.Modules[0] = new Source(image);
                    session.Modules[5] = new BaseModule(5);
                    var ctx = new ExecutionContext();
                    GraphExecutor.RunCompiled(plan, session, ctx, false);
                    var sibling = session.NodeOutputs[5 - custom].Main.ResultList[0]["sample_results"][0];
                    Check((string)sibling["category_name"] == "b" && (int)sibling["_mask_id"] == 0 && sibling["mask_rle"] == null && sibling["extra_info"] == null, "branch order");
                    var forwarded = session.NodeOutputs[5].Main.ResultList[0]["sample_results"][0];
                    var expected = JObject.Parse("{nested:[{_mask_id:0,ok:true}]}");
                    var customMod = (CustomOutput)session.Modules[custom];
                    Check((int)customMod.RetainedMain["_mask_id"] == 0 && (int)customMod.RetainedExtra["_mask_id"] == 0, "publisher retained objects intact");
                    Check(session.NodeOutputs[custom].Extra[0].ResultList[0]["sample_results"][0]["_mask_id"] == null, "extra lane stripped");
                    Check((string)forwarded["category_name"] == "a" && forwarded["_mask_id"] == null && forwarded["mask_rle"] == null &&
                        JToken.DeepEquals(forwarded["extra_info"], expected), "forged id and nested data");
                    var lists = new List<JArray> { new JArray() };
                    var status = new List<JObject> { new JObject() };
                    FlowGraphModel.AggregateFrontendResults(ctx, lists, status);
                    Check(lists[0].Count == 1 && JToken.DeepEquals(lists[0][0], forwarded), "published array survives filter");
                    Check(lists[0][0]["_mask_id"] == null &&
                        JToken.DeepEquals(lists[0][0]["extra_info"], expected) &&
                        JToken.DeepEquals(status[0]["extra_info"], expected), "extension output");
                    var pubCtx = new ExecutionContext();
                    var pubOut = GraphExecutor.RunCompiled(plan, session, pubCtx, true);
                    var pubDet = ((JArray)pubOut[custom]["result_list"])[0]["sample_results"][0];
                    Check(pubDet["_mask_id"] == null && (int)customMod.RetainedMain["_mask_id"] == 0, "public output stripped and detached");
                    pubDet["mutated"] = true;
                    Check(customMod.RetainedMain["mutated"] == null, "public output mutation isolated");
                    ((CustomOutput)session.Modules[custom]).Fail = true;
                    try { GraphExecutor.RunCompiled(plan, session, ctx, false); throw new Exception("missing exception"); }
                    catch (ApplicationException) { Check(ctx.Masks == null && !ctx.OwnsResults && !ctx.DetachPublishedMasks, "exception cleanup"); }
                }
            }
            finally
            {
                ModuleRegistry.Register(name, original);
                ModuleRegistry.Register(model, originalModel);
            }
        }

        private sealed class DerivedFilter : ResultFilter
        {
            internal DerivedFilter() : base(2) { }
            internal int Count;
            protected override List<FlowItem> ProcessItems(List<FlowItem> items)
            {
                Count = ((JArray)items.Single().RawEntry["sample_results"]).Count;
                return base.ProcessItems(items);
            }
        }

        private static void Graph(Mat image)
        {
            var outputs = new NodeExecOutput { Main = new ModuleChannel(new List<ModuleImage>(), new JArray()) };
            outputs.Extra.Add(new ModuleChannel(new List<ModuleImage>(), outputs.Main.ResultList));
            outputs.Extra.Add(new ModuleChannel(new List<ModuleImage>(), new JArray()));
            Check(outputs.SharesResults(0) && outputs.SharesResults(1) && !outputs.SharesResults(2), "channel alias");
            var anglePlan = GraphExecutor.Compile(new List<Dictionary<string, object>>
            {
                Node(0, "model/instance_seg"), Node(1, "post_process/image_angle", 0),
                Node(2, "post_process/cross_model_label_merge", 1), Node(3, "output/return_json", 2)
            });
            Check(!anglePlan.Nodes[0].DownstreamNeedsMaskAlways && anglePlan.Nodes[0].DownstreamReachesOutput,
                "angle and label merge respect output mask flag");
            var nodes = new List<Dictionary<string, object>>
            {
                Node(0, "source"), Node(1, "post_process/sliding_merge", 0), Node(2, "output/return_json", 1),
                Node(3, "post_process/mask_to_rbox", 2), Node(4, "output/return_json", 3)
            };
            var plan = GraphExecutor.Compile(nodes);
            Check(plan.Nodes[1].DownstreamNeedsMaskAlways, "mask demand past output");
            var session = new GraphExecutionSession(plan);
            session.Modules[0] = new Source(image);
            var ctx = new ExecutionContext();
            ctx.Set("infer_params", new JObject { ["with_mask"] = false });
            GraphExecutor.RunCompiled(plan, session, ctx, false);
            var payload = JObject.FromObject(ctx.Get<Dictionary<string, object>>("frontend_json_by_node"));
            Check(payload["2"]["by_image"][0]["results"][0]["bbox"].Count() == 4 &&
                payload["4"]["by_image"][0]["results"][0]["bbox"].Count() == 5 &&
                !payload.ToString().Contains("_mask_id") && !payload.ToString().Contains("mask_rle"), "compiled output chain");
            Check(ctx.Masks == null, "graph cleanup");
            var pub = GraphExecutor.RunCompiled(plan, session, ctx, true);
            Check(!((JArray)pub[1]["result_list"]).ToString().Contains("_mask_id"), "public output");
            foreach (bool shared in new[] { false, true })
            {
                var branch = new List<Dictionary<string, object>>
                {
                    Node(0, "source"), Node(1, "post_process/sliding_merge", 0), Node(2, "post_process/result_filter", 1)
                };
                if (shared) branch.Add(Node(3, "post_process/text_replacement", 1));
                plan = GraphExecutor.Compile(branch);
                session = new GraphExecutionSession(plan);
                session.Modules[0] = new Source(image);
                var filter = new DerivedFilter();
                session.Modules[2] = filter;
                GraphExecutor.RunCompiled(plan, session, ctx, false);
                Check(filter.Count == 1, "derived filter raw input");
            }
            Extension(image);
            StatisticsGraph(image);
        }

        private static void StatisticsGraph(Mat image)
        {
            var plan = GraphExecutor.Compile(new List<Dictionary<string, object>>
            {
                Node(0, "source"), Node(1, "post_process/sliding_merge", 0),
                Node(2, "post_process/foreground_background_statistics", 1),
                Node(3, "output/return_json", 2), Node(4, "output/preview", 1)
            });
            var session = new GraphExecutionSession(plan);
            session.Modules[0] = new Source(image);
            var ctx = new ExecutionContext();
            ctx.Set("infer_params", new JObject { ["with_mask"] = true });
            GraphExecutor.RunCompiled(plan, session, ctx, false);
            var stats = session.NodeOutputs[2].Main.ResultList[0]["sample_results"][0];
            var sibling = session.NodeOutputs[4].Main.ResultList[0]["sample_results"][0];
            Check(stats["_mask_id"]?.Type == JTokenType.Integer && stats["mask_rle"] == null, "统计节点提前编码了掩码");
            Check(sibling["extra_info"] == null, "统计字段影响了并行分支");
            var perImage = new List<JArray> { new JArray() };
            FlowGraphModel.AggregateFrontendResults(ctx, perImage, null);
            var exported = perImage[0].Single();
            Check(exported["_mask_id"] == null && exported["_flow_mask_index"] == null &&
                MaskRleUtils.CalculateMaskArea(exported["mask_rle"]) == 64, "统计结果掩码导出异常");
            Check((bool)exported["extra_info"]["with_mean"] && JToken.DeepEquals(exported["extra_info"], stats["extra_info"]),
                "统计字段导出异常");
        }

        private static void Results()
        {
            using (var pixels = new Mat(16, 20, MatType.CV_8UC1, Scalar.Black))
            using (var store = new FlowMaskStore())
            using (var parser = new Model())
            {
                Cv2.Rectangle(pixels, new Rect(3, 5, 7, 9), Scalar.White, -1);
                var sample = JObject.Parse("{category_name:'a',score:0.75,with_mask:true,mask:{width:20,height:16}}");
                sample["mask"]["mask_ptr"] = pixels.Data.ToInt64();
                var input = new JObject { ["sample_results"] = new JArray(new JObject { ["results"] = new JArray(sample) }) };
                var parsed = parser.ParseToStructResultInternal(input, true, false).SampleResults[0];
                var detOnly = DetModel.ConvertToLocalSamplesInternal(parsed, false, store)[0];
                Check((double)detOnly["area"] == 63 && detOnly["bbox"].Values<double>().SequenceEqual(new double[] {3,5,7,9})
                    && (double)detOnly["score"] == .75 && (string)detOnly["category_name"] == "a"
                    && detOnly["mask_rle"] == null && detOnly["_mask_id"] == null, "mask-derived fields");
                var mask = parsed.Results[0].Mask;
                DetModel.DisposeSampleMasks(parsed);
                Check(mask.IsDisposed && store.Read(new JObject { ["_mask_id"] = 0 }) == null, "discard mask");
            }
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
            byImage.Clear();
            var external = new JArray(Det(1, 2, 3, 4, .25), Det(1, 2, 3, 4, .75));
            external[0]["_mask_id"] = 0;
            var unchanged = external.DeepClone();
            var detached = Det(1, 2, 3, 4, .25);
            detached["_mask_id"] = 0;
            var detachedExpected = detached.DeepClone();
            foreach (var results in new object[]
            {
                external,
                new JObject { ["result_list"] = external },
                new List<object> { detached, Det(1, 2, 3, 4, .75) }
            })
            {
                byImage.Clear();
                byImage.Add(new Dictionary<string, object> { ["results"] = results });
                var filtered = new List<JArray> { new JArray() };
                FlowGraphModel.AggregateFrontendResults(ctx, filtered, null);
                Check(filtered[0][0]["_mask_id"] == null, "reserved field");
                FlowGraphModel.ApplyFinalThresholdFilter(filtered, new JObject { ["threshold"] = .5 });
                Check(filtered[0].Count == 1 && JToken.DeepEquals(filtered[0][0], unchanged[1]) &&
                    JToken.DeepEquals(external, unchanged) && JToken.DeepEquals(detached, detachedExpected), "external array kept intact");
            }
            var nestedHolder = new JObject { ["sample_results"] = (JArray)unchanged.DeepClone() };
            var nestedExpected = nestedHolder.DeepClone();
            foreach (var results in new object[]
            {
                new List<object> { nestedHolder },
                new List<Dictionary<string, object>> { new Dictionary<string, object> { ["sample_results"] = nestedHolder["sample_results"] } }
            })
            {
                byImage.Clear();
                byImage.Add(new Dictionary<string, object> { ["results"] = results });
                var filtered = new List<JArray> { new JArray() };
                FlowGraphModel.AggregateFrontendResults(ctx, filtered, null);
                FlowGraphModel.ApplyFinalThresholdFilter(filtered, new JObject { ["threshold"] = .5 });
                Check(((JArray)filtered[0][0]["sample_results"]).Count == 1 &&
                    JToken.DeepEquals(nestedHolder, nestedExpected), "nested external samples kept intact");
            }
            byImage.Clear();
            var scored = new JArray();
            for (int i = 0; i < 200; i++)
            {
                var item = Det(1, 2.125, 4, 8, i / 200.0);
                item["extra_info"] = new JObject { ["n"] = i % 3 };
                scored.Add(item);
                scored.Add(item);
                if (i % 10 == 0)
                {
                    var different = (JObject)item.DeepClone();
                    different["extra_info"]["n"] = -1;
                    scored.Add(different);
                }
            }
            var singlePrecision = Det(1, 2.125, 4, 8, .1);
            singlePrecision["score"] = new JValue(.1f);
            scored.Add(singlePrecision);
            scored.Add(Det(1, 2.125, 4, 8, .1));
            scored.Add(Det(1, 2.125, 4, 8, .10000000001));
            foreach (var value in new[] { new JValue(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)),
                new JValue(double.NaN), new JValue(double.PositiveInfinity), new JValue(double.NegativeInfinity) })
            {
                string field = value.Type == JTokenType.Date ? "category_name" : "score";
                var typed = Det(3, 4, 5, 6);
                typed[field] = value;
                var literal = (JObject)typed.DeepClone();
                literal[field] = value.ToString(Formatting.None).Trim('"');
                Check(typed.ToString(Formatting.None) == literal.ToString(Formatting.None), "equivalent tokens");
                scored.Add(typed);
                scored.Add(literal);
            }
            var expectedText = scored.Select(x => x.ToString(Formatting.None)).Distinct(StringComparer.Ordinal).ToList();
            byImage.Add(new Dictionary<string, object> { ["results"] = scored });
            ctx.Get<Dictionary<string, object>>("frontend_json_by_node")["2"] = payload;
            var unique = new List<JArray> { new JArray() };
            FlowGraphModel.AggregateFrontendResults(ctx, unique, null);
            Check(unique[0].Select(x => x.ToString(Formatting.None)).SequenceEqual(expectedText), "scores and repeated nodes");
            using (var graph = new FlowGraphModel())
            {
                var root = new JObject { ["result_list"] = new JArray(det) };
                root["extra_info"] = JObject.Parse("{items:[{_mask_id:13}]}");
                root["result_list"][0]["_mask_id"] = 42;
                var converted = graph.ConvertFlowResultsToCSharp((JArray)root["result_list"], false, root);
                var fields = typeof(Utils.CSharpResult).GetFields(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public);
                Check(fields.Length == 2 && fields[0].FieldType == typeof(List<Utils.CSharpSampleResult>) && fields[1].FieldType == typeof(object), "layout");
                var lazyObj = (Lazy<string>)fields[1].GetValue(converted);
                var copy = converted;
                var expected = root.ToString(Formatting.None);
                Check(!lazyObj.IsValueCreated && root["result_list"][0]["_mask_id"] == null && (int)root["extra_info"]["items"][0]["_mask_id"] == 13, "conversion boundary");
                var parallel = System.Threading.Tasks.Task.WhenAll(Enumerable.Range(0, 8).Select(index => System.Threading.Tasks.Task.Run(() => converted.JsonText))).GetAwaiter().GetResult();
                var set = new HashSet<Utils.CSharpResult> { converted };
                var eager = new Utils.CSharpResult(converted.SampleResults, expected);
                Check(parallel.All(t => t == expected) && converted.Equals(copy) && set.Contains(converted) && converted.Equals(eager) && converted.GetHashCode() == eager.GetHashCode(), "value");
                copy.JsonText = "override"; Check(converted.JsonText == expected && copy.JsonText == "override", "setter isolation");
                copy.JsonText = null; Check(converted.JsonText == expected && copy.JsonText == null, "clear isolation");
                var eqA = new Utils.CSharpResult(new CustomSampleList(converted.SampleResults), "x"); var eqB = new Utils.CSharpResult(new CustomSampleList(converted.SampleResults), "x");
                Check(eqA.Equals(eqB) && eqA.GetHashCode() == eqB.GetHashCode(), "derived list equals");
                converted.SampleResults[0].Results[0].Mask?.Dispose();
            }
        }

        private sealed class CustomSampleList : List<Utils.CSharpSampleResult> { internal CustomSampleList(IEnumerable<Utils.CSharpSampleResult> s) : base(s) { } public override bool Equals(object o) => o is CustomSampleList l && Count == l.Count; public override int GetHashCode() => Count; }

        private static void Classification()
        {
            var info = JObject.Parse(@"{task_type:' 分类 ',model_info:{input_shapes:{input:{min_shape:[1,3,32,32],max_shape:[8,3,320,320]}},pipeline:[{type:'LoadImageFromFile'},{type:'Rescale',keep_ratio:true,min_size:[32,32],max_size:[320,320],interpolation:'bilinear'},{type:'Padding',size_divisor:64,pad_value:0},{type:'Normalize'}]}}");
            var spec = ClsRescalePadSpec.Parse(info);
            var owned = new List<Mat>();
            try
            {
                using (var half = new Mat(65, 640, MatType.CV_8UC1, Scalar.All(11)))
                {
                    var output = spec.Apply(half, owned);
                    Check(output.Size() == new Size(320, 64) && output.At<byte>(32, 0) == 11 && output.At<byte>(33, 0) == 0, "round half away");
                }
                var bins = new HashSet<Size>();
                foreach (int w in new[] {12,32,64,65,100,129,160,193,234,257,312,404})
                using (var raw = new Mat(40, w, MatType.CV_8UC3, Scalar.All(19)))
                {
                    var output = spec.Apply(raw, owned);
                    Check(ReferenceEquals(spec.Apply(output, owned), output) && output.At<Vec3b>(0, 0).Item0 == 19, "cls idempotence");
                    if (w < 32) { Check(output.Size() == new Size(64, 128) && output.At<Vec3b>(106, 31).Item1 == 19 && output.At<Vec3b>(107, 31).Item1 == 0, "minimum correction"); continue; }
                    Check(output.Height == 64 && output.Width % 64 == 0 && output.Width <= 320 && output.At<Vec3b>(63, 0).Item2 == 0, "padding");
                    bins.Add(output.Size());
                }
                Check(bins.Count == 5, "cls buckets");
                using (var raw = new Mat(60, 70, MatType.CV_8UC1, Scalar.White))
                using (var wide = new Mat(60, 70, MatType.CV_16UC1))
                using (var bgra = new Mat(60, 70, MatType.CV_8UC4))
                {
                    var directInfo = JObject.Parse(@"{backend:'tensorrt',input_shapes:{min_shape:[1,3,32,32],opt_shape:[128,3,128,128],max_shape:[128,3,320,320]},model_info:{task_type:'分类'},pipeline:[{type:'LoadImageFromFile'},{type:'Rescale',keep_ratio:true,min_size:[32,32],max_size:[320,320],scale_factor:1},{type:'Padding',pad_value:0,size_divisor:64},{type:'Normalize'},{type:'ImageToTensor'},{type:'Collect'}]}");
                    Check(ReferenceEquals(spec.Apply(wide, owned), wide) && ReferenceEquals(spec.Apply(bgra, owned), bgra)
                        && spec.Apply(raw, owned).Size() == new Size(128,64)
                        && ClsRescalePadSpec.Parse(directInfo).Apply(raw, owned).Size() == new Size(128,64), "cls type");
                    Action<JObject>[] bads = {
                        b => b["model_info"]["pipeline"][3]["type"] = "CenterCrop", b => b["model_info"]["pipeline"][1]["scale_factor"] = 0.9999991,
                        b => ((JArray)b["model_info"]["pipeline"]).Insert(2, new JObject { ["type"] = "Normalize" }), b => b["model_info"]["pipeline"][2]["pad_to_square"] = false,
                        b => b["model_info"]["input_shapes"]["input"]["max_shape"][3] = 100, b => b["task_type"] = "det",
                        b => b["model_info"]["pipeline"][1]["keep_ratio"] = false, b => b["model_info"]["input_shapes"]["other"] = null,
                        b => b["model_info"]["pipeline"][1]["max_size"][0] = 100, b => b["model_info"]["pipeline"][1]["align_corners"] = true,
                        b => b["model_info"]["input_shapes"]["input"]["opt_shape"] = new JArray(-1), b => b["model_info"]["input_shapes"]["input"]["extra"] = 1,
                        b => b["input_shapes"] = JObject.Parse("{min_shape:[1,1,32,32],max_shape:[8,1,320,320]}"),
                        b => b["pipeline"] = "invalid", b => b["model_info"]["model_info"] = JObject.Parse("{pipeline:'bad'}"),
                        b => b["model_info"]["task_type"] = "det", b => { b["task_type"] = "   "; b["model_info"]["task_type"] = "cls"; },
                        b => { b["pipeline"] = b["model_info"]["pipeline"].DeepClone(); b["model_info"]["pipeline"][1]["min_size"][0] = 32.0; },
                        b => { b["model_info"]["input_shapes"]["input"]["min_shape"] = new JArray(1, 1, 32, 32); b["model_info"]["input_shapes"]["input"]["max_shape"] = new JArray(2, 1, 65537, 320); },
                        b => { b["pipeline"] = b["model_info"]["pipeline"].DeepClone(); b["pipeline"][3]["tag"] = 9007199254740992L; b["model_info"]["pipeline"][3]["tag"] = 9007199254740993L; },
                        b => { var p = b["model_info"]["pipeline"]; b["pipeline"] = p.DeepClone(); b["pipeline"][3]["tag"] = 9007199254740992L; b["model_info"]["model_info"] = new JObject { ["pipeline"] = p.DeepClone() }; p[3]["tag"] = 9007199254740992.0; b["model_info"]["model_info"]["pipeline"][3]["tag"] = 9007199254740993L; },
                        b => { var p = b["model_info"]["pipeline"]; b["pipeline"] = p.DeepClone(); b["pipeline"][3]["tag"] = -1.0; b["model_info"]["model_info"] = new JObject { ["pipeline"] = p.DeepClone() }; p[3]["tag"] = -1L; b["model_info"]["model_info"]["pipeline"][3]["tag"] = JToken.Parse("18446744073709551615"); },
                        b => { var p = b["model_info"]["pipeline"]; b["pipeline"] = p.DeepClone(); b["pipeline"][3]["tag"] = JToken.Parse("18446744073709551615"); b["model_info"]["model_info"] = new JObject { ["pipeline"] = p.DeepClone() }; p[3]["tag"] = -1L; b["model_info"]["model_info"]["pipeline"][3]["tag"] = -1.0; } };
                    for (int k = 0; k < bads.Length; k++) { var bad = (JObject)info.DeepClone(); bads[k](bad); Check(ReferenceEquals(ClsRescalePadSpec.Parse(bad).Apply(raw, owned), raw), "cls fallback " + k); }
                    var numEq = (JObject)info.DeepClone(); numEq["pipeline"] = numEq["model_info"]["pipeline"].DeepClone(); numEq["model_info"]["pipeline"][2]["pad_value"] = 0.0;
                    Check(spec.TryPlan(raw, out _, out _, out int pw, out int ph, out long pb) && pw == 128 && ph == 64 && pb == 128 * 64 * 3 && spec.ChunkLimit(128, pb) == 128 && spec.ChunkLimit(128, 48L << 20) == 5 && ClsRescalePadSpec.Parse(numEq).Apply(raw, owned).Size() == new Size(128, 64), "cls pad num eq and chunk cap");
                    var deep = (JObject)info.DeepClone(); var tail = deep; for (int d = 0; d < 3; d++) { if (tail["model_info"] == null) tail["model_info"] = new JObject(); tail = (JObject)tail["model_info"]; }
                    Check(ReferenceEquals(ClsRescalePadSpec.Parse(deep).Apply(raw, owned), raw), "cls depth");
                }
            }
            finally { foreach (var mat in owned) mat.Dispose(); }
        }

        private static void Ownership(Mat mat)
        {
            const string merge = "post_process/merge_results";
            foreach (int variant in new[] { 0, 1, 2 })
            {
                var plan = GraphExecutor.Compile(new List<Dictionary<string, object>> {
                    Node(0, "source"), Node(1, "post_process/sliding_merge", 0),
                    Node(2, variant == 1 ? "custom" : merge, 1), Node(3, merge, 0),
                    Node(4, merge, 1, variant == 2 ? 1 : 3), Node(5, merge, 3) });
                var session = new GraphExecutionSession(plan);
                session.Modules[0] = new Source(mat);
                if (variant == 1) session.Modules[2] = new DerivedFilter();
                var ctx = new ExecutionContext();
                GraphExecutor.RunCompiled(plan, session, ctx, false);
                JArray Output(int n) => session.NodeOutputs[n].Main.ResultList;
                Check((Output(1)[0].Type == JTokenType.Null) == (variant == 0), "last consumer " + variant);
                Check(Output(3)[0].Type == JTokenType.Null && Output(5)[0] is JObject &&
                    Output(4).Count == (variant == 2 ? 2 : 3) && Output(4).All(x => x is JObject), "mixed merge");
                Check(ctx.OwnedInputs == null && !ctx.OwnsResults, "lane reset");
            }
        }

        // 只替换原生调用，实际执行流程、请求序列化、掩膜解析和节点结果转换。
        private sealed class MaskRequestModel : Model
        {
            internal readonly List<JObject> Calls = new List<JObject>();
            internal JObject InvalidBox;

            internal MaskRequestModel(Mat mask, string task)
            {
                typeof(Model).GetField("_cachedModelInfo", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(this, new JObject { ["model_info"] = new JObject { ["task_type"] = task } });
                _dllLoader = new DllLoader
                {
                    dlcv_free_model_result = Marshal.FreeHGlobal,
                    dlcv_infer = json =>
                    {
                        var request = JObject.Parse(json);
                        Calls.Add(request);
                        var det = Det(0, 0, mask.Width, mask.Height);
                        det["area"] = mask.Width * mask.Height;
                        if (InvalidBox != null && !(bool)request["with_mask"])
                        {
                            foreach (var pair in InvalidBox) det[pair.Key] = pair.Value;
                        }
                        else
                        {
                            // 即使底层多返回掩膜，关闭输出时也不能编码。旧模型仅靠掩膜恢复框。
                            if (InvalidBox != null) { det.Remove("area"); det.Remove("bbox"); det.Remove("with_bbox"); }
                            det["with_mask"] = true;
                            det["mask"] = new JObject { ["width"] = mask.Width, ["height"] = mask.Height,
                                ["mask_ptr"] = mask.Data.ToInt64() };
                        }
                        var sample = new JObject { ["results"] = new JArray(det) };
                        var root = new JObject { ["sample_results"] = new JArray(sample) };
                        return Marshal.StringToHGlobalAnsi(root.ToString(Formatting.None));
                    }
                };
            }
        }

        private static void InstanceMaskRequests(Mat image)
        {
            const string output = "output/return_json", rbox = "post_process/mask_to_rbox";
            using (var mask = new Mat(8, 8, MatType.CV_8UC1, Scalar.White))
            using (var model = new MaskRequestModel(mask, "实例分割"))
            {
                var ctx = new ExecutionContext();
                ctx.Set("frontend_image_mat", image);
                ctx.Set("flow_loaded_models_by_node", new Dictionary<int, Model> { [1] = model });

                void Run(JObject props, JObject outer, bool expected, string consumer = output,
                    JObject options = null, JObject invalid = null)
                {
                    var nodes = new List<Dictionary<string, object>> { Node(0, "input/image"), Node(1, "model/instance_seg", 0) };
                    nodes[1]["properties"] = props;
                    if (consumer != null)
                    {
                        nodes.Add(Node(2, consumer, 1));
                        if (options != null) nodes[2]["properties"] = options;
                    }
                    var plan = GraphExecutor.Compile(nodes);
                    var session = new GraphExecutionSession(plan);
                    model.InvalidBox = invalid;
                    model.Calls.Clear();
                    ctx.Set("infer_params", outer);
                    var pub = GraphExecutor.RunCompiled(plan, session, ctx, true);
                    var item = ((JArray)pub[1]["result_list"])[0]["sample_results"][0];
                    string label = "instance mask " + props + outer + consumer + invalid;
                    Check(model.Calls.Count == (invalid == null ? 1 : 2) &&
                        model.Calls[0]["with_mask"].Type == JTokenType.Boolean &&
                        (bool)model.Calls[0]["with_mask"] == expected &&
                        model.Calls.All(c => c["unrelated"] == null && c["threshold"] == null), label + " request");
                    Check((bool)item["with_mask"] == expected && (item["mask_rle"] != null) == expected &&
                        item["_mask_id"] == null && item["_flow_mask_index"] == null, label + " output");
                    if (consumer == rbox)
                        Check(((JArray)pub[2]["result_list"])[0]["sample_results"][0]["bbox"].Count() == 5, "mask to rbox");
                    if (invalid != null)
                    {
                        Check((bool)model.Calls[1]["with_mask"] && (bool)item["with_bbox"] && (int)item["area"] == 64 &&
                            JToken.DeepEquals(item["bbox"], new JArray(0d, 0d, 8d, 8d)), label + " fallback");
                        session.Reset();
                        GraphExecutor.RunCompiled(plan, session, ctx, false);
                        Check(model.Calls.Count == 3 && (bool)model.Calls[2]["with_mask"], "remember old model");
                    }
                    session.Reset();
                }

                var empty = new JObject();
                var off = new JObject { ["with_mask"] = false };
                var on = new JObject { ["with_mask"] = true };
                Run(empty, empty, true);
                foreach (var value in new object[] { true, "true", 1, 1.0, null, false, "false", 0, 0.0 })
                {
                    var flag = new JObject { ["with_mask"] = value == null ? JValue.CreateNull() : JToken.FromObject(value) };
                    bool expected = value == null || Convert.ToBoolean(value);
                    Run(flag, on, expected);
                    Run(on, flag, expected);
                }
                Run(empty, JObject.Parse("{with_mask:false,threshold:0.9,unrelated:42}"), false);
                Run(empty, empty, false, null);
                Run(off, empty, false, "post_process/count_results");
                Run(off, empty, false, "post_process/category_block");
                Run(off, off, true, "unknown");
                Run(off, off, true, "features/contour_smooth");
                Run(off, off, true, "features/poly_filter");
                Run(off, on, true, rbox);
                Run(on, off, true, rbox);
                Run(off, off, true, rbox);
                foreach (var name in new[] { "features/result_filter_advanced", "features/image_generation" })
                {
                    var key = name.EndsWith("image_generation") ? "mask_mode" : "enable_mask_area";
                    foreach (bool enabled in new[] { false, true })
                        Run(off, off, enabled, name, new JObject { [key] = enabled });
                }
                foreach (var value in new[] { "{area:0}", "{with_bbox:false}", "{bbox:[]}", "{bbox:[1,2,3]}",
                    "{bbox:[0,0,0,1]}", "{bbox:[0,0,1,-1]}" })
                    Run(off, empty, false, invalid: JObject.Parse(value));

                foreach (DetModel module in new DetModel[] { new DetModel(1, context: ctx), new RotatedBBoxModel(1, context: ctx),
                    new SemanticSegModel(1, context: ctx), new ClsModel(1, context: ctx), new OCRModel(1, context: ctx) })
                {
                    bool box = module.GetType() == typeof(DetModel) || module is RotatedBBoxModel;
                    using (var other = new MaskRequestModel(mask, module is RotatedBBoxModel ? "旋转框检测" : "目标检测"))
                    {
                        ctx.Set("flow_loaded_models_by_node", new Dictionary<int, Model> { [1] = other });
                        ctx.Set("infer_params", off);
                        module.SetDownstreamMaskPolicy(false, true);
                        module.Process(Images(image));
                        Check((bool)other.Calls.Single()["with_mask"] == !box, module.GetType().Name);
                    }
                }
            }
        }

        private static void RoundFour(Mat mat)
        {
            using (var model = new Model())
            {
                var ctx = new ExecutionContext();
                ctx.Set("flow_loaded_models_by_node", new Dictionary<int, Model> { [1] = model });
                var module = new DetModel(1, context: ctx);
                var sem = new SemanticSegModel(1, context: ctx); var iseg = new InstanceSegModel(1, context: ctx);
                var cache = typeof(DetModel).GetField("_cachedInferParams", BindingFlags.Instance | BindingFlags.NonPublic);
                var infoField = typeof(BaseModelModule).GetField("_modelInfo", BindingFlags.Instance | BindingFlags.NonPublic);
                infoField.SetValue(module, JObject.Parse("{model_info:{task_type:'目标检测'}}")); infoField.SetValue(iseg, JObject.Parse("{model_info:{task_type:'实例分割'}}"));
                JObject Params(DetModel target, bool req, bool down) { ctx.Set("infer_params", new JObject { ["with_mask"] = req }); target.SetDownstreamMaskPolicy(down, true); target.Process(new List<ModuleImage> { null }); return (JObject)cache.GetValue(target); }
                var off = Params(module, false, false); Check(!(bool)off["with_mask"] && ReferenceEquals(off, Params(module, false, false)), "mask cache");
                var on = Params(module, false, true); Check((bool)on["with_mask"] && ReferenceEquals(on, Params(module, true, false)) && !(bool)Params(module, false, false)["with_mask"] && !(bool)Params(iseg, false, false)["with_mask"] && (bool)Params(sem, false, false)["with_mask"], "mask demand");
                Check((int)typeof(Model).GetMethod("ParseInputChFromModelInfo", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { JObject.Parse("{input_shapes:{max_shape:[4,1,32,32]}}") }) == 1, "direct ch");
                string mmfTok = "ovf_" + Guid.NewGuid().ToString("N");
                using (var mmf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew("DlcvModelMask_" + mmfTok, 200000))
                {
                    var badMasks = JObject.Parse("{sample_results:[{results:[{category_name:'a',score:0.5,area:0,bbox:[],with_mask:null},{category_name:'a',score:0.5,area:1,bbox:[1,2,3,4],with_bbox:null,with_mask:true,mask:null},{category_name:'a',score:0.5,area:1,bbox:[1,2,3,4],with_mask:true,mask:{width:4,height:4,mask_ptr:-1}},{category_name:'a',score:0.5,area:1,bbox:[1,2,3,4],with_mask:true,mask:{width:1,height:1,mask_ptr:9223372036854775808}},{category_name:'a',score:0.5,area:1,bbox:[1,2,3,4],with_mask:true,mask:{mmf_token:'" + mmfTok + "',width:65537,height:65537}}]}]}");
                    var bm = model.ParseToStructResultInternal(badMasks, true, false).SampleResults[0].Results;
                    Check(bm.Count == 5 && bm.All(r => !r.WithMask && r.Mask.Empty()) && !bm[0].WithBbox && !bm[1].WithBbox && bm[0].Area == 0f, "invalid masks and null flags");
                }
                bool Need(float a, bool wb, List<double> b) => DetModel.NeedsMaskFallback(new List<Utils.CSharpSampleResult> { new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { new Utils.CSharpObjectResult(0, "a", 1, a, b, false, null, wb) }) });
                var clsPure = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { new Utils.CSharpObjectResult(0, "a", 1, -1, new List<double> { -1, -1, -1, -1 }, false, null, false) });
                var clsRot = model.ParseToStructResultInternal(JObject.Parse("{sample_results:[{results:[{category_name:'a',score:1,area:0,angle:0.5}]}]}"), true, false).SampleResults[0];
                var clsArea = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { new Utils.CSharpObjectResult(0, "a", 1, 10, null, false, null, false) });
                var clsPoly = model.ParseToStructResultInternal(JObject.Parse("{sample_results:[{results:[{category_name:'a',score:1,area:0,extra_info:{polyline:[[10,20],[30,40]]}}]}]}"), true, false).SampleResults[0];
                Check(!Need(9, true, new List<double> { 1, 2, 3, 3 }) && Need(0, true, new List<double> { 1, 2, 3, 3 }) && Need(9, false, null) && !DetModel.HasSpatialOutput(clsPure) && clsRot.Results[0].WithAngle && DetModel.HasSpatialOutput(clsRot) && DetModel.HasSpatialOutput(clsPoly) && DetModel.HasSpatialOutput(clsArea) && ClsRescalePadSpec.ReadTaskType(JObject.Parse("{task_type:'目标检测',model_info:{task_type:'语义分割'}}")) == null, "fallbacks");
            }
            Check(FlowParallel.Degree >= 1 && FlowParallel.Degree <= 8, "parallel degree");
            foreach (var p in new[] { (0.0, 1.0, -72.5 - .5 / 1024, -33.125), (1e-13, 1.0, -72.5 - .5 / 1024, -33.125), (0.0, 1048570.0, -10.0, -10.000488281357423) })
            using (var transform = Cv2.GetRotationMatrix2D(new Point2f(100, 100), 0, 1)) using (var actual = new Mat()) using (var expected = new Mat())
            {
                transform.Set(0,1,p.Item1); transform.Set(1,1,p.Item2); transform.Set(0,2,p.Item3); transform.Set(1,2,p.Item4);
                ImageGeneration.WarpCrop(mat, actual, transform, new Size(90, 180)); Cv2.WarpAffine(mat, expected, transform, new Size(90, 180));
                Check(actual.Size() == expected.Size() && Cv2.Norm(actual, expected, NormTypes.INF) == 0, "warp interval");
            }
            var items = new JArray(Enumerable.Range(0, 200).Select(x => Det(x, 3, 4, 5)));
            Check(ReferenceEquals(FlowGraphModel.DistinctResults(items), items) && items.Count == 200, "same score");
            items.Add(items[0]);
            items.Add(Det(0, 3, 6, 5));
            var distinct = items.Select(o => o.ToString(Formatting.None)).Distinct().ToArray();
            Check(FlowGraphModel.DistinctResults(items).Select(o => o.ToString(Formatting.None)).SequenceEqual(distinct), "collision");
            var rawEq = new JArray(new JObject { ["score"] = new JRaw("1") }, new JObject { ["score"] = new JValue(1) });
            var rawBox = new JArray(new JObject { ["bbox"] = new JArray(new JRaw("1,2")) }, new JObject { ["bbox"] = new JArray(1, 2) });
            var rawAux = new JArray(new JObject { ["aux"] = new JRaw("0,\"score\":1") }, new JObject { ["aux"] = 0, ["score"] = 1 });
            Check(FlowGraphModel.DistinctResults(rawEq).Count == 1 && FlowGraphModel.DistinctResults(rawBox).Count == 1 && FlowGraphModel.DistinctResults(rawAux).Count == 1, "raw json distinct");
            var method = typeof(BBoxIoUDedup).GetMethod("EnsureClockwise", BindingFlags.Static | BindingFlags.NonPublic);
            var quad = new RotatedRect(new Point2f(41,53), new Size2f(45,18), 31).Points();
            foreach (var q in new[] { quad, quad.Reverse().ToArray() }) { object[] args = { q, null }; var ordered = (Point2f[])method.Invoke(null, args); Check(BitConverter.DoubleToInt64Bits((double)args[1]) == BitConverter.DoubleToInt64Bits(Cv2.ContourArea(ordered)), "shoelace exact"); }
            var first = Entry(new JArray(Det(1,2,5,6), Det(21,2,5,6)));
            var second = Entry(new JArray(Det(11,2,5,6), Det(31,2,5,6)));
            second["transform"] = new JObject { ["affine_2x3"] = new JArray(1,0,10,0,1,0) };
            Check(new BBoxIoUDedup(1).Process(Images(mat), new JArray(first,second)).ResultList.Sum(o => o["sample_results"].Count()) == 2, "shared inverse");
            Check(new BBoxIoUDedup(1).Process(null, new JArray(first,second)).ResultList.Sum(o => o["sample_results"].Count()) == 4, "strict fallback");
        }

        private static void SmoothMasks(Mat image)
        {
            using (var store = new FlowMaskStore())
            {
                var ctx = new ExecutionContext { Masks = store, OwnsResults = false };
                var mask = new Mat(24, 24, MatType.CV_8UC1, Scalar.Black);
                Cv2.Circle(mask, new Point(12, 12), 10, Scalar.White, -1);
                Cv2.Circle(mask, new Point(12, 12), 3, Scalar.Black, -1);
                var det = Det(10, 5, 24, 24);
                det["_mask_id"] = store.AddBinary(mask);
                det["area"] = det["mask_area"] = Cv2.CountNonZero(mask);
                var samples = new JArray();
                for (int i = 0; i < 32; i++) samples.Add(det);
                samples[1]["polygon"] = JArray.Parse("[[12,7],[30,7],[30,25],[12,25]]");
                samples[2]["poly"] = new JArray { samples[1]["polygon"] };
                var blank = Det(0, 0, 4, 4);
                blank["_mask_id"] = store.AddBinary(new Mat(4, 4, MatType.CV_8UC1, Scalar.Black));
                samples.Add(blank);
                var input = new JArray(Entry(samples));
                var before = input.DeepClone();
                var images = Images(image);
                var actual = new ContourSmooth(1, context: ctx).Process(images, input).ResultList;
                var output = actual[0]["sample_results"];
                Check(JToken.DeepEquals(before, input) && !ReferenceEquals(actual[0], input[0]) &&
                    !ReferenceEquals(output[0], samples[0]) && !mask.IsDisposed, "shared smooth input");
                Check(JToken.DeepEquals(output[32], blank) && (int)output[0]["_mask_id"] != (int)det["_mask_id"] &&
                    output[0]["mask_rle"] == null && store.Read((JObject)output[0]) != null, "native smooth output");
                var encoded = (JArray)input.DeepClone();
                FlowMaskStore.Normalize(encoded, store);
                FlowMaskStore.Normalize(actual, store);
                Check(JToken.DeepEquals(actual, new ContourSmooth(1).Process(images, encoded).ResultList), "native vs RLE");
                var one = new JArray(Entry(new JArray(encoded[0]["sample_results"][0])));
                Check(JToken.DeepEquals(output[0], new ContourSmooth(1).Process(images, one).ResultList[0]["sample_results"][0]),
                    "serial vs parallel smooth");
                foreach (var threshold in new[] { 0, 254, 255 })
                {
                    var options = new Dictionary<string, object> { ["mask_threshold"] = threshold };
                    var edge = new ContourSmooth(1, properties: options, context: ctx).Process(images, input).ResultList;
                    FlowMaskStore.Normalize(edge, store);
                    Check(JToken.DeepEquals(edge[0]["sample_results"][0], threshold == 255 ?
                        encoded[0]["sample_results"][0] : output[0]), "binary mask threshold");
                }
                ctx.OwnsResults = true;
                var owned = new ContourSmooth(1, context: ctx).Process(images, input).ResultList;
                Check(ReferenceEquals(owned[0]["sample_results"][0], det), "exclusive smooth reuse");
                FlowMaskStore.Normalize(owned, store);
                Check(JToken.DeepEquals(owned, actual), "exclusive smooth result");
            }
        }

        private static void NativeBatch(Mat image)
        {
            const string input = "input/image";
            var original = ModuleRegistry.Get(input);
            try
            {
                ModuleRegistry.Register(input, typeof(Source));
                using (var graph = new FlowGraphModel())
                {
                    var nodes = new[] { Node(0, input), Node(1, "features/contour_smooth", 0),
                        Node(2, "output/return_json", 1), Node(3, "output/return_json", 1) };
                    graph.LoadFromRoot(new JObject { ["nodes"] = JArray.FromObject(nodes) }, 0, null);
                    var batch = new List<Mat> { image, image };
                    var expected = graph.InferInternal(batch, null).Item1;
                    var result = graph.InferBatch(batch);
                    var lazy = (Lazy<string>)typeof(Utils.CSharpResult).GetField("jsonStorage",
                        BindingFlags.Instance | BindingFlags.NonPublic).GetValue(result);
                    Check(!lazy.IsValueCreated && result.SampleResults.Count == 2 &&
                        result.SampleResults[0].Results.Count == 1, "native batch deduplication");
                    using (var actual = result.SampleResults[0].Results[0].Mask)
                    using (var decoded = MaskRleUtils.MaskInfoToMat(expected["result_list"][0]["result_list"][0]["mask_rle"]))
                    {
                        Check(!actual.IsDisposed && !actual.Empty() && Cv2.Norm(decoded, actual, NormTypes.INF) == 0, "output pixels");
                        Check(result.JsonText == expected.ToString(Formatting.None) &&
                            !result.JsonText.Contains("_native_mask_id"), "lazy batch JSON");
                    }
                    var late = graph.InferBatch(new List<Mat> { image });
                    var text = graph.InferInternal(new List<Mat> { image }, null).Item1.ToString(Formatting.None);
                    var released = late.SampleResults[0].Results[0].Mask;
                    released.SetTo(Scalar.Black);
                    released.Dispose();
                    released.Dispose();
                    System.Threading.Tasks.Parallel.For(0, 16, i =>
                        Check(late.JsonText == text, "lazy JSON must preserve the original mask"));
                    var concurrent = graph.InferBatch(new List<Mat> { image });
                    System.Threading.Tasks.Parallel.Invoke(
                        () => concurrent.SampleResults[0].Results[0].Mask.Dispose(),
                        () => Check(concurrent.JsonText == text, "concurrent dispose and JSON"));
                }
            }
            finally { ModuleRegistry.Register(input, original); }
        }

        private static void NativeMaskOwnership(Mat image)
        {
            using (var graph = new FlowGraphModel())
            using (var store = new FlowMaskStore())
            {
                var mask = new Mat(3, 5, MatType.CV_8UC1, Scalar.Black);
                mask.Set(0, 1, (byte)255);
                var det = Det(10, 12, 5, 3);
                det["_mask_id"] = store.AddBinary(mask);
                det["extra_info"] = new JObject { ["v"] = 1 };
                var rotated = (JObject)det.DeepClone();
                rotated["bbox"] = new JArray(10, 12, 5, 3, 0.1);
                var entry = new JArray(Entry(new JArray(det, rotated)));
                var before = entry.DeepClone();
                var state = new TransformationState(image.Width, image.Height,
                    affine2x3: new double[] { -1, 0, image.Width, 0, 1, 0 });
                var images = new List<ModuleImage> { new ModuleImage(image, image, state, 0) };
                JArray Collect(bool keep, bool poly = false)
                {
                    var ctx = new ExecutionContext { Masks = store, KeepNativeOutputMasks = keep };
                    ctx.Set("return_json_emit_poly", poly);
                    new ReturnJson(1, context: ctx).Process(images, entry);
                    var rows = new List<JArray> { new JArray() };
                    FlowGraphModel.AggregateFrontendResults(ctx, rows, null, keep ? store : null);
                    return rows[0];
                }
                var native = Collect(true);
                var expected = Collect(false);
                Check(JToken.DeepEquals(entry, before) && native.All(t => (int)t["_native_mask_id"] > 0 &&
                    t["mask_rle"] == null), "read-only native mapping");
                var converted = graph.ConvertFlowResultsToCSharp(native, true, null, store);
                try { Check(converted.JsonText == expected.ToString(Formatting.None), "mapped and mirrored native masks"); }
                finally { DetModel.DisposeSampleMasks(converted.SampleResults[0]); }

                var withPoly = Collect(true, true);
                Check(withPoly.All(t => t["_native_mask_id"] != null), "polygon requests retain native masks");
                var polyResult = graph.ConvertFlowResultsToCSharp(withPoly, true, null, store);
                try { Check(polyResult.JsonText == Collect(false, true).ToString(Formatting.None), "polygon and mask JSON"); }
                finally { DetModel.DisposeSampleMasks(polyResult.SampleResults[0]); }

                var first = Det(0, 0, 5, 3);
                first["_native_mask_id"] = (int)det["_mask_id"];
                var second = (JObject)first.DeepClone();
                second["score"] = 0.5;
                var other = (JObject)first.DeepClone();
                other["_native_mask_id"] = store.AddBinary(new Mat(3, 5, MatType.CV_8UC1, Scalar.White));
                var list = FlowGraphModel.DistinctResults(new JArray(first, second, other), store);
                var result = graph.ConvertFlowResultsToCSharp(list, true, null, store);
                var objects = result.SampleResults[0].Results;
                try
                {
                    Check(store.TakeOrClone(-1, true) == null && store.TakeOrClone(int.MaxValue, false) == null &&
                        store.TakeOrClone((int)det["_mask_id"], true) == null, "invalid and transferred masks");
                    Check(objects.Count == 3 && !ReferenceEquals(objects[0].Mask, mask) &&
                        ReferenceEquals(objects[1].Mask, mask) && Cv2.CountNonZero(objects[2].Mask) == 15, "mask identity");
                    objects[0].Mask.Dispose();
                    Check(!mask.IsDisposed && Cv2.CountNonZero(mask) == 1, "independent duplicate references");
                }
                finally { DetModel.DisposeSampleMasks(result.SampleResults[0]); }
            }
        }
        private static void ImageOnly(Mat image)
        {
            var crop = Node(2, "pre_process/image_generation", 1);
            ((JArray)crop["outputs"])[1]["links"] = new JArray();
            var plan = GraphExecutor.Compile(new List<Dictionary<string, object>> {
                Node(0, "source"), Node(1, "post_process/sliding_merge", 0), crop });
            Check(!plan.Nodes[1].DownstreamConsumersNeedMask && !plan.Nodes[2].HasResultOutputConsumer, "unused outputs");
            var session = new GraphExecutionSession(plan);
            session.Modules[0] = new Source(image);
            GraphExecutor.RunCompiled(plan, session, new ExecutionContext(), false);
            var channel = session.NodeOutputs[2].Main;
            using (var actual = channel.ImageList.Single().ImageObject)
            using (var expected = new Mat(image, new Rect(0, 0, 8, 8)))
                Check(channel.ResultList.Count == 0 && Cv2.Norm(expected, actual, NormTypes.INF) == 0, "image-only crop");
        }

        private static void RestoreBatch()
        {
            using (var parent = new Mat(4, 8, MatType.CV_8UC1, Scalar.All(23)))
            using (var roi = new Mat(parent, new Rect(2, 1, 4, 2)))
            {
                roi.SetTo(Scalar.White);
                Check(FixedStretchResizeSpec.ClassifyMask(roi) == FixedStretchResizeSpec.MaskValues.Binary, "strided mask");
                roi.Set(1, 3, (byte)1);
                Check(FixedStretchResizeSpec.ClassifyMask(roi) == FixedStretchResizeSpec.MaskValues.Gray, "mixed 1 and 255");
                roi.SetTo(Scalar.All(1));
                Check(FixedStretchResizeSpec.ClassifyMask(roi) == FixedStretchResizeSpec.MaskValues.Unit, "unit mask");
            }
            var spec = new FixedStretchResizeSpec { Channels = 1, Target = new Size(4, 4) };
            using (var a = new Mat(4, 8, MatType.CV_8UC1, Scalar.Black))
            using (var b = new Mat(4, 12, MatType.CV_8UC1, Scalar.White))
            {
                var inputs = new List<Mat> { a, b, a, b };
                var results = new Utils.CSharpSampleResult[4].ToList();
                var restored = new bool[4];
                int calls = 0, owner = Environment.CurrentManagedThreadId;
                try
                {
                    DetModel.RunBucket(spec, inputs, new List<int> { 0, 1, 2, 3 }, 4, true, (chunk, retry) =>
                    {
                        calls++;
                        Check(owner == Environment.CurrentManagedThreadId &&
                            (retry ? chunk.Count == 1 && chunk[0] == b : chunk.All(m => m.Size() == spec.Target)), "batch and retry");
                        var shared = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> {
                            new Utils.CSharpObjectResult(0, "a", 1, 2, new List<double> { 1, 1, 2, 1 }, true,
                                new Mat(1, 2, MatType.CV_8UC1, Scalar.White), true) });
                        return Enumerable.Repeat(shared, chunk.Count).ToList();
                    }, results, k => k == 1, restored);
                    Check(calls == 2 && restored.SequenceEqual(new[] { true, false, true, true }) &&
                        results.Select(s => s.Results[0].Mask.Cols).SequenceEqual(new[] { 4, 2, 4, 6 }), "parallel mask restore");
                }
                finally { foreach (var sample in results) DetModel.DisposeSampleMasks(sample); }
            }
        }
        internal static int Run()
        {
            using (var mat = new Mat(317, 509, MatType.CV_8UC3))
            {
                Cv2.Randu(mat, Scalar.All(0), Scalar.All(255));
                ShiftedBatch(mat);
                Grid(mat, 32, .2);
                Grid(mat, 900, .2);
                Grid(mat, 300, .9999);
                Classification();
                Ownership(mat);
                RoundFour(mat);
                InstanceMaskRequests(mat);
                Branches(mat);
                Crops(mat);
                CropFailure(mat);
                Masks(mat);
                SmoothMasks(mat);
                NativeBatch(mat);
                NativeMaskOwnership(mat);
                ImageOnly(mat);
                RestoreBatch();
                Graph(mat);
            }
            Results();
            Console.WriteLine("flow-overhead-selftest passed");
            return 0;
        }
    }
}
