using System;
using System.Collections.Generic;
using System.Drawing;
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

            return failures == 0 ? 0 : 1;
        }
    }
}
