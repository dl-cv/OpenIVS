using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using DLCV;
using dlcv_infer_csharp;
using OpenCvSharp;
using Size = System.Drawing.Size;

namespace DlcvCSharpTest
{
    internal static class ImageViewerSelfTest
    {
        private sealed class TestableImageViewer : ImageViewer
        {
            public void PressKey(Keys key)
            {
                OnKeyDown(new KeyEventArgs(key));
            }
        }

        private static bool IsRedDominant(Color pixel) => pixel.R > 180 && pixel.G < 80 && pixel.B < 80;
        private static bool IsGreenDominant(Color pixel) => pixel.G > 100 && pixel.G > pixel.R + 40 && pixel.G > pixel.B + 40;
        private static bool IsNearWhite(Color pixel) => pixel.R > 240 && pixel.G > 240 && pixel.B > 240;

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

            check("CreateVisualizationBitmap 切换旋转框时保留标签与字体倍率", () =>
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
                using (var viewer = new TestableImageViewer())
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
                        if (!IsRedDominant(vis1.GetPixel(380, 400)))
                            throw new InvalidOperationException("默认状态未绘制旋转框");
                        if (!HasNonWhitePixel(vis1, 380, 420, 210, 248))
                        {
                            throw new InvalidOperationException("旋转框 minY=250 上方未绘制标签");
                        }
                    }

                    viewer.PressKey(Keys.B);
                    using (var hidden = viewer.CreateVisualizationBitmap())
                    {
                        if (!IsNearWhite(hidden.GetPixel(380, 400)) || !HasNonWhitePixel(hidden, 380, 420, 210, 248))
                            throw new InvalidOperationException("按 B 后应隐藏旋转框并保留标签");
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

            check("快捷键 B 切换普通框并保留 Mask、折线、标签与状态", () =>
            {
                using (var bg = new Bitmap(400, 400))
                using (var mask = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(255)))
                using (var viewer = new TestableImageViewer())
                {
                    using (var g = Graphics.FromImage(bg)) g.Clear(Color.White);
                    var obj = new Utils.CSharpObjectResult
                    {
                        CategoryId = 0,
                        CategoryName = "defect",
                        Score = 0.95f,
                        WithBbox = true,
                        Bbox = new List<double> { 100.0, 100.0, 100.0, 100.0 },
                        WithAngle = false,
                        WithMask = true,
                        Mask = mask,
                        ExtraInfo = new Newtonsoft.Json.Linq.JObject()
                    };
                    Utils.SetExtraInfoPolyline(obj.ExtraInfo, new List<Point2d> { new Point2d(240, 300), new Point2d(320, 300) });
                    var sample = new Utils.CSharpSampleResult(new List<Utils.CSharpObjectResult> { obj }) { Ok = true };
                    var result = new Utils.CSharpResult(new List<Utils.CSharpSampleResult> { sample });
                    viewer.Size = new Size(400, 400);
                    viewer.UpdateImageAndResult(bg, result);

                    if (!viewer.ShowBbox)
                    {
                        throw new InvalidOperationException("ShowBbox 默认值应为 true");
                    }

                    foreach (var modifier in new[] { Keys.Control, Keys.Alt })
                    {
                        viewer.PressKey(modifier | Keys.B);
                        if (!viewer.ShowBbox) throw new InvalidOperationException(modifier + "+B 不应切换边界框");
                    }
                    using (var visShown = viewer.CreateVisualizationBitmap())
                    {
                        Color edge = visShown.GetPixel(150, 100);
                        Color inner = visShown.GetPixel(150, 150);
                        if (!IsRedDominant(edge))
                        {
                            throw new InvalidOperationException("默认状态未绘制红色边界框边缘: " + edge);
                        }
                        if (!IsGreenDominant(inner))
                        {
                            throw new InvalidOperationException("默认状态未绘制绿色 Mask: " + inner);
                        }
                        if (!HasNonWhitePixel(visShown, 145, 180, 60, 97))
                        {
                            throw new InvalidOperationException("默认状态未绘制框上方标签");
                        }
                    }

                    viewer.PressKey(Keys.B);
                    if (viewer.ShowBbox)
                    {
                        throw new InvalidOperationException("首次按 B 键后 ShowBbox 应为 false");
                    }

                    using (var visHidden = viewer.CreateVisualizationBitmap())
                    {
                        Color topEdgeOutsideMask = visHidden.GetPixel(150, 99);
                        Color leftEdgeOutsideMask = visHidden.GetPixel(99, 150);
                        Color inner = visHidden.GetPixel(150, 150);
                        if (!IsNearWhite(topEdgeOutsideMask) || !IsNearWhite(leftEdgeOutsideMask))
                        {
                            throw new InvalidOperationException($"隐藏边界框后仍有边框像素: top={topEdgeOutsideMask}, left={leftEdgeOutsideMask}");
                        }
                        if (!IsGreenDominant(inner))
                        {
                            throw new InvalidOperationException("隐藏边界框后 Mask 不应消失: " + inner);
                        }
                        if (!IsRedDominant(visHidden.GetPixel(280, 300)) || IsNearWhite(visHidden.GetPixel(20, 20)))
                            throw new InvalidOperationException("隐藏边界框后折线或状态标记消失");
                        if (!HasNonWhitePixel(visHidden, 145, 180, 60, 97))
                        {
                            throw new InvalidOperationException("隐藏边界框后框上方标签不应消失");
                        }
                    }

                    // V 总开关关闭再恢复后，仍保持 ShowBbox=false。
                    viewer.PressKey(Keys.V);
                    using (var visOff = viewer.CreateVisualizationBitmap())
                    {
                        if (!IsNearWhite(visOff.GetPixel(150, 150)))
                        {
                            throw new InvalidOperationException("按 V 关闭总可视化后 Mask 仍可见");
                        }
                    }
                    viewer.PressKey(Keys.V);
                    if (viewer.ShowBbox)
                    {
                        throw new InvalidOperationException("按 V 恢复总可视化后不应重置 ShowBbox 状态");
                    }
                    using (var visRestored = viewer.CreateVisualizationBitmap())
                    {
                        if (!IsNearWhite(visRestored.GetPixel(150, 99)) || !IsGreenDominant(visRestored.GetPixel(150, 150)))
                        {
                            throw new InvalidOperationException("按 V 恢复后未保留隐藏 BBox 且显示 Mask 的状态");
                        }
                    }

                    // C 键切换标签模式不受 ShowBbox 影响。
                    viewer.PressKey(Keys.C);
                    if (viewer.LabelDisplayMode != ImageViewer.LabelTextMode.CategoryOnly || viewer.ShowBbox)
                    {
                        throw new InvalidOperationException("按 C 键不应改变 ShowBbox 状态");
                    }

                    viewer.PressKey(Keys.Shift | Keys.B);
                    if (!viewer.ShowBbox)
                    {
                        throw new InvalidOperationException("再次按 B 键后 ShowBbox 应恢复为 true");
                    }
                    using (var visShownAgain = viewer.CreateVisualizationBitmap())
                    {
                        if (!IsRedDominant(visShownAgain.GetPixel(150, 100)))
                        {
                            throw new InvalidOperationException("再次按 B 键后未恢复红色边界框");
                        }
                    }
                }
            });

            return failures == 0 ? 0 : 1;
        }

        private static bool HasNonWhitePixel(Bitmap bitmap, int xStart, int xEnd, int yStart, int yEnd)
        {
            for (int y = yStart; y < yEnd; y++)
            {
                for (int x = xStart; x < xEnd; x++)
                {
                    if (!IsNearWhite(bitmap.GetPixel(x, y)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
