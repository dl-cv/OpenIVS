using System;
using System.Collections.Generic;
using System.IO;
using DlcvModules;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class PadPostProcessSelfTest
    {
        private static void Require(bool cond, string message)
        {
            if (!cond) throw new InvalidOperationException(message);
        }

        private static JObject MakeRectMaskDet(
            string categoryName,
            double cx,
            double cy,
            double w,
            double h,
            double angleDeg,
            double score = 0.9,
            int categoryId = 1)
        {
            var rr = new RotatedRect(new Point2f((float)cx, (float)cy), new Size2f((float)w, (float)h), (float)angleDeg);
            Point2f[] pts = Cv2.BoxPoints(rr);
            float minX = pts[0].X, maxX = pts[0].X;
            float minY = pts[0].Y, maxY = pts[0].Y;
            for (int i = 1; i < 4; i++)
            {
                if (pts[i].X < minX) minX = pts[i].X;
                if (pts[i].X > maxX) maxX = pts[i].X;
                if (pts[i].Y < minY) minY = pts[i].Y;
                if (pts[i].Y > maxY) maxY = pts[i].Y;
            }
            int x1 = Math.Max(0, (int)Math.Floor(minX));
            int y1 = Math.Max(0, (int)Math.Floor(minY));
            int x2 = (int)Math.Ceiling(maxX);
            int y2 = (int)Math.Ceiling(maxY);
            int bw = Math.Max(1, x2 - x1);
            int bh = Math.Max(1, y2 - y1);

            using (var mask = new Mat(bh, bw, MatType.CV_8UC1, Scalar.Black))
            {
                var localPts = new Point[4];
                for (int i = 0; i < 4; i++)
                {
                    localPts[i] = new Point(
                        (int)Math.Round(pts[i].X - x1, MidpointRounding.AwayFromZero),
                        (int)Math.Round(pts[i].Y - y1, MidpointRounding.AwayFromZero));
                }
                Cv2.FillConvexPoly(mask, localPts, Scalar.All(255));
                int area = Cv2.CountNonZero(mask);
                return new JObject
                {
                    ["category_id"] = categoryId,
                    ["category_name"] = categoryName,
                    ["score"] = score,
                    ["area"] = area,
                    ["bbox"] = new JArray((double)x1, (double)y1, (double)bw, (double)bh),
                    ["with_bbox"] = true,
                    ["with_angle"] = false,
                    ["angle"] = -100.0,
                    ["with_mask"] = true,
                    ["mask_rle"] = MaskRleUtils.MatToMaskInfo(mask)
                };
            }
        }

        private static JObject MakeEntry(int index, JArray dets)
        {
            return new JObject
            {
                ["type"] = "local",
                ["index"] = index,
                ["origin_index"] = index,
                ["sample_results"] = dets
            };
        }

        private static ModuleIO RunCase(
            JArray dets,
            string clsLabel = "电容",
            Dictionary<string, object> props = null,
            int imgW = 200,
            int imgH = 200,
            bool attachCls = true)
        {
            using (var mat = new Mat(imgH, imgW, MatType.CV_8UC3, Scalar.Black))
            {
                var img = new ModuleImage(mat, mat, new TransformationState(imgW, imgH), 0);
                var mod = new PadPostProcess(1, "PadPostProcess", props ?? new Dictionary<string, object>(), new ExecutionContext());
                if (attachCls && clsLabel != null)
                {
                    var clsEntry = MakeEntry(0, new JArray
                    {
                        new JObject
                        {
                            ["category_id"] = 0,
                            ["category_name"] = clsLabel,
                            ["score"] = 0.99,
                            ["bbox"] = new JArray(imgW * 0.5, imgH * 0.5, (double)imgW, (double)imgH, 0.0)
                        }
                    });
                    mod.ExtraInputsIn.Add(new ModuleChannel(new List<ModuleImage> { img }, new JArray { clsEntry }));
                }
                return mod.Process(new List<ModuleImage> { img }, new JArray { MakeEntry(0, dets) });
            }
        }

        public static int Run()
        {
            Console.WriteLine("==== PadPostProcess 自测 ====");
            try
            {
                GraphExecutor.EnsureModulesRegistered();
                Require(ModuleRegistry.Get("post_process/pad_post_process") == typeof(PadPostProcess), "post_process/pad_post_process 未注册");

                // 1. 已有2个焊盘：不变
                var ioTwo = RunCase(new JArray
                {
                    MakeRectMaskDet("noumenon", 100, 100, 80, 40, 0),
                    MakeRectMaskDet("pad", 48, 100, 24, 44, 0, 0.9, 2),
                    MakeRectMaskDet("pad", 152, 100, 24, 44, 0, 0.91, 2)
                });
                var detsTwo = (JArray)ioTwo.ResultList[0]["sample_results"];
                Require(detsTwo.Count == 3, "双焊盘样本应保持3个目标");

                // 2. 水平单焊盘：对称补全对侧
                var ioOneH = RunCase(new JArray
                {
                    MakeRectMaskDet("noumenon", 100, 100, 80, 40, 0),
                    MakeRectMaskDet("pad", 48, 100, 24, 44, 0, 0.88, 2)
                });
                var detsOneH = (JArray)ioOneH.ResultList[0]["sample_results"];
                Require(detsOneH.Count == 3, "单焊盘样本应补成3个目标");
                var newPadBbox = (JArray)detsOneH[2]["bbox"];
                double newCx = newPadBbox[0].Value<double>() + newPadBbox[2].Value<double>() * 0.5;
                double newCy = newPadBbox[1].Value<double>() + newPadBbox[3].Value<double>() * 0.5;
                Require(Math.Abs(newCx - 152.0) <= 1.5 && Math.Abs(newCy - 100.0) <= 1.5, "镜像焊盘中心坐标偏差过大");
                Require(detsOneH[2]["mask_rle"] is JObject, "补充焊盘应包含 mask_rle");

                // 3. 竖直单焊盘：补对侧
                var ioOneV = RunCase(new JArray
                {
                    MakeRectMaskDet("noumenon", 100, 100, 40, 80, 0),
                    MakeRectMaskDet("pad", 100, 48, 44, 24, 0, 0.85, 2)
                });
                var detsOneV = (JArray)ioOneV.ResultList[0]["sample_results"];
                Require(detsOneV.Count == 3, "竖直单焊盘应补成3个目标");
                var vBox = (JArray)detsOneV[2]["bbox"];
                Require(Math.Abs(vBox[1].Value<double>() + vBox[3].Value<double>() * 0.5 - 152.0) <= 1.5, "竖直镜像 Y 偏差过大");

                // 4. 斜向 45 度 0 焊盘：按参数补 2 个
                var ioTiltZero = RunCase(
                    new JArray { MakeRectMaskDet("noumenon", 100, 100, 60, 30, 45) },
                    "电阻",
                    new Dictionary<string, object>
                    {
                        ["height_ratio"] = 1.2,
                        ["width_ratio"] = 0.25,
                        ["pad_category"] = "custom_pad"
                    });
                var detsTiltZero = (JArray)ioTiltZero.ResultList[0]["sample_results"];
                Require(detsTiltZero.Count == 3, "斜向 0 焊盘应生成 2 个焊盘");
                Require(detsTiltZero[1]["category_name"].Value<string>() == "custom_pad", "自定义焊盘类别未生效");
                var p1b = (JArray)detsTiltZero[1]["bbox"];
                var p2b = (JArray)detsTiltZero[2]["bbox"];
                double c1x = p1b[0].Value<double>() + p1b[2].Value<double>() * 0.5;
                double c1y = p1b[1].Value<double>() + p1b[3].Value<double>() * 0.5;
                double c2x = p2b[0].Value<double>() + p2b[2].Value<double>() * 0.5;
                double c2y = p2b[1].Value<double>() + p2b[3].Value<double>() * 0.5;
                double dist = Math.Sqrt((c1x - c2x) * (c1x - c2x) + (c1y - c2y) * (c1y - c2y));
                Require(Math.Abs(dist - 75.0) <= 3.0, "斜向 0 焊盘中心距与设定比例不符");

                // 5. 分类过滤：IC 跳过，空目标全量处理
                var ioIc = RunCase(new JArray { MakeRectMaskDet("noumenon", 100, 100, 60, 30, 0) }, "IC");
                Require(((JArray)ioIc.ResultList[0]["sample_results"]).Count == 1, "IC 分类不应补焊盘");

                var ioAll = RunCase(
                    new JArray { MakeRectMaskDet("noumenon", 100, 100, 60, 30, 0) },
                    "IC",
                    new Dictionary<string, object> { ["target_categories"] = new JArray() });
                Require(((JArray)ioAll.ResultList[0]["sample_results"]).Count == 3, "空目标集合应处理全部分类");

                // 6. 无主体安全透传 + 贴边裁剪
                var ioLone = RunCase(new JArray { MakeRectMaskDet("pad", 40, 40, 20, 20, 0) });
                Require(((JArray)ioLone.ResultList[0]["sample_results"]).Count == 1, "无主体时不应补充焊盘");

                var ioEdge = RunCase(new JArray { MakeRectMaskDet("noumenon", 18, 25, 30, 18, 0) }, "电容", null, 60, 50);
                var edgeDets = (JArray)ioEdge.ResultList[0]["sample_results"];
                for (int i = 1; i < edgeDets.Count; i++)
                {
                    var bb = (JArray)edgeDets[i]["bbox"];
                    double ex = bb[0].Value<double>();
                    double ey = bb[1].Value<double>();
                    double ew = bb[2].Value<double>();
                    double eh = bb[3].Value<double>();
                    Require(ex >= 0 && ey >= 0 && ex + ew <= 60 && ey + eh <= 50, "补充焊盘超出图像边界");
                }

                // 7. 近似正方形主体双焊盘不变 & 单短轴焊盘镜像
                var ioNearSqTwo = RunCase(new JArray
                {
                    MakeRectMaskDet("noumenon", 100, 100, 50, 46, 0),
                    MakeRectMaskDet("pad", 100, 68, 48, 16, 0, 0.9, 2),
                    MakeRectMaskDet("pad", 100, 132, 48, 16, 0, 0.91, 2)
                });
                Require(((JArray)ioNearSqTwo.ResultList[0]["sample_results"]).Count == 3, "近正方形双焊盘不应重复补全");

                // 8. 旋转框输入生成 5 元旋转框输出
                var rboxBody = new JObject
                {
                    ["category_id"] = 1,
                    ["category_name"] = "noumenon",
                    ["score"] = 0.95,
                    ["bbox"] = new JArray(100.0, 100.0, 60.0, 30.0, 0.5),
                    ["with_bbox"] = true,
                    ["with_angle"] = true,
                    ["angle"] = 0.5,
                    ["with_mask"] = false
                };
                var ioRbox = RunCase(new JArray { rboxBody });
                var detsRbox = (JArray)ioRbox.ResultList[0]["sample_results"];
                Require(detsRbox.Count == 3, "旋转框 0 焊盘应生成 2 个旋转框焊盘");
                var rbPadBb = (JArray)detsRbox[1]["bbox"];
                Require(rbPadBb.Count == 5 && detsRbox[1]["with_angle"].Value<bool>(), "旋转框输出格式错误");
                Require(rbPadBb[2].Value<double>() >= rbPadBb[3].Value<double>() &&
                        rbPadBb[4].Value<double>() >= -Math.PI * 0.5 - 1e-6 &&
                        rbPadBb[4].Value<double>() < Math.PI * 0.5, "旋转框未满足 le90 规范");

                // 8b. 斜向单侧旋转框精确镜像保尺寸
                var tiltRbBody = new JObject
                {
                    ["category_id"] = 1, ["category_name"] = "noumenon", ["score"] = 0.95,
                    ["bbox"] = new JArray(100.0, 100.0, 36.0, 20.0, 0.55),
                    ["with_bbox"] = true, ["with_angle"] = true, ["angle"] = 0.55, ["with_mask"] = false
                };
                var tiltRbPad = new JObject
                {
                    ["category_id"] = 2, ["category_name"] = "pad", ["score"] = 0.91,
                    ["bbox"] = new JArray(120.0, 112.0, 24.0, 10.5, -0.95),
                    ["with_bbox"] = true, ["with_angle"] = true, ["angle"] = -0.95, ["with_mask"] = false
                };
                var ioTiltRb = RunCase(new JArray { tiltRbBody, tiltRbPad });
                var detsTiltRb = (JArray)ioTiltRb.ResultList[0]["sample_results"];
                Require(detsTiltRb.Count == 3, "斜向单旋转框应生成镜像焊盘");
                var genRb = (JArray)detsTiltRb[2]["bbox"];
                Require(Math.Abs(genRb[2].Value<double>() - 24.0) <= 1e-4 &&
                        Math.Abs(genRb[3].Value<double>() - 10.5) <= 1e-4 &&
                        genRb[4].Value<double>() >= -Math.PI * 0.5 - 1e-6 &&
                        genRb[4].Value<double>() < Math.PI * 0.5, "斜向单旋转框镜像未保持原尺寸或 le90 规范");

                // 9. 多边形输入生成四点 polygon 输出
                var polyBody = new JObject
                {
                    ["category_id"] = 1,
                    ["category_name"] = "noumenon",
                    ["score"] = 0.95,
                    ["bbox"] = new JArray(70.0, 85.0, 60.0, 30.0),
                    ["with_bbox"] = true,
                    ["with_angle"] = false,
                    ["angle"] = -100.0,
                    ["with_mask"] = false,
                    ["polygon"] = new JArray
                    {
                        new JArray(70.0, 85.0),
                        new JArray(130.0, 85.0),
                        new JArray(130.0, 115.0),
                        new JArray(70.0, 115.0)
                    }
                };
                var ioPoly = RunCase(new JArray { polyBody });
                var detsPoly = (JArray)ioPoly.ResultList[0]["sample_results"];
                Require(detsPoly.Count == 3, "多边形 0 焊盘应生成 2 个焊盘");
                Require(detsPoly[1]["polygon"] is JArray pa && pa.Count == 4, "多边形输出应包含 4 点 polygon");

                // 10. 合并分类结果（无第二路 cls_results）按全图分类项过滤
                var ioMergedIc = RunCase(
                    new JArray
                    {
                        new JObject
                        {
                            ["category_id"] = 8,
                            ["category_name"] = "IC",
                            ["score"] = 0.99
                        },
                        MakeRectMaskDet("noumenon", 100, 100, 60, 30, 0)
                    },
                    null,
                    null,
                    200,
                    200,
                    false);
                Require(((JArray)ioMergedIc.ResultList[0]["sample_results"]).Count == 2, "合并分类结果为 IC 时不应补焊盘");

                // 11. transform 优先消歧（即使 index 错位）
                using (var matT = new Mat(200, 200, MatType.CV_8UC3, Scalar.Black))
                {
                    var imgT = new ModuleImage(matT, matT, new TransformationState(200, 200), 0);
                    var modT = new PadPostProcess(1, "PadPostProcess", new Dictionary<string, object>(), new ExecutionContext());
                    var clsListT = new JArray
                    {
                        new JObject
                        {
                            ["type"] = "local",
                            ["index"] = 0,
                            ["origin_index"] = 0,
                            ["transform"] = new JObject { ["tx"] = 10.0, ["ty"] = 20.0 },
                            ["sample_results"] = new JArray { new JObject { ["category_id"] = 0, ["category_name"] = "IC", ["score"] = 0.99 } }
                        },
                        new JObject
                        {
                            ["type"] = "local",
                            ["index"] = 1,
                            ["origin_index"] = 0,
                            ["transform"] = new JObject { ["tx"] = 100.0, ["ty"] = 20.0 },
                            ["sample_results"] = new JArray { new JObject { ["category_id"] = 1, ["category_name"] = "电容", ["score"] = 0.99 } }
                        }
                    };
                    var mainListT = new JArray
                    {
                        new JObject
                        {
                            ["type"] = "local",
                            ["index"] = 0,
                            ["origin_index"] = 0,
                            ["transform"] = new JObject { ["ty"] = 20.0000001, ["tx"] = 100.0 },
                            ["sample_results"] = new JArray { MakeRectMaskDet("noumenon", 100, 100, 60, 30, 0) }
                        }
                    };
                    modT.ExtraInputsIn.Add(new ModuleChannel(new List<ModuleImage> { imgT }, clsListT));
                    var ioTrans = modT.Process(new List<ModuleImage> { imgT }, mainListT);
                    Require(((JArray)ioTrans.ResultList[0]["sample_results"]).Count == 3, "transform 优先匹配电容应补全 2 个焊盘");
                }

                // 12. 浮点 bbox + ceil-floor 1:1 掩码贴合与重叠保宽
                Func<string, double, double, double, double, int, int, int, int, JObject> makeFloatSubMask =
                    (cat, bx1, by1, bx2, by2, fx0, fy0, fx1, fy1) =>
                    {
                        int mx1 = (int)Math.Floor(bx1);
                        int my1 = (int)Math.Floor(by1);
                        int mx2 = (int)Math.Ceiling(bx2);
                        int my2 = (int)Math.Ceiling(by2);
                        int mw = Math.Max(1, mx2 - mx1);
                        int mh = Math.Max(1, my2 - my1);
                        using (var subMask = new Mat(mh, mw, MatType.CV_8UC1, Scalar.Black))
                        {
                            Cv2.Rectangle(
                                subMask,
                                new Rect(fx0 - mx1, fy0 - my1, fx1 - fx0, fy1 - fy0),
                                Scalar.All(255),
                                -1);
                            int area = Cv2.CountNonZero(subMask);
                            return new JObject
                            {
                                ["category_id"] = cat == "noumenon" ? 1 : 2,
                                ["category_name"] = cat,
                                ["score"] = 0.9,
                                ["area"] = area,
                                ["bbox"] = new JArray(bx1, by1, bx2 - bx1, by2 - by1),
                                ["with_bbox"] = true,
                                ["with_angle"] = false,
                                ["angle"] = -100.0,
                                ["with_mask"] = true,
                                ["mask_rle"] = MaskRleUtils.MatToMaskInfo(subMask)
                            };
                        }
                    };

                var ioFlushH = RunCase(
                    new JArray
                    {
                        makeFloatSubMask("noumenon", 14.72, 15.99, 52.18, 37.14, 15, 16, 52, 37),
                        makeFloatSubMask("pad", 5.59, 13.69, 15.23, 39.68, 6, 14, 15, 40)
                    },
                    "电容", null, 68, 60);
                var detsFlushH = (JArray)ioFlushH.ResultList[0]["sample_results"];
                Require(detsFlushH.Count == 3, "浮点水平单焊盘应补成3个");
                var bbFlushH = (JArray)detsFlushH[2]["bbox"];
                Require(Math.Abs(bbFlushH[0].Value<double>() - 52.0) <= 0.5 &&
                        Math.Abs(bbFlushH[2].Value<double>() - 9.0) <= 0.5 &&
                        Math.Abs(bbFlushH[3].Value<double>() - 26.0) <= 0.5, "浮点水平镜像焊盘位置或尺寸有误");

                var ioFlushV = RunCase(
                    new JArray
                    {
                        makeFloatSubMask("noumenon", 36.24, 10.62, 56.84, 48.37, 36, 11, 57, 48),
                        makeFloatSubMask("pad", 33.15, 47.59, 60.18, 58.92, 33, 48, 60, 59)
                    },
                    "电容", null, 68, 67);
                var detsFlushV = (JArray)ioFlushV.ResultList[0]["sample_results"];
                var bbFlushV = (JArray)detsFlushV[2]["bbox"];
                Require(Math.Abs(bbFlushV[1].Value<double>() - 0.0) <= 0.1 &&
                        Math.Abs(bbFlushV[2].Value<double>() - 27.0) <= 0.1 &&
                        Math.Abs(bbFlushV[3].Value<double>() - 11.0) <= 0.1, "浮点竖直镜像焊盘未紧贴主体或高度缩小");

                var ioOverlap = RunCase(
                    new JArray
                    {
                        makeFloatSubMask("noumenon", 40.0, 40.0, 80.0, 60.0, 40, 40, 80, 60),
                        makeFloatSubMask("pad", 32.0, 38.0, 42.0, 62.0, 32, 38, 42, 62)
                    },
                    "电容", null, 120, 100);
                var detsOverlap = (JArray)ioOverlap.ResultList[0]["sample_results"];
                var bbOverlap = (JArray)detsOverlap[2]["bbox"];
                Require(Math.Abs(bbOverlap[0].Value<double>() - 80.0) <= 0.1 &&
                        Math.Abs(bbOverlap[2].Value<double>() - 10.0) <= 0.1, "重叠镜像焊盘未保持原宽度");

                // 13. FlowGraphModel 端到端流程图执行
                RunFlowGraphCase();

                Console.WriteLine("PadPostProcess 自测全部通过");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("PadPostProcess 自测失败: " + ex);
                return 1;
            }
        }

        private static void RunFlowGraphCase()
        {
            var flow = new JObject
            {
                ["nodes"] = new JArray
                {
                    new JObject
                    {
                        ["id"] = 1,
                        ["order"] = 1,
                        ["type"] = "input/frontend_image",
                        ["outputs"] = new JArray
                        {
                            new JObject { ["type"] = "image_chan", ["links"] = new JArray(10, 12) },
                            new JObject { ["type"] = "result_chan", ["links"] = new JArray(11, 13) }
                        }
                    },
                    new JObject
                    {
                        ["id"] = 2,
                        ["order"] = 2,
                        ["type"] = "input/build_results",
                        ["properties"] = new JObject
                        {
                            ["category_id"] = 1,
                            ["category_name"] = "noumenon",
                            ["score"] = 0.92,
                            ["bbox_x"] = 40.0,
                            ["bbox_y"] = 50.0,
                            ["bbox_w"] = 40.0,
                            ["bbox_h"] = 20.0
                        },
                        ["inputs"] = new JArray
                        {
                            new JObject { ["type"] = "image_chan", ["link"] = 10 },
                            new JObject { ["type"] = "result_chan", ["link"] = 11 }
                        },
                        ["outputs"] = new JArray
                        {
                            new JObject { ["type"] = "image_chan", ["links"] = new JArray(20) },
                            new JObject { ["type"] = "result_chan", ["links"] = new JArray(21) }
                        }
                    },
                    new JObject
                    {
                        ["id"] = 3,
                        ["order"] = 3,
                        ["type"] = "input/build_results",
                        ["properties"] = new JObject
                        {
                            ["category_id"] = 8,
                            ["category_name"] = "电容",
                            ["score"] = 0.99,
                            ["bbox_x"] = 0.0,
                            ["bbox_y"] = 0.0,
                            ["bbox_w"] = 120.0,
                            ["bbox_h"] = 120.0
                        },
                        ["inputs"] = new JArray
                        {
                            new JObject { ["type"] = "image_chan", ["link"] = 12 },
                            new JObject { ["type"] = "result_chan", ["link"] = 13 }
                        },
                        ["outputs"] = new JArray
                        {
                            new JObject { ["type"] = "image_chan", ["links"] = new JArray() },
                            new JObject { ["type"] = "result_chan", ["links"] = new JArray(22) }
                        }
                    },
                    new JObject
                    {
                        ["id"] = 4,
                        ["order"] = 4,
                        ["type"] = "post_process/pad_post_process",
                        ["properties"] = new JObject
                        {
                            ["target_categories"] = new JArray("电容", "电阻"),
                            ["body_category"] = "noumenon",
                            ["pad_category"] = "pad",
                            ["height_ratio"] = 1.1,
                            ["width_ratio"] = 0.29
                        },
                        ["inputs"] = new JArray
                        {
                            new JObject { ["type"] = "image_chan", ["link"] = 20 },
                            new JObject { ["type"] = "result_chan", ["link"] = 21 },
                            new JObject { ["type"] = "result_chan", ["link"] = 22 }
                        },
                        ["outputs"] = new JArray
                        {
                            new JObject { ["type"] = "image_chan", ["links"] = new JArray(30) },
                            new JObject { ["type"] = "result_chan", ["links"] = new JArray(31) }
                        }
                    },
                    new JObject
                    {
                        ["id"] = 5,
                        ["order"] = 5,
                        ["type"] = "output/return_json",
                        ["inputs"] = new JArray
                        {
                            new JObject { ["type"] = "image_chan", ["link"] = 30 },
                            new JObject { ["type"] = "result_chan", ["link"] = 31 }
                        },
                        ["outputs"] = new JArray()
                    }
                }
            };

            string flowPath = Path.Combine(Path.GetTempPath(), "pad_post_process_selftest_" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(flowPath, flow.ToString());
            try
            {
                using (var model = new FlowGraphModel())
                {
                    JObject report = model.Load(flowPath, 0);
                    Require(report["code"]?.Value<int>() == 0, "FlowGraphModel 加载失败: " + report);
                    using (var image = new Mat(120, 120, MatType.CV_8UC3, new Scalar(10, 20, 30)))
                    {
                        var outRes = model.Infer(image);
                        Require(outRes.SampleResults != null && outRes.SampleResults.Count == 1, "FlowGraphModel 应返回1张图结果");
                        int padCount = 0;
                        foreach (var r in outRes.SampleResults[0].Results)
                        {
                            if (r.CategoryName == "pad") padCount++;
                        }
                        Require(padCount == 2, "FlowGraphModel 端到端应补出2个pad，实际=" + padCount);
                    }
                }
            }
            finally
            {
                try { File.Delete(flowPath); } catch { }
            }
        }
    }
}
