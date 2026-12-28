using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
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
                using (var bmp = new Bitmap(800, 800))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                }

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

            check("SaveVisualizationJpeg 输出 80+95 4:4:4 且红字清晰、原图不变、异常无泄漏", () =>
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "OpenIVS-VisJpegTest-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                try
                {
                    // 1) 空图像与空路径异常路径
                    using (var emptyViewer = new TestViewer())
                    {
                        bool threwEmpty = false;
                        try { emptyViewer.EncodeVisualizationJpeg(); }
                        catch (InvalidOperationException) { threwEmpty = true; }
                        if (!threwEmpty) throw new InvalidOperationException("无图导出应抛出 InvalidOperationException");

                        bool threwPath = false;
                        try { emptyViewer.SaveVisualizationJpeg(" "); }
                        catch (ArgumentException) { threwPath = true; }
                        if (!threwPath) throw new InvalidOperationException("空路径应抛出 ArgumentException");
                    }

                    // 2) 高频噪声底图：80+95 4:4:4 体积严格小于单次 95 4:4:4，且 SOF0 三分量采样因子均为 0x11
                    int w = 640, h = 480;
                    using (var noiseMat = new Mat(h, w, MatType.CV_8UC3))
                    {
                        var rng = new Random(12345);
                        var raw = new byte[w * h * 3];
                        rng.NextBytes(raw);
                        System.Runtime.InteropServices.Marshal.Copy(raw, 0, noiseMat.Data, raw.Length);
                        Color sampleBefore;
                        using (var noiseBmp = CreateBitmapFromMat(noiseMat))
                        {
                            sampleBefore = noiseBmp.GetPixel(100, 100);
                            using (var viewer = new TestViewer { Size = new Size(w, h) })
                            {
                                var obj = new Utils.CSharpObjectResult(0, "NG_TEXT", 0.99f, 10000,
                                    new List<double> { 120, 160, 200, 120 }, false, null, withBbox: true);
                                var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { obj });
                                viewer.UpdateImageAndResult(noiseBmp, new Utils.CSharpResult(new List<Utils.CSharpSampleResult> { sample }));

                                byte[] twoStageBytes = viewer.EncodeVisualizationJpeg();
                                AssertJpeg444(twoStageBytes, "ImageViewer.EncodeVisualizationJpeg");

                                string savePath = Path.Combine(tempDir, "noise_vis.jpg");
                                viewer.SaveVisualizationJpeg(savePath);
                                AssertJpeg444(File.ReadAllBytes(savePath), "ImageViewer.SaveVisualizationJpeg");

                                // 单次 95 4:4:4 对比
                                using (var visBmp = viewer.CreateVisualizationBitmap())
                                using (var visMat = CreateBgrMatFromBitmap24(visBmp))
                                {
                                    byte[] single95Bytes;
                                    Cv2.ImEncode(".jpg", visMat, out single95Bytes, new[] { (int)ImwriteFlags.JpegQuality, 95, 7, 0x111111 });
                                    AssertJpeg444(single95Bytes, "single-pass 95 4:4:4");
                                    if (twoStageBytes.Length >= single95Bytes.Length)
                                        throw new InvalidOperationException($"期望 80+95 4:4:4 体积({twoStageBytes.Length}) < 单次 95 4:4:4({single95Bytes.Length})");
                                }

                                // 校验红字边缘清晰（黑底区域存在强纯红像素）
                                using (var decoded = Cv2.ImDecode(twoStageBytes, ImreadModes.Color))
                                {
                                    int crispRedPixels = 0;
                                    for (int y = 120; y < 160; y++)
                                    for (int x = 120; x < 280; x++)
                                    {
                                        var p = decoded.At<Vec3b>(y, x);
                                        if (p.Item2 >= 200 && p.Item1 <= 60 && p.Item0 <= 60) crispRedPixels++;
                                    }
                                    if (crispRedPixels < 30)
                                        throw new InvalidOperationException($"红字清晰像素过少: {crispRedPixels}");
                                }
                            }
                            if (noiseBmp.GetPixel(100, 100) != sampleBefore)
                                throw new InvalidOperationException("调用后输入 Bitmap 像素被修改");
                        }
                    }

                    // 3) 兼容 1/3/4 通道输入且原图不变
                    foreach (var matType in new[] { MatType.CV_8UC1, MatType.CV_8UC3, MatType.CV_8UC4 })
                    using (var mat = new Mat(120, 160, matType, matType == MatType.CV_8UC1 ? Scalar.All(128) : new Scalar(40, 120, 200, 255)))
                    using (var bmp = CreateBitmapFromMat(mat))
                    using (var viewer = new TestViewer { Size = new Size(160, 120) })
                    {
                        var before = bmp.GetPixel(10, 10);
                        viewer.UpdateImage(bmp);
                        AssertJpeg444(viewer.EncodeVisualizationJpeg(), "channel=" + mat.Channels());
                        if (bmp.GetPixel(10, 10) != before)
                            throw new InvalidOperationException($"通道 {mat.Channels()} 原图像素被修改");
                    }

                    // 4) flow output/save_image 在 format=jpg/jpeg 时输出 4:4:4
                    foreach (var fmt in new[] { "jpg", "JPEG", "png" })
                    {
                        var props = new Dictionary<string, object>
                        {
                            { "save_path", tempDir },
                            { "suffix", "_flow_" + fmt.ToLowerInvariant() },
                            { "format", fmt }
                        };
                        var saver = new SaveImage(1, "save", props);
                        using (var img = new Mat(64, 64, MatType.CV_8UC3, new Scalar(255, 0, 0)))
                        {
                            var wrapped = new ModuleImage(img, img, new TransformationState(img.Width, img.Height));
                            var res = new JArray(new JObject { ["filename"] = "sample.png" });
                            saver.Process(new List<ModuleImage> { wrapped }, res);
                        }
                        string outPath = Path.Combine(tempDir, "sample_flow_" + fmt.ToLowerInvariant() + "." + fmt);
                        if (!File.Exists(outPath))
                            throw new InvalidOperationException("SaveImage 未写出文件: " + outPath);
                        byte[] bytes = File.ReadAllBytes(outPath);
                        if (fmt.Equals("png", StringComparison.OrdinalIgnoreCase))
                        {
                            if (bytes.Length < 8 || bytes[0] != 0x89 || bytes[1] != 0x50)
                                throw new InvalidOperationException("SaveImage PNG 输出无效");
                        }
                        else
                        {
                            AssertJpeg444(bytes, "SaveImage format=" + fmt);
                        }
                    }
                }
                finally
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            });

            return failures == 0 ? 0 : 1;
        }

        private static Bitmap CreateBitmapFromMat(Mat mat)
        {
            var pixelFormat = mat.Channels() == 1
                ? PixelFormat.Format8bppIndexed
                : (mat.Channels() == 4 ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb);
            var bmp = new Bitmap(mat.Width, mat.Height, pixelFormat);
            if (mat.Channels() == 1)
            {
                var palette = bmp.Palette;
                for (int i = 0; i < 256; i++) palette.Entries[i] = Color.FromArgb(i, i, i);
                bmp.Palette = palette;
            }
            var data = bmp.LockBits(new Rectangle(0, 0, mat.Width, mat.Height), ImageLockMode.WriteOnly, pixelFormat);
            try
            {
                int rowBytes = mat.Width * mat.Channels();
                byte[] buf = new byte[rowBytes];
                for (int y = 0; y < mat.Height; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(mat.Data, (int)(y * mat.Step())), buf, 0, rowBytes);
                    System.Runtime.InteropServices.Marshal.Copy(buf, 0, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }

        private static Mat CreateBgrMatFromBitmap24(Bitmap bmp)
        {
            var mat = new Mat(bmp.Height, bmp.Width, MatType.CV_8UC3);
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                int rowBytes = bmp.Width * 3;
                byte[] buf = new byte[rowBytes];
                for (int y = 0; y < bmp.Height; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buf, 0, rowBytes);
                    System.Runtime.InteropServices.Marshal.Copy(buf, 0, IntPtr.Add(mat.Data, (int)(y * mat.Step())), rowBytes);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return mat;
        }

        internal static void AssertJpeg444(byte[] bytes, string label)
        {
            if (bytes == null || bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
                throw new InvalidOperationException(label + " 不是有效 JPEG");
            int i = 2;
            while (i + 3 < bytes.Length)
            {
                if (bytes[i] != 0xFF)
                    throw new InvalidOperationException(label + " JPEG 标记偏移异常");
                while (i < bytes.Length && bytes[i] == 0xFF) i++;
                if (i >= bytes.Length) break;
                byte marker = bytes[i++];
                if (marker == 0xD9 || marker == 0xDA) break;
                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                if (i + 1 >= bytes.Length) break;
                int segLen = (bytes[i] << 8) | bytes[i + 1];
                if (segLen < 2 || i + segLen > bytes.Length) break;
                if (marker == 0xC0)
                {
                    int components = bytes[i + 7];
                    if (components != 3)
                        throw new InvalidOperationException($"{label} SOF0 分量数应为 3，实际={components}");
                    for (int c = 0; c < 3; c++)
                    {
                        byte sampling = bytes[i + 8 + c * 3 + 1];
                        if (sampling != 0x11)
                            throw new InvalidOperationException($"{label} SOF0 分量 {c} 采样因子应为 0x11，实际=0x{sampling:X2}");
                    }
                    return;
                }
                i += segLen;
            }
            throw new InvalidOperationException(label + " 未找到 SOF0 标记");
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
                DrawToBitmap(frame, ClientRectangle);
                return frame;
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
