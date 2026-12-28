using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DLCV;
using DlcvModules;
using dlcv_infer_csharp;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using Size = System.Drawing.Size;

namespace DlcvCSharpTest
{
    internal static class ImageViewerSelfTest
    {
        public static int Run()
        {
            int failures = 0;
            Action<string, Action> check = (name, test) =>
            {
                try { test(); Console.WriteLine("PASS " + name); }
                catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex.Message); }
            };

            check("标签字体使用 Pixel 单位", () =>
            {
                using (var font = ImageViewer.CreateLabelFont(24f))
                {
                    if (font.Unit != GraphicsUnit.Pixel)
                    {
                        throw new InvalidOperationException("期望 GraphicsUnit.Pixel，实际=" + font.Unit);
                    }
                }
            });

            check("竖向与倾斜旋转框标签位于旋转角点 minY 上方", () =>
            {
                // 竖向旋转框：中心 (400, 400)，w=300, h=40, angle=90° => 旋转后角点 Y 范围 [250, 550]
                var verticalCorners = new[]
                {
                    new PointF(380f, 250f),
                    new PointF(420f, 250f),
                    new PointF(420f, 550f),
                    new PointF(380f, 550f)
                };
                var textSize = new SizeF(120f, 28f);
                PointF loc = ImageViewer.ComputeRotatedLabelLocation(verticalCorners, textSize);
                if (Math.Abs(loc.X - (400f - 60f)) > 0.01f)
                {
                    throw new InvalidOperationException("竖向框标签 X 偏移，实际=" + loc.X);
                }
                if (loc.Y + textSize.Height > 250f)
                {
                    throw new InvalidOperationException($"竖向框标签落入框内: textBottom={loc.Y + textSize.Height}, minY=250");
                }
            });

