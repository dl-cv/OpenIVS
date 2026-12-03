using System;
using System.Collections.Generic;
using System.Reflection;
using dlcv_infer_csharp;
using DlcvModules;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class ReturnJsonRBoxSelfTest
    {
        public static int Run()
        {
            int failures = 0;
            Action<string, Action> check = (name, test) =>
            {
                try { test(); Console.WriteLine("PASS " + name); }
                catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex.Message); }
            };
            using (var image = new Mat(150, 200, MatType.CV_8UC3, Scalar.Black))
            {
                var images = new List<ModuleImage> { new ModuleImage(image, image,
                    new TransformationState(200, 150, affine2x3: new double[] { 0, 2, 10, -2, 0, 90 }), 0) };
                foreach (bool fallback in new[] { false, true })
                {
                    foreach (bool packed in new[] { true, false })
                    {
                        check("旋转平移缩放 " + (packed ? "五项框" : "四项框+angle") + " fallback=" + fallback, () =>
                        {
                            var det = Detection(new JArray(30, 50, 40, 20), true, 0);
                            if (packed) ((JArray)det["bbox"]).Add(0);
                            var input = Entries(det, fallback ? 7 : 0);
                            var before = input.DeepClone();
                            var result = Output(images, input);
                            Require(result["metadata"].Value<bool>("is_rotated"), "旋转框被识别为水平框");
                            var box = (JArray)result["bbox"];
                            Require(box.Count == 5, "缺少旋转角");
                            double[] expected = { 20, 10, 20, 10, Math.PI / 2 };
                            for (int i = 0; i < expected.Length; i++) Near(box[i].Value<double>(), expected[i]);
                            Require(JToken.DeepEquals(before, input), "修改了上游框");
                            CheckStructured(result);
                        });
                    }
                }
                foreach (var flags in new[] { Tuple.Create(false, 0.4), Tuple.Create(true, -100.0) })
                    check("水平框保留 with_angle=" + flags.Item1 + " angle=" + flags.Item2, () =>
                    {
                        var result = Output(images, Entries(Detection(new JArray(30, 50, 40, 20), flags.Item1, flags.Item2)));
                        Require(!result["metadata"].Value<bool>("is_rotated"), "水平框被误判");
                        Require(JToken.DeepEquals(result["bbox"], new JArray(10, 10, 20, 30)), "水平框映射改变");
                    });
                check("空值 with_angle/angle 保持水平框", () =>
                {
                    var detNullWithAngle = Detection(new JArray(30, 50, 40, 20), false, 0.4);
                    detNullWithAngle["with_angle"] = JValue.CreateNull();
                    detNullWithAngle["angle"] = JValue.CreateNull();
                    var res1 = Output(images, Entries(detNullWithAngle));
                    Require(!res1["metadata"].Value<bool>("is_rotated"), "null with_angle 误判为旋转框");
                    Require(JToken.DeepEquals(res1["bbox"], new JArray(10, 10, 20, 30)), "null with_angle 映射改变");

                    var detNullAngle = Detection(new JArray(30, 50, 40, 20), true, 0.4);
                    detNullAngle["angle"] = JValue.CreateNull();
                    var res2 = Output(images, Entries(detNullAngle));
                    Require(!res2["metadata"].Value<bool>("is_rotated"), "null angle 误判为旋转框");
                    Require(JToken.DeepEquals(res2["bbox"], new JArray(10, 10, 20, 30)), "null angle 映射改变");
                });
                check("裁图到输出恢复原图旋转框", () =>
                {
                    var original = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(200, 150), 0) };
                    var entries = Entries(Detection(new JArray(100, 80, 40, 20), true, -Math.PI / 4));
                    var cropped = new ImageGeneration(1).Process(original, entries);
                    try
                    {
                        Require(cropped.ImageList.Count == 1, "裁图数量错误");
                        var result = Output(cropped.ImageList, cropped.ResultList);
                        Require(result["metadata"].Value<bool>("is_rotated"), "裁图结果丢失旋转框");
                        var box = (JArray)result["bbox"];
                        Near(box[0].Value<double>(), 100, 0.001);
                        Near(box[1].Value<double>(), 80, 0.001);
                        var actualCorners = Corners(box);
                        foreach (var expected in Corners(new JArray(100, 80, 40, 20, -Math.PI / 4)))
                        {
                            double distance = double.MaxValue;
                            foreach (var actual in actualCorners)
                                distance = Math.Min(distance, Math.Sqrt(Math.Pow(actual.X - expected.X, 2) + Math.Pow(actual.Y - expected.Y, 2)));
                            Require(distance < 0.001, "旋转框顶点偏移 " + distance);
                        }
                        CheckStructured(result);
                    }
                    finally { foreach (var crop in cropped.ImageList) crop.ImageObject.Dispose(); }
                });

                foreach (int rotDeg in new[] { 0, 90, 180, 270 })
                {
                    check($"ImageGeneration->ImageRotateByClassification({rotDeg}度)->ReturnJson 四元旋转框一致性", () =>
                    {
                        double cx = 110.0, cy = 75.0, rw = 60.0, rh = 24.0, rAngle = -Math.PI / 6.0;
                        var original = new List<ModuleImage> { new ModuleImage(image, image, new TransformationState(200, 150), 0) };
                        var det = Detection(new JArray(cx, cy, rw, rh), true, rAngle);
                        var cropped = new ImageGeneration(1).Process(original, Entries(det));
                        try
                        {
                            Require(cropped.ImageList.Count == 1, "裁图数量错误");
                            string clsLabel = rotDeg == 0 ? "0" : rotDeg.ToString();
                            var clsResults = new JArray(new JObject
                            {
                                ["type"] = "local",
                                ["index"] = 0,
                                ["origin_index"] = 0,
                                ["transform"] = cropped.ResultList[0]["transform"],
                                ["sample_results"] = new JArray(new JObject
                                {
                                    ["category_name"] = clsLabel,
                                    ["category_id"] = 0,
                                    ["score"] = 0.99,
                                    ["with_bbox"] = false
                                })
                            });
                            var rotNode = new ImageRotateByClassification(
                                2,
                                properties: new Dictionary<string, object>
                                {
                                    ["rotate90_labels"] = new List<string> { "90" },
                                    ["rotate180_labels"] = new List<string> { "180" },
                                    ["rotate270_labels"] = new List<string> { "270" },
                                    ["rotate_affine_img"] = true
                                });
                            rotNode.ExtraInputsIn.Add(new ModuleChannel(new List<ModuleImage>(), clsResults, null));
                            var rotated = rotNode.Process(cropped.ImageList, cropped.ResultList);
                            try
                            {
                                Require(rotated.ImageList.Count == 1, "旋转后图像数量错误");
                                var rotatedDet = (JObject)rotated.ResultList[0]["sample_results"][0];
                                Require(rotatedDet["with_angle"]?.Value<bool>() == true, "旋转后丢失 with_angle=true");
                                int boxCount = ((JArray)rotatedDet["bbox"]).Count;
                                Require(rotDeg == 0 ? (boxCount == 4 || boxCount == 5) : boxCount == 5, "旋转后 bbox 维度异常: " + boxCount);

                                var result = Output(rotated.ImageList, rotated.ResultList);
                                Require(result["metadata"].Value<bool>("is_rotated"), "ReturnJson 丢失旋转标志");
                                var box = (JArray)result["bbox"];
                                Near(box[0].Value<double>(), cx, 0.05);
                                Near(box[1].Value<double>(), cy, 0.05);
                                var actualCorners = Corners(box);
                                foreach (var expected in Corners(new JArray(cx, cy, rw, rh, rAngle)))
                                {
                                    double distance = double.MaxValue;
                                    foreach (var actual in actualCorners)
                                        distance = Math.Min(distance, Math.Sqrt(Math.Pow(actual.X - expected.X, 2) + Math.Pow(actual.Y - expected.Y, 2)));
                                    Require(distance < 0.05, $"旋转{rotDeg}度后顶点偏移 {distance}");
                                }
                                CheckStructured(result);
                            }
                            finally
                            {
                                foreach (var img in rotated.ImageList)
                                {
                                    if (!cropped.ImageList.Contains(img)) img.ImageObject.Dispose();
                                }
                            }
                        }
                        finally { foreach (var crop in cropped.ImageList) crop.ImageObject.Dispose(); }
                    });
                }

                check("RBoxCorrection->ReturnJson 四元旋转框一致性", () =>
                {
                    double cx = 100.0, cy = 75.0, rw = 60.0, rh = 24.0, rAngle = Math.PI / 6.0;
                    var state = new TransformationState(200, 150, affine2x3: new double[] { 0, 1, 0, -1, 0, 200 });
                    var rotatedInput = new List<ModuleImage> { new ModuleImage(image, image, state, 0) };
                    var entry = new JObject
                    {
                        ["type"] = "local",
                        ["index"] = 0,
                        ["origin_index"] = 0,
                        ["transform"] = JObject.FromObject(state.ToDict()),
                        ["sample_results"] = new JArray(Detection(new JArray(cx, cy, rw, rh), true, rAngle))
                    };
                    var corrNode = new RBoxCorrection(2);
                    var corrected = corrNode.Process(rotatedInput, new JArray(entry));
                    try
                    {
                        var corrDet = (JObject)corrected.ResultList[0]["sample_results"][0];
                        Require(corrDet["with_angle"]?.Value<bool>() == true, "RBoxCorrection 后丢失 with_angle=true");
                        Require(((JArray)corrDet["bbox"]).Count == 5, "RBoxCorrection 后 bbox 应为 5 元");
                        var result = Output(corrected.ImageList, corrected.ResultList);
                        Require(result["metadata"].Value<bool>("is_rotated"), "RBoxCorrection->ReturnJson 丢失旋转标志");
                        CheckStructured(result);
                    }
                    finally
                    {
                        foreach (var img in corrected.ImageList)
                        {
                            if (!rotatedInput.Contains(img)) img.ImageObject.Dispose();
                        }
                    }
                });
            }
            return failures == 0 ? 0 : 1;
        }

        private static JObject Detection(JArray box, bool withAngle, double angle) => new JObject
        {
            ["bbox"] = box, ["with_bbox"] = true, ["with_angle"] = withAngle, ["angle"] = angle,
            ["category_name"] = "315", ["category_id"] = 2, ["score"] = 0.9
        };

        private static JArray Entries(JObject det, int index = 0) => new JArray(new JObject
        {
            ["type"] = "local", ["index"] = index, ["origin_index"] = 0, ["sample_results"] = new JArray(det)
        });

        private static JObject Output(List<ModuleImage> images, JArray entries)
        {
            var context = new DlcvModules.ExecutionContext();
            new ReturnJson(2, context: context).Process(images, entries);
            var last = JObject.FromObject(context.Get<Dictionary<string, object>>("frontend_json")["last"]);
            return (JObject)last["by_image"][0]["results"][0];
        }

        private static void CheckStructured(JObject result)
        {
            using (var model = new FlowGraphModel())
            {
                var objects = new List<Utils.CSharpObjectResult>();
                typeof(FlowGraphModel).GetMethod("ParseNewFormatEntry", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(model, new object[] { result, objects, false });
                try
                {
                    Require(objects.Count == 1 && objects[0].WithAngle, "结构化结果丢失旋转标志");
                    Near(objects[0].Angle, result["bbox"][4].Value<double>(), 0.000001);
                    Require(objects[0].CategoryName == "315", "角度标签改变");
                }
                finally { foreach (var obj in objects) obj.Mask?.Dispose(); }
            }
        }

        private static List<Point2d> Corners(JArray box)
        {
            double angle = box[4].Value<double>(), c = Math.Cos(angle), s = Math.Sin(angle);
            var points = new List<Point2d>();
            foreach (int x in new[] { -1, 1 }) foreach (int y in new[] { -1, 1 })
            {
                double dx = x * box[2].Value<double>() / 2, dy = y * box[3].Value<double>() / 2;
                points.Add(new Point2d(box[0].Value<double>() + c * dx - s * dy, box[1].Value<double>() + s * dx + c * dy));
            }
            return points;
        }

        private static void Near(double actual, double expected, double tolerance = 1e-8) =>
            Require(Math.Abs(actual - expected) < tolerance, "实际=" + actual + " 预期=" + expected);
        private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    }
}
