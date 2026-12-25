using System;
using System.Configuration;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using dlcv_infer_csharp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DlcvCSharpTest
{
    internal static class Demo2UiSelfTest
    {
        private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.NonPublic;

        internal static int Run(string[] args)
        {
            try
            {
                if (args.Length == 3 && string.Equals(args[1], "--geometry-selftest", StringComparison.Ordinal))
                {
                    return RunGeometrySelfTest(args[2]);
                }
                if (args.Length != 2)
                    throw new ArgumentException("用法: demo2-ui-selftest <配置JSON>");
                var config = JObject.Parse(File.ReadAllText(Path.GetFullPath(args[1]), Encoding.UTF8));
                JToken workspaceLimit = config["workspaceLimit"];
                int limit;
                if (workspaceLimit != null && (workspaceLimit.Type != JTokenType.Integer ||
                    !int.TryParse(workspaceLimit.ToString(Formatting.None), out limit) || limit < 1 || limit > 32))
                    throw new ArgumentException("workspaceLimit 需要1到32的整数");
                foreach (string key in new[] { "demo2Exe", "extractModel", "componentModel", "icModel", "noCadModel", "image", "output" })
                {
                    string path = config.Value<string>(key);
                    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                        throw new ArgumentException(key + " 需要绝对路径");
                    config[key] = Path.GetFullPath(path);
                    if (key != "output" && !File.Exists(path))
                        throw new FileNotFoundException("输入文件不存在", path);
                }
                string output = config.Value<string>("output");
                if (File.Exists(output) || File.Exists(output + ".log"))
                    throw new IOException("输出文件已存在: " + output);
                if (new[] { "demo2Exe", "extractModel", "componentModel", "icModel", "noCadModel", "image" }
                    .Select(key => config.Value<string>(key)).Concat(new[] { Path.GetFullPath(args[1]) })
                    .Any(input => string.Equals(input, output, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(input, output + ".log", StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("输出路径与输入重复");
                string directory = Path.GetDirectoryName(output);
                for (var parent = new DirectoryInfo(directory); parent != null; parent = parent.Parent)
                    if (parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("输出目录经过重解析点: " + parent.FullName);
                Directory.CreateDirectory(directory);
                int exitCode = 1;
                var thread = new Thread(() => exitCode = RunWindow(config));
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                thread.Join();
                return exitCode;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static int RunGeometrySelfTest(string demo2ExePath)
        {
            const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            Action<bool, string> check = (cond, msg) =>
            {
                if (!cond) throw new InvalidOperationException(msg);
            };
            Func<double, double, double, bool> near = (a, b, tol) => Math.Abs(a - b) <= tol;

            string fullPath = Path.GetFullPath(demo2ExePath);
            if (!File.Exists(fullPath)) throw new FileNotFoundException("Demo2 程序集不存在", fullPath);
            Assembly assembly = Assembly.LoadFrom(fullPath);
            Type mergeType = assembly.GetType("DlcvDemo2.ExtractMergeUtils", true);
            Type detType = assembly.GetType("DlcvDemo2.ExtractDetection", true);
            Type geomType = assembly.GetType("DlcvDemo2.DetectionGeometryUtils", true);

            MethodInfo getAabb = mergeType.GetMethod("GetAabbFromObject", staticFlags);
            MethodInfo touchesEdge = mergeType.GetMethod("TouchesInternalWindowEdge", staticFlags);
            MethodInfo mergeResults = mergeType.GetMethod("MergeExtractResults", staticFlags);
            MethodInfo computeExpand = geomType.GetMethod("ComputeCropExpand", staticFlags);
            MethodInfo computeRemAngle = geomType.GetMethod("ComputeRemainingRightAngle", staticFlags);
            MethodInfo tryRotCrop = geomType.GetMethod("TryBuildRotatedCrop", staticFlags, null,
                new[] { typeof(OpenCvSharp.Mat), typeof(Utils.CSharpObjectResult), typeof(double), typeof(double), typeof(OpenCvSharp.Mat).MakeByRefType(), typeof(double[]).MakeByRefType() }, null);
            MethodInfo rotRight = geomType.GetMethod("RotateRoiByRightAngle", staticFlags);
            MethodInfo buildRightAffine = geomType.GetMethod("BuildRightAngleAffine", staticFlags);
            MethodInfo invertAffine = geomType.GetMethod("InvertAffine2x3", staticFlags);
            MethodInfo composeAffine = geomType.GetMethod("ComposeAffine", staticFlags);
            MethodInfo applyAffine = geomType.GetMethod("ApplyAffine", staticFlags);
            MethodInfo tryMapFull = geomType.GetMethod("TryMapObjectToFull", staticFlags);

            // 1. 旋转框真实外接矩形
            var vertIc = new Utils.CSharpObjectResult(
                0, "IC0", 0.96f, 0f, new System.Collections.Generic.List<double> { 6000.0, 2500.0, 980.0, 440.0 },
                false, new OpenCvSharp.Mat(), true, true, (float)(Math.PI / 2.0));
            var aabb = (OpenCvSharp.Rect2d)getAabb.Invoke(null, new object[] { vertIc });
            check(near(aabb.Width, 440.0, 0.5) && near(aabb.Height, 980.0, 0.5), "C# 90度旋转框外接矩形宽高错误");

            // 2. 防链式吞并：14 个竖向旋转 IC
            Type listType = typeof(System.Collections.Generic.List<>).MakeGenericType(detType);
            object detList = Activator.CreateInstance(listType);
            MethodInfo addMethod = listType.GetMethod("Add");
            for (int i = 0; i < 14; i++)
            {
                double cx = 4000.0 + i * 406.0;
                float ang = (float)((i % 2 == 0) ? (Math.PI / 2.0) : (-Math.PI / 2.0));
                var obj = new Utils.CSharpObjectResult(
                    0, "IC0", 0.96f, 0f, new System.Collections.Generic.List<double> { cx, 2545.0, 980.0, 440.0 },
                    false, new OpenCvSharp.Mat(), true, true, ang);
                object item = Activator.CreateInstance(detType);
                detType.GetProperty("ObjectResult").SetValue(item, obj);
                detType.GetProperty("MergeAabb").SetValue(item, getAabb.Invoke(null, new object[] { obj }));
                detType.GetProperty("Order").SetValue(item, i);
                detType.GetProperty("TouchesInternalWindowEdge").SetValue(item, false);
                addMethod.Invoke(detList, new[] { item });
            }
            var merged14 = (System.Collections.ICollection)mergeResults.Invoke(null, new[] { detList });
            check(merged14.Count == 14, "C# 相邻竖向旋转目标不应被链式吞并: " + merged14.Count);

            // 3. 跨角度去重 + 截断窄条抑制
            var winA = new OpenCvSharp.Rect(4608, 1536, 2560, 2560);
            var winB = new OpenCvSharp.Rect(6144, 1536, 2560, 2560);
            object cutList = Activator.CreateInstance(listType);
            Action<Utils.CSharpObjectResult, OpenCvSharp.Rect, int> pushCut = (obj, win, ord) =>
            {
                var box = (OpenCvSharp.Rect2d)getAabb.Invoke(null, new object[] { obj });
                bool cut = (bool)touchesEdge.Invoke(null, new object[] { box, win, 10617, 8867, 6.0 });
                object item = Activator.CreateInstance(detType);
                detType.GetProperty("ObjectResult").SetValue(item, obj);
                detType.GetProperty("MergeAabb").SetValue(item, box);
                detType.GetProperty("Order").SetValue(item, ord);
                detType.GetProperty("TouchesInternalWindowEdge").SetValue(item, cut);
                addMethod.Invoke(cutList, new[] { item });
            };
            pushCut(new Utils.CSharpObjectResult(0, "IC270", 0.92f, 0f, new System.Collections.Generic.List<double> { 6230, 2545, 170, 950 }, false, new OpenCvSharp.Mat(), true, true, 0f), winB, 0);
            pushCut(new Utils.CSharpObjectResult(0, "IC0", 0.96f, 0f, new System.Collections.Generic.List<double> { 6235, 2545, 440, 1020 }, false, new OpenCvSharp.Mat(), true, true, 0f), winA, 1);
            pushCut(new Utils.CSharpObjectResult(0, "IC270", 0.95f, 0f, new System.Collections.Generic.List<double> { 6236, 2546, 1018, 438 }, false, new OpenCvSharp.Mat(), true, true, (float)(Math.PI / 2.0)), winA, 2);
            var mergedCut = (System.Collections.IList)mergeResults.Invoke(null, new[] { cutList });
            check(mergedCut.Count == 1, "C# 跨角度与截断窄条应合并为1条: " + mergedCut.Count);
            var repObj = (Utils.CSharpObjectResult)detType.GetProperty("ObjectResult").GetValue(mergedCut[0]);
            check(repObj.CategoryName == "IC0", "C# 合并代表应保留未截断完整目标");

            // 4. 外扩 + 防双重旋转 + 往返逆映射
            object[] expArgs = { 100.0, 500.0, 0.0, 0.0 };
            computeExpand.Invoke(null, expArgs);
            check(near((double)expArgs[2], 10.0, 1e-6) && near((double)expArgs[3], 32.0, 1e-6), "C# 外扩比例/上限错误");
            var rot90 = new Utils.CSharpObjectResult(0, "IC0", 0.96f, 0f, new System.Collections.Generic.List<double> { 500, 400, 200, 100 }, false, new OpenCvSharp.Mat(), true, true, (float)(Math.PI / 2.0));
            check((int)computeRemAngle.Invoke(null, new object[] { 0, true, rot90 }) == 270, "C# 补转角度错误");
            using (var canvas = new OpenCvSharp.Mat(900, 1000, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.All(0)))
            {
                object[] cropArgs = { canvas, rot90, 20.0, 10.0, null, null };
                check((bool)tryRotCrop.Invoke(null, cropArgs), "C# 旋转裁图失败");
                using (var roi = (OpenCvSharp.Mat)cropArgs[4])
                {
                    var fullToCrop = (double[])cropArgs[5];
                    check(roi.Cols == 240 && roi.Rows == 120, "C# 外扩后裁图尺寸错误");
                    int rem = (int)computeRemAngle.Invoke(null, new object[] { 0, true, rot90 });
                    using (var norm = (OpenCvSharp.Mat)rotRight.Invoke(null, new object[] { roi, rem }))
                    {
                        check(norm.Cols == 120 && norm.Rows == 240, "C# 纠偏后尺寸错误");
                        object[] raArgs = { roi.Cols, roi.Rows, rem, 0, 0 };
                        var cropToNorm = (double[])buildRightAffine.Invoke(null, raArgs);
                        var fullToNorm = (double[])composeAffine.Invoke(null, new object[] { cropToNorm, fullToCrop });
                        var normToFull = (double[])composeAffine.Invoke(null, new object[] { invertAffine.Invoke(null, new object[] { fullToCrop }), invertAffine.Invoke(null, new object[] { cropToNorm }) });
                        var origPt = new OpenCvSharp.Point2d(520.0, 360.0);
                        var normPt = (OpenCvSharp.Point2d)applyAffine.Invoke(null, new object[] { fullToNorm, origPt });
                        var localBox = new Utils.CSharpObjectResult(0, "pin", 0.9f, 400f, new System.Collections.Generic.List<double> { normPt.X - 10, normPt.Y - 10, 20, 20 }, false, new OpenCvSharp.Mat(), true, false, -100f);
                        object[] mapArgs = { localBox, normToFull, default(Utils.CSharpObjectResult) };
                        check((bool)tryMapFull.Invoke(null, mapArgs), "C# 回映射失败");
                        var mapped = (Utils.CSharpObjectResult)mapArgs[2];
                        check(near(mapped.Bbox[0] + mapped.Bbox[2] / 2.0, origPt.X, 1e-3) && near(mapped.Bbox[1] + mapped.Bbox[3] / 2.0, origPt.Y, 1e-3), "C# 回映射坐标偏移");
                    }
                }
            }
            Console.WriteLine("C# 测试程序2合并与裁图几何自测通过");
            return 0;
        }

        private static int RunWindow(JObject config)
        {
            string output = config.Value<string>("output");
            var report = new JObject
            {
                ["status"] = "started",
                ["pid"] = Process.GetCurrentProcess().Id,
                ["inputs"] = config.DeepClone()
            };
            int exitCode = 1;
            using (var timeout = new System.Threading.Timer(state =>
            {
                File.WriteAllText(output, new JObject { ["status"] = "failed", ["error"] = "界面验证超过600秒" }.ToString(), new UTF8Encoding(false));
                Environment.Exit(1);
            }, null, 600000, Timeout.Infinite))
            {
                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Assembly assembly = Assembly.LoadFrom(config.Value<string>("demo2Exe"));
                    string actualAssembly = Path.GetFullPath(assembly.Location);
                    report["actual_demo_assembly"] = actualAssembly;
                    if (!string.Equals(actualAssembly, config.Value<string>("demo2Exe"), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("实际加载的 Demo2 程序集与输入路径不同: " + actualAssembly);
                    IsolateSettings(assembly);
                    Type formType = assembly.GetType("DlcvDemo2.Form1", true);
                    using (var window = (Form)Activator.CreateInstance(formType))
                    {
                        window.ClientSize = new System.Drawing.Size(1396, 1433);
                        window.StartPosition = FormStartPosition.CenterScreen;
                        window.Shown += async (sender, args) =>
                        {
                            try
                            {
                                string[] keys = { "extractModel", "componentModel", "icModel", "noCadModel", "image" };
                                string[] fields = { "txtExtractModelPath", "txtComponentModelPath", "txtIcModelPath", "txtNoCadModelPath", "txtImagePath" };
                                for (int index = 0; index < keys.Length; index++)
                                    ((TextBox)ReadField(window, fields[index])).Text = config.Value<string>(keys[index]);
                                formType.GetField("imagePath", InstanceFields).SetValue(window, config.Value<string>("image"));
                                foreach (string field in new[] { "numWindowWidth", "numWindowHeight", "numOverlapX", "numOverlapY" })
                                    ((NumericUpDown)ReadField(window, field)).Value = field.StartsWith("numWindow") ? 2560 : 1024;
                                object imageViewer = ReadField(window, "imagePanel1");
                                imageViewer.GetType().GetProperty("ShowLabelText").SetValue(imageViewer, false);

                                if (config["workspaceLimit"] != null)
                                {
                                    int workspaceLimit = config.Value<int>("workspaceLimit");
                                    report["workspace_limit"] = workspaceLimit;
                                    int status = await Task.Run(() => Utils.SetTrtWorkspaceLimit(workspaceLimit));
                                    if (status != 0)
                                        throw new InvalidOperationException("工作空间上限设置失败，返回值: " + status);
                                }
                                ((Button)ReadField(window, "btnLoadAllModels")).PerformClick();
                                await WaitUntilIdle(window, "isModelLoading");
                                using (var process = Process.GetCurrentProcess())
                                    report["native_modules"] = new JArray(process.Modules.Cast<ProcessModule>()
                                        .Where(module => string.Equals(module.ModuleName, "dlcv_infer.dll", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(module.ModuleName, "dlcv_infer_v.dll", StringComparison.OrdinalIgnoreCase))
                                        .Select(module => module.FileName));
                                string loadLog = ((RichTextBox)ReadField(window, "richTextBox1")).Text;
                                report["load_log"] = loadLog;
                                foreach (string field in new[] { "extractModel", "componentDetectModel", "icDetectModel", "noCadDetectModel" })
                                    if (ReadField(window, field) == null)
                                        throw new InvalidOperationException("模型加载失败: " + loadLog);

                                ((Button)ReadField(window, "btnInfer")).PerformClick();
                                await WaitUntilIdle(window, "isInferenceRunning");
                                string text = ((RichTextBox)ReadField(window, "richTextBox1")).Text;
                                File.WriteAllText(output + ".log", loadLog + Environment.NewLine + text, new UTF8Encoding(false));
                                if (((ProgressBar)ReadField(window, "progressBarInference")).Value != 100 || text.Contains("推理失败"))
                                    throw new InvalidOperationException("实际按钮推理失败: " + text);
                                foreach (string name in new[] { "滑窗数量", "元件提取模型合并后目标数", "元件检测模型结果数", "IC检测模型结果数", "最终结果数" })
                                {
                                    Match match = Regex.Match(text, Regex.Escape(name) + @":\s*(\d+)");
                                    if (!match.Success || int.Parse(match.Groups[1].Value) <= 0)
                                        throw new InvalidOperationException("推理结果缺少有效数量: " + name);
                                    report[name] = int.Parse(match.Groups[1].Value);
                                }
                                object viewer = ReadField(window, "imagePanel1");
                                object displayed = viewer.GetType().GetField("currentResults").GetValue(viewer);
                                if (displayed == null)
                                    throw new InvalidOperationException("正式图像控件没有结果");
                                var result = (Utils.CSharpResult)displayed;
                                report["objects"] = new JArray(result.SampleResults.SelectMany(sample => sample.Results).Select(item => new JObject
                                {
                                    ["category_name"] = item.CategoryName, ["score"] = item.Score,
                                    ["bbox"] = item.Bbox == null ? null : new JArray(item.Bbox),
                                    ["angle"] = item.Angle, ["extra_info"] = item.ExtraInfo?.DeepClone()
                                }));
                                if (report["objects"].Count() != report.Value<int>("最终结果数"))
                                    throw new InvalidOperationException("图像控件结果数与日志不同");
                                report["result_log"] = text;
                                report["status"] = "passed";
                                window.Text = "C#测试程序2 - 已完成";
                                window.Refresh();
                                report["window_title"] = window.Text;
                                File.WriteAllText(output, report.ToString(Formatting.Indented), new UTF8Encoding(false));
                                timeout.Change(Timeout.Infinite, Timeout.Infinite);
                                exitCode = 0;
                            }
                            catch (Exception error)
                            {
                                report["status"] = "failed";
                                report["error"] = error.ToString();
                                File.WriteAllText(output, report.ToString(Formatting.Indented), new UTF8Encoding(false));
                                Environment.Exit(1);
                            }
                        };
                        Application.Run(window);
                    }
                }
                catch (Exception error)
                {
                    report["status"] = "failed";
                    report["error"] = error.ToString();
                    File.WriteAllText(output, report.ToString(Formatting.Indented), new UTF8Encoding(false));
                }
            }
            return exitCode;
        }

        private static async Task WaitUntilIdle(Form window, string field)
        {
            await Task.Delay(100);
            while ((bool)ReadField(window, field))
                await Task.Delay(100);
        }

        private static object ReadField(object instance, string name)
        {
            return instance.GetType().GetField(name, InstanceFields).GetValue(instance);
        }

        private static void IsolateSettings(Assembly assembly)
        {
            var settings = (ApplicationSettingsBase)assembly.GetType("DlcvDemo2.Properties.Settings", true)
                .GetProperty("Default", BindingFlags.Public | BindingFlags.Static).GetValue(null);
            var provider = new MemorySettingsProvider();
            provider.Initialize("Demo2TestSettings", null);
            settings.Providers.Clear();
            settings.Providers.Add(provider);
            foreach (SettingsProperty property in settings.Properties)
                property.Provider = provider;
            settings.Reload();
        }

        private sealed class MemorySettingsProvider : SettingsProvider
        {
            public override string ApplicationName { get; set; } = "Demo2UiSelfTest";

            public override SettingsPropertyValueCollection GetPropertyValues(SettingsContext context, SettingsPropertyCollection properties)
            {
                var values = new SettingsPropertyValueCollection();
                foreach (SettingsProperty property in properties)
                    values.Add(new SettingsPropertyValue(property) { SerializedValue = property.DefaultValue, IsDirty = false });
                return values;
            }

            public override void SetPropertyValues(SettingsContext context, SettingsPropertyValueCollection values)
            {
            }
        }
    }
}