            check("CreateVisualizationBitmap 渲染旋转框标签与 LabelFontScale 生效", () =>
            {
                // 在 800x800 白色背景上放置一个中心 (400, 400)、宽 300、高 40、旋转 90° 的框
                var obj = new Utils.CSharpObjectResult
                {
                    CategoryId = 0,
                    CategoryName = "QR_CODE",
                    Score = 0.99f,
                    WithBbox = true,
                    Bbox = new List<double> { 400.0, 400.0, 300.0, 40.0 },
                    WithAngle = true,
                    Angle = (float)(Math.PI / 2.0),
                    WithMask = false
                };
                var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { obj });
                var result = new Utils.CSharpResult(new List<Utils.CSharpSampleResult> { sample });

                using (var bg = new Bitmap(800, 800))
                using (var viewer = new ImageViewer())
                {
                    using (var g = Graphics.FromImage(bg)) g.Clear(Color.White);
                    viewer.Size = new Size(800, 800);
                    viewer.UpdateImageAndResult(bg, result);

                    using (var vis1 = viewer.CreateVisualizationBitmap())
                    {
                        // 旋转后顶端 minY = 250，标签应在 Y ≈ [218, 248] 之间，且中心 (400, 400) 应仍为白色（不被标签遮挡）
                        Color centerPixel = vis1.GetPixel(400, 400);
                        if (centerPixel.R < 240 || centerPixel.G < 240 || centerPixel.B < 240)
                        {
                            throw new InvalidOperationException("旋转框中心被标签遮挡: " + centerPixel);
                        }
                        bool foundLabelAbove = false;
                        for (int y = 210; y < 249; y++)
                        {
                            Color p = vis1.GetPixel(400, y);
                            if (p.R < 200 || p.G < 200 || p.B < 200)
                            {
                                foundLabelAbove = true;
                                break;
                            }
                        }
                        if (!foundLabelAbove)
                        {
                            throw new InvalidOperationException("旋转框 minY=250 上方未绘制标签");
                        }
                    }

                    // 测试 LabelFontScale 边界与生效
                    viewer.LabelFontScale = 2.0f;
                    if (Math.Abs(viewer.LabelFontScale - 2.0f) > 1e-4f)
                    {
                        throw new InvalidOperationException("LabelFontScale 未更新");
                    }
                    viewer.LabelFontScale = 1.0f;
                }
            });

            check("黑底完全不透明，后绘制的边框不会穿过标签", () =>
            {
                using (var viewer = new TestViewer())
                using (var layer = new Bitmap(600, 400))
                using (var graphics = Graphics.FromImage(layer))
                using (var args = new PaintEventArgs(graphics, viewer.ClientRectangle))
                {
                    viewer.LoadBoxes(Box("OK", 100, 120, 260), Box("NG", 80, 108, 200));
                    viewer.DrawResults(args);
                    var background = layer.GetPixel(101, 105);
                    if (background.A != 255 || background.R != 0 || background.G != 0 || background.B != 0)
                        throw new InvalidOperationException($"标签背景应为不透明黑色，实际为 {background}");
                    if (layer.GetPixel(90, 108).R < 220 || layer.GetPixel(101, 108).ToArgb() != Color.Black.ToArgb())
                        throw new InvalidOperationException("边框未被标签覆盖");
                }
            });

            check("仅单击标签循环置顶，屏幕与导出顺序一致", () =>
            {
                using (var viewer = new TestViewer())
                {
                    viewer.LoadOverlappingLabels();
                    viewer.ClickAt(160, 170);
                    using (var screen = viewer.Frame()) ExpectTopColor(screen, false);
                    viewer.ClickAt(126, 106);
                    using (var export = viewer.CreateVisualizationBitmap()) ExpectTopColor(export, true);
                    using (var screen = viewer.Frame()) ExpectTopColor(screen, true);
                    viewer.ClickAt(126, 106);
                    using (var screen = viewer.Frame()) ExpectTopColor(screen, false);
                }
            });

            check("左键位移超过四像素不置顶，换图、更新和清空结果重置顺序", () =>
            {
                using (var viewer = new TestViewer())
                {
                    viewer.LoadOverlappingLabels();
                    viewer.ClickAt(126, 106, 5);
                    using (var screen = viewer.Frame()) ExpectTopColor(screen, false);
                    viewer.ClickAt(126, 106, 4);
                    using (var screen = viewer.Frame()) ExpectTopColor(screen, true);
                    var result = viewer.currentResults;
                    viewer.UpdateResults(result.Value);
                    using (var screen = viewer.Frame()) ExpectTopColor(screen, false);
                    viewer.ClickAt(126, 106);
                    using (var image = new Bitmap(600, 400))
                    {
                        using (var g = Graphics.FromImage(image)) g.Clear(Color.White);
                        viewer.UpdateImage(image);
                    }
                    using (var screen = viewer.Frame()) ExpectTopColor(screen, false);
                    viewer.ClickAt(126, 106);
                    viewer.ClearResults();
                    using (var screen = viewer.Frame())
                        if (screen.GetPixel(101, 105).ToArgb() == Color.Black.ToArgb())
                            throw new InvalidOperationException("清空后仍有标签");
                }
            });

            check("缩小显示时导出不改变屏幕命中区域", () =>
            {
                using (var viewer = new TestViewer { Size = new Size(300, 200) })
                {
                    viewer.LoadOverlappingLabels();
                    using (var output = viewer.CreateVisualizationBitmap()) ExpectTopColor(output, false);
                    viewer.ClickAt(60, 35);
                    using (var output = viewer.CreateVisualizationBitmap()) ExpectTopColor(output, true);
                }
            });

            check("B 切换边界框并保留 Mask 和标签", () =>
            {
                using (var bg = new Bitmap(300, 300))
                using (var mask = new OpenCvSharp.Mat(100, 100, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.All(255)))
                using (var viewer = new TestViewer { Size = bg.Size })
                {
                    using (var g = Graphics.FromImage(bg)) g.Clear(Color.White);
                    var obj = new Utils.CSharpObjectResult(0, "defect", 0.95f, 10000,
                        new List<double> { 100, 100, 100, 100 }, true, mask, withBbox: true);
                    var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { obj });
                    viewer.UpdateImageAndResult(bg, new Utils.CSharpResult(new List<Utils.CSharpSampleResult> { sample }));
                    foreach (var (key, visible) in new[] { (Keys.None, true), (Keys.B, false),
                        (Keys.Control | Keys.B, false), (Keys.B, true) })
                    {
                        if (key != Keys.None) viewer.Press(key);
                        using (var frame = viewer.CreateVisualizationBitmap())
                        {
                            bool red = frame.GetPixel(150, 100).ToArgb() == Color.Red.ToArgb();
                            if (viewer.ShowBbox != visible || red != visible)
                                throw new InvalidOperationException($"{key} 后红框显示状态应为 {visible}");
                            Color inner = frame.GetPixel(150, 150);
                            if (inner.G <= inner.R || inner.G <= inner.B || frame.GetPixel(110, 90).G > 200)
                                throw new InvalidOperationException("绿色 Mask 或标签消失");
                        }
                    }
                }
            });

            check("隐藏旋转框后仍按中心绘制局部掩膜，全图掩膜保持原位", () =>
            {
                using (var bg = new Bitmap(400, 400))
                using (var viewer = new TestViewer { Size = bg.Size })
                {
                    using (var g = Graphics.FromImage(bg)) g.Clear(Color.White);
                    viewer.Press(Keys.B);
                    foreach (var (width, height, angle, x, y) in new[] {
                        (100, 40, 0f, 140, 200),
                        (100, 40, (float)(Math.PI / 2), 200, 140),
                        (400, 400, (float)(Math.PI / 2), 30, 30) })
                    using (var mask = new OpenCvSharp.Mat(height, width, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.Black))
                    {
                        using (var left = new OpenCvSharp.Mat(mask, new OpenCvSharp.Rect(0, 0, width / 2, height)))
                            left.SetTo(OpenCvSharp.Scalar.White);
                        var obj = new Utils.CSharpObjectResult(0, "rot", 0.96f, 8000,
                            new List<double> { 200, 200, 200, 80 }, true, mask, withBbox: true, withAngle: true, angle: angle);
                        var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { obj });
                        viewer.UpdateImageAndResult(bg, new Utils.CSharpResult(new List<Utils.CSharpSampleResult> { sample }));
                        using (var frame = viewer.CreateVisualizationBitmap())
                        {
                            Color fg = frame.GetPixel(x, y);
                            Color background = frame.GetPixel(400 - x, 400 - y);
                            if (fg.G <= fg.R || fg.G <= fg.B || background.R < 240 || background.B < 240)
                                throw new InvalidOperationException($"掩膜位置错误，宽度 {width}，角度 {angle}");
                        }
                    }
                }
            });

            check("MinScale 按控件短边 0.1 倍计算，缩至下限后边界正常", () =>
            {
                using (var bg = new Bitmap(1000, 800))
                using (var viewer = new TestViewer { Size = new Size(400, 300) })
                {
                    using (var g = Graphics.FromImage(bg)) g.Clear(Color.White);
                    viewer.UpdateImage(bg);
                    float expectedMinScale = (300f * 0.1f) / 1000f;
                    if (Math.Abs(viewer.MinScale - expectedMinScale) >= 1e-5f)
                        throw new InvalidOperationException($"MinScale 应为 {expectedMinScale}，实际={viewer.MinScale}");
                    viewer.ZoomOutRepeatedly(60);
                    using (var frame = viewer.Frame())
                    {
                        if (frame.Width != 400 || frame.Height != 300)
                            throw new InvalidOperationException("缩至下限后渲染尺寸异常");
                    }
                }
            });

            check("空图和空路径拒绝 JPEG 导出", () =>
            {
                using (var viewer = new TestViewer())
                {
                    try { viewer.EncodeVisualizationJpeg(); throw new Exception("无图导出未报错"); }
                    catch (InvalidOperationException) { }
                    try { viewer.SaveVisualizationJpeg(" "); throw new Exception("空路径未报错"); }
                    catch (ArgumentException) { }
                }
            });

            check("先压缩底图到 80 再叠加，按 95 4:4:4 写出且不改原图", () =>
            {
                const int width = 321, height = 240;
                var raw = new byte[width * height * 3];
                new Random(12345).NextBytes(raw);
                var before = (byte[])raw.Clone();
                var pin = GCHandle.Alloc(raw, GCHandleType.Pinned);
                try
                {
                    using (var source = Mat.FromPixelData(height, width, MatType.CV_8UC3, pin.AddrOfPinnedObject()))
                    using (var viewer = new TestViewer())
                    {
                        viewer.LoadBoxes(Box("NG_TEXT", 120, 160, 60));
                        viewer.UpdateImage(source);
                        var actual = viewer.EncodeVisualizationJpeg();
                        using (var decoded = DecodeBase(source))
                            viewer.UpdateImage(decoded);
                        using (var overlay = viewer.CreateVisualizationBitmap())
                        using (var expected = ReadBitmap(overlay))
                            AssertJpeg(actual, expected);
                        using (var result = Cv2.ImDecode(actual, ImreadModes.Color))
                        {
                            int red = 0;
                            for (int y = 120; y < 160; y++)
                            for (int x = 120; x < 280; x++)
                            {
                                var p = result.At<Vec3b>(y, x);
                                if (p.Item2 >= 200 && p.Item1 <= 60 && p.Item0 <= 60) red++;
                            }
                            if (red < 30) throw new InvalidOperationException("红字清晰像素过少");
                        }
                    }
                }
                finally
                {
                    pin.Free();
                }
                if (!raw.SequenceEqual(before)) throw new InvalidOperationException("输入 Mat 被修改");
            });

            check("灰度、彩色和半透明位图导出保持原绘制效果", () =>
            {
                foreach (var format in new[] { PixelFormat.Format8bppIndexed, PixelFormat.Format24bppRgb, PixelFormat.Format32bppArgb })
                using (var bmp = new Bitmap(161, 120, format))
                using (var viewer = new TestViewer())
                {
                    if (format == PixelFormat.Format8bppIndexed)
                    {
                        var palette = bmp.Palette;
                        palette.Entries[0] = Color.Gray;
                        bmp.Palette = palette;
                    }
                    else
                    {
                        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.FromArgb(100, 200, 120, 40));
                    }
                    var before = bmp.GetPixel(10, 10);
                    viewer.UpdateImage(bmp);
                    using (var rendered = viewer.CreateVisualizationBitmap())
                    using (var bgr = ReadBitmap(rendered))
                    using (var expected = DecodeBase(bgr))
                        AssertJpeg(viewer.EncodeVisualizationJpeg(), expected);
                    if (bmp.GetPixel(10, 10) != before) throw new InvalidOperationException("输入位图被修改");
                }
            });

            check("可视化保存与流程 JPG、JPEG、PNG 写盘", () =>
            {
                string dir = Path.Combine(Path.GetTempPath(), "OpenIVS-VisJpeg-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                try
                {
                    using (var viewer = new TestViewer())
                    {
                        viewer.LoadOverlappingLabels();
                        string path = Path.Combine(dir, "vis.jpg");
                        viewer.SaveVisualizationJpeg(path);
                        if (!File.ReadAllBytes(path).SequenceEqual(viewer.EncodeVisualizationJpeg()))
                            throw new InvalidOperationException("保存内容与编码结果不一致");
                    }
                    foreach (var fmt in new[] { "jpg", "JPEG", "png" })
                    foreach (var type in new[] { MatType.CV_8UC1, MatType.CV_8UC3, MatType.CV_8UC4 })
                    using (var img = new Mat(64, 65, type, new Scalar(255, 40, 10, 128)))
                    using (var expected = new Mat(64, 65, MatType.CV_8UC3, img.Channels() == 1 ? Scalar.All(255) : new Scalar(10, 40, 255)))
                    {
                        string suffix = "_" + img.Channels();
                        var saver = new SaveImage(1, "save", new Dictionary<string, object>
                        {
                            { "save_path", dir }, { "suffix", suffix }, { "format", fmt }
                        });
                        var wrapped = new ModuleImage(img, img, new TransformationState(img.Width, img.Height));
                        saver.Process(new List<ModuleImage> { wrapped }, new JArray(new JObject { ["filename"] = "sample.png" }));
                        var bytes = File.ReadAllBytes(Path.Combine(dir, "sample" + suffix + "." + fmt));
                        if (fmt != "png") AssertJpeg(bytes, expected);
                        else if (!bytes.SequenceEqual(expected.ImEncode(".png")))
                            throw new InvalidOperationException("PNG 内容不一致");
                    }
                }
                finally
                {
                    Directory.Delete(dir, true);
                }
            });

            return failures == 0 ? 0 : 1;
        }

        private static Mat DecodeBase(Mat source)
        {
            Cv2.ImEncode(".jpg", source, out var first, new[] { (int)ImwriteFlags.JpegQuality, 80 });
            return Cv2.ImDecode(first, ImreadModes.Color);
        }

        private static Mat ReadBitmap(Bitmap bitmap)
        {
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, ImageFormat.Png);
                return Cv2.ImDecode(stream.ToArray(), ImreadModes.Color);
            }
        }

        private static void AssertJpeg(byte[] actual, Mat expected)
        {
            Cv2.ImEncode(".jpg", expected, out var reference, new[] { (int)ImwriteFlags.JpegQuality, 95, 7, 0x111111 });
            if (!actual.SequenceEqual(reference)) throw new InvalidOperationException("JPEG 与质量 95 的参考编码不一致");
            // OpenCV 基线 JPEG 的 SOF0 包含三个分量，各分量的水平和垂直采样因子均为 1。
            for (int i = 2; i <= actual.Length - 4 && actual[i] == 0xff;)
            {
                int length = (actual[i + 2] << 8) | actual[i + 3];
                if (length < 2 || length > actual.Length - i - 2 || actual[i + 1] == 0xda) break;
                if (actual[i + 1] == 0xc0)
                {
                    if (length == 17 && actual[i + 9] == 3 &&
                        actual[i + 11] == 0x11 && actual[i + 14] == 0x11 && actual[i + 17] == 0x11) return;
                    break;
                }
                i += 2 + length;
            }
            throw new InvalidOperationException("JPEG 不符合 4:4:4 采样");
        }

        private static void ExpectTopColor(Bitmap frame, bool green)
        {
            int textPixels = 0;
            for (int y = 96; y < 116; y++)
            for (int x = 104; x < 150; x++)
            {
                var pixel = frame.GetPixel(x, y);
                if (green ? pixel.R > pixel.G : pixel.G > pixel.R)
                    throw new InvalidOperationException("顶层文字颜色错误或透出下层文字");
                if (pixel.R != pixel.G) textPixels++;
            }
            if (textPixels == 0) throw new InvalidOperationException("未找到标签文字");
        }

        private static Utils.CSharpObjectResult Box(string name, double x, double y, double size)
        {
            return new Utils.CSharpObjectResult
            {
                CategoryName = name, Score = 0.95f, WithBbox = true,
                Bbox = new List<double> { x, y, size, size }
            };
        }

        private sealed class TestViewer : ImageViewer
        {
            public TestViewer() { Size = new Size(600, 400); }

            public void Press(Keys key) => OnKeyDown(new KeyEventArgs(key));

            public void ZoomOutRepeatedly(int steps)
            {
                for (int i = 0; i < steps; i++)
                    OnMouseWheel(new MouseEventArgs(MouseButtons.None, 0, Width / 2, Height / 2, -120));
            }

            public void LoadOverlappingLabels()
            {
                LoadBoxes(Box("OK", 100, 120, 100), Box("NG", 100, 120, 230));
            }

            public void LoadBoxes(params Utils.CSharpObjectResult[] boxes)
            {
                var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult>(boxes));
                using (var bg = new Bitmap(600, 400))
                {
                    using (var g = Graphics.FromImage(bg)) g.Clear(Color.White);
                    UpdateImageAndResult(bg, new Utils.CSharpResult(new List<Utils.CSharpSampleResult> { sample }));
                }
                using (Frame()) { }
            }

            public Bitmap Frame()
            {
                var frame = new Bitmap(Width, Height);
                try
                {
                    DrawToBitmap(frame, ClientRectangle);
                    return frame;
                }
                catch
                {
                    frame.Dispose();
                    throw;
                }
            }

            public void ClickAt(int x, int y, int dx = 0)
            {
                OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, x, y, 0));
                var release = new MouseEventArgs(MouseButtons.Left, 1, x + dx, y, 0);
                if (dx != 0) OnMouseMove(release);
                OnMouseUp(release);
            }
        }
    }
}
