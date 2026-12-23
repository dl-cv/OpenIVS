using System;
using System.Collections.Generic;
using System.IO;
using DlcvModules;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class ImageAngleSelfTest
    {
        private static bool JsonClose(JToken a, JToken b, double tol = 1e-9)
        {
            if (a == null || b == null) return a == b;
            if ((a.Type == JTokenType.Float || a.Type == JTokenType.Integer) &&
                (b.Type == JTokenType.Float || b.Type == JTokenType.Integer))
                return Math.Abs(a.Value<double>() - b.Value<double>()) <= tol;
            if (a.Type != b.Type) return false;
            if (a is JObject oa && b is JObject ob)
            {
                if (oa.Count != ob.Count) return false;
                foreach (var prop in oa.Properties())
                {
                    if (!ob.TryGetValue(prop.Name, out JToken bv) || !JsonClose(prop.Value, bv, tol))
                        return false;
                }
                return true;
            }
            if (a is JArray aa && b is JArray ab)
            {
                if (aa.Count != ab.Count) return false;
                for (int i = 0; i < aa.Count; i++)
                    if (!JsonClose(aa[i], ab[i], tol)) return false;
                return true;
            }
            return JToken.DeepEquals(a, b);
        }

        public static int Run(string[] args)
        {
            if (args.Length != 2) throw new ArgumentException("image-angle-selftest <cases.json>");
            new GraphExecutor(new List<Dictionary<string, object>>());
            var type = ModuleRegistry.Get("post_process/image_angle");
            if (type == null) throw new Exception("image_angle not registered");
            using (var mat = new Mat(4, 5, MatType.CV_8UC3, Scalar.All(7)))
            {
                foreach (JObject test in JArray.Parse(File.ReadAllText(args[1])))
                {
                    var images = new List<ModuleImage>();
                    foreach (var matrix in (JArray)test["matrices"])
                        images.Add(new ModuleImage(mat, mat, new TransformationState(5, 4, affine2x3:
                            matrix.Type == JTokenType.Null ? null : matrix.ToObject<double[]>()), 7));
                    var module = (BaseModule)Activator.CreateInstance(type, 1, null, test["properties"].ToObject<Dictionary<string, object>>(), null);
                    var input = (JArray)test["input"];
                    var original = input.DeepClone();
                    for (int run = 0; run < 2; run++)
                    {
                        ModuleIO output = null;
                        bool rejected = false;
                        try { output = module.Process(images, input); }
                        catch (ArgumentException) { rejected = true; }
                        if (rejected != (test.Value<bool?>("error") ?? false)) throw new Exception(test["name"] + " rejection mismatch");
                        if (!rejected && (!JsonClose(output.ResultList, test["expected"]) || !ReferenceEquals(output.ImageList, images)))
                            throw new Exception(test["name"] + " output mismatch: " + output.ResultList);
                        if (!JToken.DeepEquals(input, original) || mat.At<Vec3b>(0, 0).Item0 != 7) throw new Exception("upstream mutated");
                    }
                    Console.WriteLine("PASS " + test["name"]);
                }

                // Verify CrossModelLabelMerge propagates angle_snap_delta_rad and avoids double-snapping.
                try
                {
                    double r1 = Math.PI / 180.0;
                    var ctx = new ExecutionContext();
                    var img = new ModuleImage(mat, mat, new TransformationState(5, 4, affine2x3: new[] { Math.Cos(r1), Math.Sin(r1), 0, -Math.Sin(r1), Math.Cos(r1), 0 }), 7);
                    FlowIndex.GetFlowRelations(ctx).RegisterImages(new List<ModuleImage> { img });
                    var kindIn = new JArray { FlowIndex.MakeLocalResult(img, new JArray { new JObject { ["category_name"] = "A", ["bbox"] = new JArray(100.0, 50.0, 200.0, 80.0, r1) } }, index: 0) };
                    var angMod = (BaseModule)Activator.CreateInstance(type, 1, null, new Dictionary<string, object> { ["snap_threshold"] = 3.0 }, ctx);
                    var angOut = angMod.Process(new List<ModuleImage> { img }, kindIn);
                    var mergeType = ModuleRegistry.Get("post_process/cross_model_label_merge");
                    var merger = (BaseModule)Activator.CreateInstance(mergeType, 2, null, new Dictionary<string, object> { ["fixed_text"] = "" }, ctx);
                    merger.ExtraInputsIn.Add(new ModuleChannel(angOut.ImageList, angOut.ResultList));
                    var merged = merger.Process(new List<ModuleImage> { img }, kindIn);
                    var det = (JObject)((JArray)((JObject)merged.ResultList[0])["sample_results"])[0];
                    double expW = 200.0 * Math.Cos(r1) + 80.0 * Math.Sin(r1);
                    double expH = 200.0 * Math.Sin(r1) + 80.0 * Math.Cos(r1);
                    if ((string)det["category_name"] != "A0" ||
                        Math.Abs(det["bbox"][0].Value<double>() - 100.0) > 1e-9 ||
                        Math.Abs(det["bbox"][1].Value<double>() - 50.0) > 1e-9 ||
                        Math.Abs(det["bbox"][2].Value<double>() - expW) > 1e-9 ||
                        Math.Abs(det["bbox"][3].Value<double>() - expH) > 1e-9 ||
                        Math.Abs(det["bbox"][4].Value<double>()) > 1e-9)
                        throw new Exception("cross-model merge snap bbox mismatch: " + det);
                    var merger2 = (BaseModule)Activator.CreateInstance(mergeType, 3, null, new Dictionary<string, object> { ["fixed_text"] = "" }, ctx);
                    merger2.ExtraInputsIn.Add(new ModuleChannel(angOut.ImageList, angOut.ResultList));
                    var merged2 = merger2.Process(merged.ImageList, merged.ResultList);
                    var det2 = (JObject)((JArray)((JObject)merged2.ResultList[0])["sample_results"])[0];
                    if (!JsonClose(det["bbox"], det2["bbox"]))
                        throw new Exception("cross-model merge double-snapped bbox");
                    Console.WriteLine("PASS cross-model-merge-snap-bbox");

                    // Verify non-zero-origin 4-element local [x, y, w, h] promotes to 5-element rotated bbox through merge.
                    var kind4 = new JArray { FlowIndex.MakeLocalResult(img, new JArray { new JObject { ["category_name"] = "B", ["bbox"] = new JArray(10.0, 20.0, 50.0, 60.0), ["with_angle"] = false, ["angle"] = -100.0 } }, index: 0) };
                    var merged4 = merger.Process(new List<ModuleImage> { img }, kind4);
                    var det4 = (JObject)((JArray)((JObject)merged4.ResultList[0])["sample_results"])[0];
                    double expW4 = 50.0 * Math.Cos(r1) + 60.0 * Math.Sin(r1);
                    double expH4 = 50.0 * Math.Sin(r1) + 60.0 * Math.Cos(r1);
                    if ((string)det4["category_name"] != "B0" ||
                        ((JArray)det4["bbox"]).Count != 5 ||
                        Math.Abs(det4["bbox"][0].Value<double>() - 35.0) > 1e-9 ||
                        Math.Abs(det4["bbox"][1].Value<double>() - 50.0) > 1e-9 ||
                        Math.Abs(det4["bbox"][2].Value<double>() - expW4) > 1e-9 ||
                        Math.Abs(det4["bbox"][3].Value<double>() - expH4) > 1e-9 ||
                        Math.Abs(det4["bbox"][4].Value<double>() - (-r1)) > 1e-9 ||
                        det4["with_angle"]?.Value<bool>() != true ||
                        Math.Abs(det4["angle"].Value<double>() - (-r1)) > 1e-9)
                        throw new Exception("cross-model merge snap 4-elem bbox mismatch: " + det4);
                    Console.WriteLine("PASS cross-model-merge-snap-xywh");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("FAIL cross-model-merge-snap-bbox: " + ex.GetType().Name + ": " + ex.Message);
                    return 1;
                }
            }
            return 0;
        }
    }
}
