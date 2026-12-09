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

        private static JObject MakeRboxDet(
            string categoryName,
            double cx,
            double cy,
            double w,
            double h,
            double angleRad,
            double score = 0.9,
            int categoryId = 1)
        {
            double rw = w;
            double rh = h;
            double ang = angleRad;
            if (rw < rh)
            {
                double tmp = rw;
                rw = rh;
                rh = tmp;
                ang += Math.PI * 0.5;
            }
            ang = (ang + Math.PI * 0.5) % Math.PI;
            if (ang < 0.0) ang += Math.PI;
            ang -= Math.PI * 0.5;
            return new JObject
            {
                ["category_id"] = categoryId,
                ["category_name"] = categoryName,
                ["score"] = score,
                ["area"] = rw * rh,
                ["bbox"] = new JArray(cx, cy, rw, rh, ang),
                ["with_bbox"] = true,
                ["with_angle"] = true,
                ["angle"] = ang,
                ["with_mask"] = false
            };
        }

        private static JObject MakeBboxDet(
            string categoryName,
            double bx,
            double by,
            double bw,
            double bh,
            double score = 0.9,
            int categoryId = 1)
        {
            return new JObject
            {
                ["category_id"] = categoryId,
                ["category_name"] = categoryName,
                ["score"] = score,
                ["area"] = bw * bh,
                ["bbox"] = new JArray(bx, by, bw, bh),
                ["with_bbox"] = true,
                ["with_angle"] = false,
                ["angle"] = -100.0,
                ["with_mask"] = false
            };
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
                    MakeRboxDet("noumenon", 100, 100, 80, 40, 0),
                    MakeRboxDet("pad", 48, 100, 24, 44, 0, 0.9, 2),
                    MakeRboxDet("pad", 152, 100, 24, 44, 0, 0.91, 2)
                });
                var detsTwo = (JArray)ioTwo.ResultList[0]["sample_results"];
                Require(detsTwo.Count == 3, "双焊盘样本应保持3个目标");

                // 2. 水平单焊盘（最小外接矩）：精确对称补全对侧
                var ioOneH = RunCase(new JArray
                {
                    MakeRboxDet("noumenon", 100, 100, 80, 40, 0),
                    MakeRboxDet("pad", 48, 100, 24, 44, 0, 0.88, 2)
                });
                var detsOneH = (JArray)ioOneH.ResultList[0]["sample_results"];
                Require(detsOneH.Count == 3, "单焊盘样本应补成3个目标");
                var newPadBbox = (JArray)detsOneH[2]["bbox"];
                Require(newPadBbox.Count == 5 && detsOneH[2]["with_angle"].Value<bool>(), "最小外接矩输出应为 5 元旋转框");
                Require(detsOneH[2]["mask_rle"] == null, "最小外接矩输出不应包含 mask_rle");
                Require(Math.Abs(newPadBbox[0].Value<double>() - 152.0) <= 1e-4 &&
                        Math.Abs(newPadBbox[1].Value<double>() - 100.0) <= 1e-4 &&
                        Math.Abs(newPadBbox[2].Value<double>() - 44.0) <= 1e-4 &&
                        Math.Abs(newPadBbox[3].Value<double>() - 24.0) <= 1e-4, "镜像焊盘中心或尺寸偏差过大");

                // 3. 竖直单焊盘：补对侧
                var ioOneV = RunCase(new JArray
                {
                    MakeRboxDet("noumenon", 100, 100, 40, 80, 0),
                    MakeRboxDet("pad", 100, 48, 44, 24, 0, 0.85, 2)
                });
                var detsOneV = (JArray)ioOneV.ResultList[0]["sample_results"];
                Require(detsOneV.Count == 3, "竖直单焊盘应补成3个目标");
                var vBox = (JArray)detsOneV[2]["bbox"];
                Require(Math.Abs(vBox[1].Value<double>() - 152.0) <= 1e-4, "竖直镜像 Y 偏差过大");

                // 4. 斜向 45 度 0 焊盘：按参数补 2 个
                var ioTiltZero = RunCase(
                    new JArray { MakeRboxDet("noumenon", 100, 100, 60, 30, Math.PI * 0.25) },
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
                double dist = Math.Sqrt(
                    Math.Pow(p1b[0].Value<double>() - p2b[0].Value<double>(), 2.0) +
                    Math.Pow(p1b[1].Value<double>() - p2b[1].Value<double>(), 2.0));
                Require(Math.Abs(dist - 75.0) <= 1e-3, "斜向 0 焊盘中心距与设定比例不符");

                // 5. 分类过滤：IC 跳过，空目标全量处理
                var ioIc = RunCase(new JArray { MakeRboxDet("noumenon", 100, 100, 60, 30, 0) }, "IC");
                Require(((JArray)ioIc.ResultList[0]["sample_results"]).Count == 1, "IC 分类不应补焊盘");

                var ioAll = RunCase(
                    new JArray { MakeRboxDet("noumenon", 100, 100, 60, 30, 0) },
                    "IC",
                    new Dictionary<string, object> { ["target_categories"] = new JArray() });
                Require(((JArray)ioAll.ResultList[0]["sample_results"]).Count == 3, "空目标集合应处理全部分类");

                // 6. 无主体安全透传 + 普通 bbox 贴边裁剪
                var ioLone = RunCase(new JArray { MakeRboxDet("pad", 40, 40, 20, 20, 0) });
                Require(((JArray)ioLone.ResultList[0]["sample_results"]).Count == 1, "无主体时不应补充焊盘");

                var ioEdge = RunCase(new JArray { MakeBboxDet("noumenon", 3, 16, 30, 18) }, "电容", null, 60, 50);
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

                // 7. 近似正方形主体双焊盘不变
                var ioNearSqTwo = RunCase(new JArray
                {
                    MakeRboxDet("noumenon", 100, 100, 50, 46, 0),
                    MakeRboxDet("pad", 100, 68, 48, 16, 0, 0.9, 2),
                    MakeRboxDet("pad", 100, 132, 48, 16, 0, 0.91, 2)
                });
                Require(((JArray)ioNearSqTwo.ResultList[0]["sample_results"]).Count == 3, "近正方形双焊盘不应重复补全");

                // 8. 旋转框（含 4 元 with_angle=true）输入生成 5 元 le90 旋转框输出
                var rbox4Body = new JObject
                {
                    ["category_id"] = 1,
                    ["category_name"] = "noumenon",
                    ["score"] = 0.95,
                    ["bbox"] = new JArray(100.0, 100.0, 60.0, 30.0),
                    ["with_bbox"] = true,
                    ["with_angle"] = true,
                    ["angle"] = 0.5,
                    ["with_mask"] = false
                };
                var ioRbox = RunCase(new JArray { rbox4Body });
                var detsRbox = (JArray)ioRbox.ResultList[0]["sample_results"];
                Require(detsRbox.Count == 3, "旋转框 0 焊盘应生成 2 个旋转框焊盘");
                var rbPadBb = (JArray)detsRbox[1]["bbox"];
                Require(rbPadBb.Count == 5 && detsRbox[1]["with_angle"].Value<bool>(), "旋转框输出格式错误");
                Require(rbPadBb[2].Value<double>() >= rbPadBb[3].Value<double>() &&
                        rbPadBb[4].Value<double>() >= -Math.PI * 0.5 - 1e-6 &&
                        rbPadBb[4].Value<double>() < Math.PI * 0.5, "旋转框未满足 le90 规范");

                // 8b. 斜向单侧旋转框精确镜像保尺寸
                var tiltRbBody = MakeRboxDet("noumenon", 100.0, 100.0, 36.0, 20.0, 0.55, 0.95, 1);
                var tiltRbPad = MakeRboxDet("pad", 120.0, 112.0, 24.0, 10.5, -0.95, 0.91, 2);
                var ioTiltRb = RunCase(new JArray { tiltRbBody, tiltRbPad });
                var detsTiltRb = (JArray)ioTiltRb.ResultList[0]["sample_results"];
                Require(detsTiltRb.Count == 3, "斜向单旋转框应生成镜像焊盘");
                var genRb = (JArray)detsTiltRb[2]["bbox"];
                Require(Math.Abs(genRb[2].Value<double>() - 24.0) <= 1e-4 &&
                        Math.Abs(genRb[3].Value<double>() - 10.5) <= 1e-4 &&
                        genRb[4].Value<double>() >= -Math.PI * 0.5 - 1e-6 &&
                        genRb[4].Value<double>() < Math.PI * 0.5, "斜向单旋转框镜像未保持原尺寸或 le90 规范");

                // 9. 普通 bbox 贴合与重叠保宽
                var ioFlushH = RunCase(
                    new JArray
                    {
                        MakeBboxDet("noumenon", 15.0, 16.0, 37.0, 21.0),
                        MakeBboxDet("pad", 6.0, 14.0, 9.0, 26.0, 0.9, 2)
                    },
                    "电容", null, 68, 60);
                var detsFlushH = (JArray)ioFlushH.ResultList[0]["sample_results"];
                Require(detsFlushH.Count == 3, "普通 bbox 水平单焊盘应补成3个");
                var bbFlushH = (JArray)detsFlushH[2]["bbox"];
                Require(bbFlushH.Count == 4 && !detsFlushH[2]["with_angle"].Value<bool>() && !detsFlushH[2]["with_mask"].Value<bool>(), "普通 bbox 输出格式错误");
                Require(Math.Abs(bbFlushH[0].Value<double>() - 52.0) <= 0.1 &&
                        Math.Abs(bbFlushH[2].Value<double>() - 9.0) <= 0.1 &&
                        Math.Abs(bbFlushH[3].Value<double>() - 26.0) <= 0.1, "普通 bbox 水平镜像焊盘位置或尺寸有误");

                var ioFlushV = RunCase(
                    new JArray
                    {
                        MakeBboxDet("noumenon", 36.0, 11.0, 21.0, 37.0),
                        MakeBboxDet("pad", 33.0, 48.0, 27.0, 11.0, 0.9, 2)
                    },
                    "电容", null, 68, 67);
                var detsFlushV = (JArray)ioFlushV.ResultList[0]["sample_results"];
                var bbFlushV = (JArray)detsFlushV[2]["bbox"];
                Require(Math.Abs(bbFlushV[1].Value<double>() - 0.0) <= 0.1 &&
                        Math.Abs(bbFlushV[2].Value<double>() - 27.0) <= 0.1 &&
                        Math.Abs(bbFlushV[3].Value<double>() - 11.0) <= 0.1, "普通 bbox 竖直镜像焊盘未紧贴主体或高度缩小");

                var ioOverlap = RunCase(
                    new JArray
                    {
                        MakeBboxDet("noumenon", 40.0, 40.0, 40.0, 20.0),
                        MakeBboxDet("pad", 32.0, 38.0, 10.0, 24.0, 0.9, 2)
                    },
                    "电容", null, 120, 100);
                var detsOverlap = (JArray)ioOverlap.ResultList[0]["sample_results"];
                var bbOverlap = (JArray)detsOverlap[2]["bbox"];
                Require(Math.Abs(bbOverlap[0].Value<double>() - 80.0) <= 0.1 &&
                        Math.Abs(bbOverlap[2].Value<double>() - 10.0) <= 0.1, "普通 bbox 重叠镜像焊盘未保持原宽度");

                // 10. 第二路分类按 index 优先、缺失回退 origin_index 匹配
                using (var matT = new Mat(200, 200, MatType.CV_8UC3, Scalar.Black))
                {
                    var imgT = new ModuleImage(matT, matT, new TransformationState(200, 200), 0);
                    var modT = new PadPostProcess(1, "PadPostProcess", new Dictionary<string, object>(), new ExecutionContext());
                    var clsListT = new JArray
                    {
                        new JObject
                        {
                            ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                            ["sample_results"] = new JArray { new JObject { ["category_id"] = 0, ["category_name"] = "IC", ["score"] = 0.99 } }
                        },
                        new JObject
                        {
                            ["type"] = "local", ["index"] = 1, ["origin_index"] = 0,
                            ["sample_results"] = new JArray { new JObject { ["category_id"] = 1, ["category_name"] = "电容", ["score"] = 0.99 } }
                        }
                    };
                    var mainListT = new JArray
                    {
                        new JObject
                        {
                            ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                            ["sample_results"] = new JArray { MakeRboxDet("noumenon", 100, 100, 60, 30, 0) }
                        },
                        new JObject
                        {
                            ["type"] = "local", ["index"] = 5, ["origin_index"] = 0,
                            ["sample_results"] = new JArray { MakeRboxDet("noumenon", 100, 100, 60, 30, 0) }
                        }
                    };
                    modT.ExtraInputsIn.Add(new ModuleChannel(new List<ModuleImage> { imgT }, clsListT));
                    var ioTrans = modT.Process(new List<ModuleImage> { imgT }, mainListT);
                    Require(((JArray)ioTrans.ResultList[0]["sample_results"]).Count == 1 &&
                            ((JArray)ioTrans.ResultList[1]["sample_results"]).Count == 1,
                            "第二路分类 index 优先、缺失回退 origin_index 匹配异常");
                }

                // 11. 跨分支 transform 匹配与隔离
                using (var matC = new Mat(100, 100, MatType.CV_8UC3, Scalar.Black))
                {
                    Func<int, int, int, int, int, int, double, double, bool, bool, JObject> makeTf =
                        (cx, cy, cw, ch, ow, oh, tx, ty, reverseOrder, negZero) =>
                        {
                            double z = negZero ? -0.0 : 0.0;
                            if (!reverseOrder)
                            {
                                return new JObject
                                {
                                    ["original_width"] = ow,
                                    ["original_height"] = oh,
                                    ["crop_box"] = new JArray(cx, cy, cw, ch),
                                    ["affine_2x3"] = new JArray(1.0, z, tx, z, 1.0, ty),
                                    ["output_size"] = new JArray(cw, ch)
                                };
                            }
                            return new JObject
                            {
                                ["output_size"] = new JArray(cw, ch),
                                ["affine_2x3"] = new JArray(1.0, z, tx, z, 1.0, negZero ? -0.0 : ty),
                                ["crop_box"] = new JArray(cx, cy, cw, ch),
                                ["original_height"] = oh,
                                ["original_width"] = ow
                            };
                        };

                    var imgsC = new List<ModuleImage>
                    {
                        new ModuleImage(matC, matC, new TransformationState(100, 100), 0),
                        new ModuleImage(matC, matC, new TransformationState(100, 100), 1)
                    };

                    // 11a. 过滤分流导致 index 重排错位 + 字段顺序与 -0.0 归一差异
                    {
                        var mod = new PadPostProcess(1, "PadPostProcess", new Dictionary<string, object>(), new ExecutionContext());
                        var clsList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                                ["transform"] = makeTf(0, 0, 100, 100, 300, 300, 0.0, 0.0, false, true),
                                ["sample_results"] = new JArray { new JObject { ["category_id"] = 0, ["category_name"] = "IC-SOT", ["score"] = 0.99 } }
                            },
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 1, ["origin_index"] = 0,
                                ["transform"] = makeTf(100, 0, 100, 100, 300, 300, -100.0, 0.0, false, true),
                                ["sample_results"] = new JArray { new JObject { ["category_id"] = 1, ["category_name"] = "电阻", ["score"] = 0.99 } }
                            },
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 2, ["origin_index"] = 0,
                                ["transform"] = makeTf(200, 0, 100, 100, 300, 300, -200.0, 0.0, false, false),
                                ["sample_results"] = new JArray { new JObject { ["category_id"] = 0, ["category_name"] = "IC-SOT", ["score"] = 0.99 } }
                            }
                        };
                        var mainList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                                ["transform"] = makeTf(100, 0, 100, 100, 300, 300, -100.0, -0.0, true, false),
                                ["sample_results"] = new JArray
                                {
                                    MakeRboxDet("noumenon", 50, 50, 40, 20, 0),
                                    MakeRboxDet("pad", 24, 50, 12, 22, 0, 0.9, 2)
                                }
                            },
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 1, ["origin_index"] = 0,
                                ["transform"] = makeTf(200, 0, 100, 100, 300, 300, -200.0, -0.0, true, true),
                                ["sample_results"] = new JArray
                                {
                                    MakeRboxDet("noumenon", 50, 50, 40, 20, 0),
                                    MakeRboxDet("pad", 24, 50, 12, 22, 0, 0.9, 2)
                                }
                            }
                        };
                        mod.ExtraInputsIn.Add(new ModuleChannel(imgsC, clsList));
                        var ioOut = mod.Process(imgsC, mainList);
                        Require(((JArray)ioOut.ResultList[0]["sample_results"]).Count == 3 &&
                                ((JArray)ioOut.ResultList[1]["sample_results"]).Count == 2,
                                "过滤重排后按 (origin_index, transform) 区分电阻与 IC-SOT 失败");
                    }

                    // 11b. 裁图级 cls_results 缺失对应 transform 时直接跳过不回退到 index/origin_index
                    {
                        var mod = new PadPostProcess(1, "PadPostProcess", new Dictionary<string, object>(), new ExecutionContext());
                        var clsList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                                ["transform"] = makeTf(0, 0, 100, 100, 300, 300, 0.0, 0.0, false, false),
                                ["sample_results"] = new JArray { new JObject { ["category_id"] = 1, ["category_name"] = "电阻", ["score"] = 0.99 } }
                            }
                        };
                        var mainList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                                ["transform"] = makeTf(100, 100, 100, 100, 300, 300, -100.0, -100.0, false, false),
                                ["sample_results"] = new JArray { MakeRboxDet("noumenon", 50, 50, 40, 20, 0) }
                            }
                        };
                        mod.ExtraInputsIn.Add(new ModuleChannel(imgsC, clsList));
                        var ioOut = mod.Process(imgsC, mainList);
                        Require(((JArray)ioOut.ResultList[0]["sample_results"]).Count == 1,
                                "裁图级分类缺失对应 transform 时不应回退到 index/origin_index");
                    }

                    // 11c. 多原图 batch 相同 transform 按 (origin_index, transform) 隔离不串图
                    {
                        var mod = new PadPostProcess(1, "PadPostProcess", new Dictionary<string, object>(), new ExecutionContext());
                        var sameTf = makeTf(0, 0, 100, 100, 200, 200, 0.0, 0.0, false, false);
                        var clsList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                                ["transform"] = sameTf.DeepClone(),
                                ["sample_results"] = new JArray { new JObject { ["category_id"] = 0, ["category_name"] = "IC-SOT", ["score"] = 0.99 } }
                            },
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 1, ["origin_index"] = 1,
                                ["transform"] = sameTf.DeepClone(),
                                ["sample_results"] = new JArray { new JObject { ["category_id"] = 1, ["category_name"] = "电阻", ["score"] = 0.99 } }
                            }
                        };
                        var mainList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 1, ["origin_index"] = 0,
                                ["transform"] = sameTf.DeepClone(),
                                ["sample_results"] = new JArray { MakeRboxDet("noumenon", 50, 50, 40, 20, 0) }
                            },
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 1,
                                ["transform"] = sameTf.DeepClone(),
                                ["sample_results"] = new JArray { MakeRboxDet("noumenon", 50, 50, 40, 20, 0) }
                            }
                        };
                        mod.ExtraInputsIn.Add(new ModuleChannel(imgsC, clsList));
                        var ioOut = mod.Process(imgsC, mainList);
                        Require(((JArray)ioOut.ResultList[0]["sample_results"]).Count == 1 &&
                                ((JArray)ioOut.ResultList[1]["sample_results"]).Count == 3,
                                "多原图 batch 相同 transform 应按 (origin_index, transform) 隔离");
                    }

                    // 11d. 整图单条无裁剪分类配合裁图子图主结果可正确继承整图分类
                    {
                        var mod = new PadPostProcess(1, "PadPostProcess", new Dictionary<string, object>(), new ExecutionContext());
                        var clsList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                                ["transform"] = makeTf(0, 0, 200, 200, 200, 200, 0.0, 0.0, false, false),
                                ["sample_results"] = new JArray { new JObject { ["category_id"] = 2, ["category_name"] = "电容", ["score"] = 0.99 } }
                            }
                        };
                        var mainList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                                ["transform"] = makeTf(20, 20, 100, 100, 200, 200, -20.0, -20.0, false, false),
                                ["sample_results"] = new JArray { MakeRboxDet("noumenon", 50, 50, 40, 20, 0) }
                            }
                        };
                        mod.ExtraInputsIn.Add(new ModuleChannel(imgsC, clsList));
                        var ioOut = mod.Process(imgsC, mainList);
                        Require(((JArray)ioOut.ResultList[0]["sample_results"]).Count == 3,
                                "整图单条无裁剪分类应由裁图子图正确继承");
                    }

                    // 11e. 同原图同 transform 多副本冲突时退回 index 区分
                    {
                        var mod = new PadPostProcess(1, "PadPostProcess", new Dictionary<string, object>(), new ExecutionContext());
                        var sameTf = makeTf(0, 0, 100, 100, 200, 200, 0.0, 0.0, false, false);
                        var clsList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                                ["transform"] = sameTf.DeepClone(),
                                ["sample_results"] = new JArray { new JObject { ["category_id"] = 0, ["category_name"] = "IC-SOT", ["score"] = 0.99 } }
                            },
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 1, ["origin_index"] = 0,
                                ["transform"] = sameTf.DeepClone(),
                                ["sample_results"] = new JArray { new JObject { ["category_id"] = 1, ["category_name"] = "电阻", ["score"] = 0.99 } }
                            }
                        };
                        var mainList = new JArray
                        {
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 0, ["origin_index"] = 0,
                                ["transform"] = sameTf.DeepClone(),
                                ["sample_results"] = new JArray { MakeRboxDet("noumenon", 50, 50, 40, 20, 0) }
                            },
                            new JObject
                            {
                                ["type"] = "local", ["index"] = 1, ["origin_index"] = 0,
                                ["transform"] = sameTf.DeepClone(),
                                ["sample_results"] = new JArray { MakeRboxDet("noumenon", 50, 50, 40, 20, 0) }
                            }
                        };
                        mod.ExtraInputsIn.Add(new ModuleChannel(imgsC, clsList));
                        var ioOut = mod.Process(imgsC, mainList);
                        Require(((JArray)ioOut.ResultList[0]["sample_results"]).Count == 1 &&
                                ((JArray)ioOut.ResultList[1]["sample_results"]).Count == 3,
                                "同原图同 transform 多副本冲突时应退回 index 区分");
                    }
                }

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
