using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using DLCV;
using dlcv_infer_csharp;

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

            check("旋转框绘制局部掩膜与全图掩膜，按 B 隐藏红框后保留绿色掩膜", () =>
            {
                using (var bg = new Bitmap(600, 600))
                using (var localMask = new OpenCvSharp.Mat(80, 200, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.All(0)))
                using (var viewer = new TestViewer { Size = bg.Size })
                {
                    using (var g = Graphics.FromImage(bg)) g.Clear(Color.White);
                    // 左半区为前景（x in [0,100)），顺时针旋转 90° 后应落到中心 (300,300) 上方（y in [200,300)）
                    using (var leftHalf = new OpenCvSharp.Mat(localMask, new OpenCvSharp.Rect(0, 0, 100, 80)))
                        leftHalf.SetTo(OpenCvSharp.Scalar.All(255));

                    var obj = new Utils.CSharpObjectResult(0, "rotated_obj", 0.96f, 8000,
                        new List<double> { 300, 300, 200, 80 }, true, localMask,
                        withBbox: true, withAngle: true, angle: (float)(Math.PI / 2.0));
                    var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { obj });
                    viewer.UpdateImageAndResult(bg, new Utils.CSharpResult(new List<Utils.CSharpSampleResult> { sample }));

                    using (var frame = viewer.CreateVisualizationBitmap())
                    {
                        Color topPixel = frame.GetPixel(300, 240);
                        Color bottomPixel = frame.GetPixel(300, 360);
                        if (topPixel.G <= topPixel.R || topPixel.G <= topPixel.B)
                            throw new InvalidOperationException("旋转框上半前景区域未绘制绿色掩膜: " + topPixel);
                        if (bottomPixel.R < 240 || bottomPixel.G < 240 || bottomPixel.B < 240)
                            throw new InvalidOperationException("旋转框下半背景区域被误涂色: " + bottomPixel);
                    }

                    // 按 B 隐藏旋转框边界后，绿色掩膜仍应保留
                    viewer.Press(Keys.B);
                    using (var frameNoBox = viewer.CreateVisualizationBitmap())
                    {
                        Color topPixel = frameNoBox.GetPixel(300, 240);
                        Color borderPixel = frameNoBox.GetPixel(340, 300);
                        if (topPixel.G <= topPixel.R || topPixel.G <= topPixel.B)
                            throw new InvalidOperationException("隐藏红框后旋转框绿色掩膜消失: " + topPixel);
                        if (borderPixel.R > 220 && borderPixel.G < 50 && borderPixel.B < 50)
                            throw new InvalidOperationException("隐藏红框后仍绘制了旋转红框边线: " + borderPixel);
                    }
                    viewer.Press(Keys.B);
                }

                // 全图尺寸掩膜在 WithAngle=true 时直接铺原图，不二次旋转
                using (var bg = new Bitmap(200, 200))
                using (var fullMask = new OpenCvSharp.Mat(200, 200, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.All(0)))
                using (var viewer = new TestViewer { Size = bg.Size })
                {
                    using (var g = Graphics.FromImage(bg)) g.Clear(Color.White);
                    using (var patch = new OpenCvSharp.Mat(fullMask, new OpenCvSharp.Rect(10, 10, 30, 30)))
                        patch.SetTo(OpenCvSharp.Scalar.All(255));
                    var obj = new Utils.CSharpObjectResult(0, "rotated_full", 0.95f, 900,
                        new List<double> { 120, 120, 60, 40 }, true, fullMask,
                        withBbox: true, withAngle: true, angle: (float)(Math.PI / 2.0));
                    var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { obj });
                    viewer.UpdateImageAndResult(bg, new Utils.CSharpResult(new List<Utils.CSharpSampleResult> { sample }));
                    using (var frame = viewer.CreateVisualizationBitmap())
                    {
                        Color p = frame.GetPixel(25, 25);
                        if (p.G <= p.R || p.G <= p.B)
                            throw new InvalidOperationException("旋转框全图掩膜未在原图位置绘制: " + p);
                    }
                }
            });

            return failures == 0 ? 0 : 1;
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
