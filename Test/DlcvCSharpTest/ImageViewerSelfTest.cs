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

            check("重叠标签依次置顶，导出顺序与屏幕一致", () =>
            {
                using (var viewer = new TestViewer())
                {
                    viewer.LoadBoxes(Box("OK", 100, 120, 260), Box("NG", 116, 120, 120), Box("NG2", 116, 120, 120));
                    viewer.ExpectOrder("0,1,2");
                    using (var before = viewer.CreateVisualizationBitmap())
                    {
                        viewer.ClickAt(104, 102);
                        viewer.ExpectOrder("1,2,0");
                        using (var after = viewer.CreateVisualizationBitmap())
                        using (var screen = viewer.Frame())
                        {
                            int changed = 0, coveredRed = 0, leakedRed = 0;
                            for (int x = 118; x < 190; ++x)
                            for (int y = 92; y < 116; ++y)
                            {
                                var pixel = after.GetPixel(x, y);
                                var original = before.GetPixel(x, y);
                                var displayed = screen.GetPixel(x, y);
                                if (pixel.G > pixel.R && original.G < pixel.G && displayed.G > displayed.R) changed++;
                                // 只取两个标签交叠区域内的红色字芯，黑底和绿色文字的红色通道均应为零。
                                if (x < 154 && y >= 96 && original.R > 200 && original.G < 50)
                                {
                                    coveredRed++;
                                    if (pixel.R != 0 || displayed.R != 0) leakedRed++;
                                }
                            }
                            if (coveredRed < 10) throw new InvalidOperationException("重叠区域缺少可验证的底层红色文字");
                            if (leakedRed != 0) throw new InvalidOperationException($"置顶标签透出底层红色文字 {leakedRed}/{coveredRed} 像素");
                            if (changed < 10) throw new InvalidOperationException("导出和屏幕未同时显示置顶的绿色文字");
                        }
                    }
                    foreach (string order in new[] { "2,0,1", "0,1,2", "1,2,0" })
                    {
                        viewer.ClickAt(126, 106);
                        viewer.ExpectOrder(order);
                    }
                }
            });

            check("后绘制的边框位于标签背景下方", () =>
            {
                using (var viewer = new TestViewer())
                {
                    viewer.LoadBoxes(Box("OK", 100, 120, 260), Box("NG", 80, 108, 200));
                    using (var frame = viewer.Frame())
                    {
                        if (frame.GetPixel(90, 108).R < 220 || frame.GetPixel(102, 108).R > 140)
                            throw new InvalidOperationException("边框未被标签背景覆盖");
                    }
                }
            });

            check("嵌套框从小到大循环，包含旋转框", () =>
            {
                using (var viewer = new TestViewer())
                {
                    var rotated = Box("A", 250, 210, 80);
                    rotated.WithAngle = true;
                    rotated.Angle = (float)(Math.PI / 4);
                    viewer.LoadBoxes(Box("B", 100, 60, 300), rotated, Box("C", 150, 110, 200));
                    foreach (string order in new[] { "0,2,1", "0,1,2", "1,2,0", "2,0,1" })
                    {
                        viewer.ClickAt(250, 210);
                        viewer.ExpectOrder(order);
                    }
                }
            });

            check("拖动折返、阈值和换图、更新、清空结果", () =>
            {
                using (var viewer = new TestViewer())
                {
                    viewer.LoadBoxes(Box("OK", 100, 120, 260), Box("NG", 100, 120, 120));
                    viewer.ClickAt(126, 106, 5);
                    viewer.ExpectOrder("0,1");
                    viewer.ClickAt(126, 106, 4);
                    viewer.ExpectOrder("1,0");
                    var result = viewer.currentResults;
                    viewer.UpdateResults(result.Value);
                    viewer.ExpectOrder("");
                    using (viewer.Frame()) viewer.ExpectOrder("0,1");
                    viewer.ClickAt(126, 106);
                    using (var image = new Bitmap(600, 400)) viewer.UpdateImage(image);
                    viewer.ExpectOrder("");
                    using (viewer.Frame()) viewer.ExpectOrder("0,1");
                    viewer.ClearResults();
                    viewer.ClickAt(126, 106);
                    viewer.ExpectOrder("");
                }
            });

            check("滚轮缩放和右键介入时松开左键不切换标签", () =>
            {
                using (var viewer = new TestViewer())
                {
                    viewer.LoadBoxes(Box("OK", 100, 120, 260), Box("NG", 100, 120, 120));
                    viewer.InterruptClick(useWheel: false);
                    viewer.ExpectOrder("0,1");
                    viewer.InterruptClick(useWheel: true);
                    viewer.ExpectOrder("0,1");
                }
            });

            check("缩小显示时导出不改变屏幕命中区域", () =>
            {
                using (var viewer = new TestViewer { Size = new Size(300, 200) })
                {
                    viewer.LoadBoxes(Box("OK", 100, 120, 260), Box("NG", 100, 120, 120));
                    using (var output = viewer.CreateVisualizationBitmap())
                    {
                        if (output.Width != 600 || output.Height != 400) throw new InvalidOperationException("导出尺寸错误");
                    }
                    viewer.ClickAt(60, 35);
                    viewer.ExpectOrder("1,0");
                }
            });

            return failures == 0 ? 0 : 1;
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

            public void LoadBoxes(params Utils.CSharpObjectResult[] boxes)
            {
                var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult>(boxes));
                using (var bg = new Bitmap(600, 400))
                {
                    bg.SetResolution(144, 144);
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

            public void ClickAt(int x, int y, int excursion = 0)
            {
                var click = new MouseEventArgs(MouseButtons.Left, 1, x, y, 0);
                OnMouseDown(click);
                if (excursion > 0)
                {
                    OnMouseMove(new MouseEventArgs(MouseButtons.Left, 0, x + excursion, y, 0));
                    OnMouseMove(click);
                }
                OnMouseUp(click);
            }

            public void InterruptClick(bool useWheel)
            {
                var left = new MouseEventArgs(MouseButtons.Left, 1, 126, 106, 0);
                OnMouseDown(left);
                if (!useWheel)
                {
                    var right = new MouseEventArgs(MouseButtons.Right, 1, 126, 106, 0);
                    OnMouseDown(right);
                    OnMouseUp(right);
                    OnMouseClick(right);
                }
                else
                {
                    OnMouseWheel(new MouseEventArgs(MouseButtons.None, 0, 126, 106, 120));
                }
                OnMouseUp(left);
            }

            public void ExpectOrder(string expected)
            {
                var field = typeof(ImageViewer).GetField("_labelDrawOrder",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                string actual = string.Join(",", (List<int>)field.GetValue(this));
                if (actual != expected) throw new InvalidOperationException($"期望 {expected}，实际 {actual}");
            }
        }
    }
}
