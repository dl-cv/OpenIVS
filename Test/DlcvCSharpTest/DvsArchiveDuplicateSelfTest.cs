using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using DlcvModules;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DlcvCSharpTest
{
    internal static class DvsArchiveDuplicateSelfTest
    {
        public static int Run()
        {
            try
            {
                VerifyIdenticalModelDataIsReused();
                VerifyDifferentModelDataIsRejected();
                VerifyIdenticalPipelineDataIsReused();
                VerifyDifferentPipelineDataIsRejected();
                VerifyLegacyIndexDoesNotOverrideArchiveSource();
                VerifyReadArchivePackageSupportsCustomOverridesAndContexts();
                Console.WriteLine("DVS 归档内容与内存来源检查通过");
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("DVS 同名模型内容检查失败：" + ex.Message);
                return 1;
            }
        }

        private static void VerifyIdenticalModelDataIsReused()
        {
            byte[] modelData = Encoding.ASCII.GetBytes("same-model");
            byte[] archive = BuildArchive(
                new[] { "pipeline.json", "model.dvt", "./MODEL.DVT" },
                new[] { Encoding.UTF8.GetBytes("{\"nodes\":[]}"), modelData, modelData });
            IDictionary entries = ReadArchiveEntries(archive);
            if (entries.Count != 1)
                throw new InvalidOperationException("相同内容未复用为一份模型数据");
        }

        private static void VerifyDifferentModelDataIsRejected()
        {
            byte[] archive = BuildArchive(
                new[] { "pipeline.json", "model.dvt", "./MODEL.DVT" },
                new[]
                {
                    Encoding.UTF8.GetBytes("{\"nodes\":[]}"),
                    Encoding.ASCII.GetBytes("model-a"),
                    Encoding.ASCII.GetBytes("model-b"),
                });
            try
            {
                ReadArchiveEntries(archive);
            }
            catch (InvalidDataException ex)
            {
                if (ex.Message.Contains("同名但内容不同"))
                    return;
                throw;
            }
            throw new InvalidOperationException("同名但内容不同的模型未报错");
        }

        private static void VerifyIdenticalPipelineDataIsReused()
        {
            byte[] pipeline = Encoding.UTF8.GetBytes("{\"nodes\":[]}");
            byte[] archive = BuildArchive(
                new[] { "pipeline.json", "./PIPELINE.JSON", "model.dvt" },
                new[] { pipeline, pipeline, Encoding.ASCII.GetBytes("model") });
            IDictionary entries = ReadArchiveEntries(archive);
            if (entries.Count != 1)
                throw new InvalidOperationException("相同流程内容未正确加载");
        }

        private static void VerifyDifferentPipelineDataIsRejected()
        {
            byte[] archive = BuildArchive(
                new[] { "pipeline.json", "./PIPELINE.JSON" },
                new[]
                {
                    Encoding.UTF8.GetBytes("{\"nodes\":[]}"),
                    Encoding.UTF8.GetBytes("{\"nodes\":[{}]}"),
                });
            try
            {
                ReadArchiveEntries(archive);
            }
            catch (InvalidDataException ex)
            {
                if (ex.Message.Contains("同名但内容不同"))
                    return;
                throw;
            }
            throw new InvalidOperationException("同名但内容不同的流程文件未报错");
        }


        private static void VerifyLegacyIndexDoesNotOverrideArchiveSource()
        {
            var pipeline = new JObject
            {
                ["nodes"] = new JArray
                {
                    new JObject
                    {
                        ["id"] = 7,
                        ["type"] = "model/det",
                        ["properties"] = new JObject
                        {
                            ["model_path"] = "models/model.dvt",
                            ["model_index"] = 123
                        }
                    }
                }
            };
            byte[] archive = BuildArchive(
                new[] { "pipeline.json", "models/model.dvt" },
                new[]
                {
                    Encoding.UTF8.GetBytes(pipeline.ToString(Formatting.None)),
                    Encoding.ASCII.GetBytes("archived-model-data")
                });

            MethodInfo readArchive = typeof(DvsModel).GetMethod(
                "ReadArchive",
                BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo buildModelSources = typeof(DvsModel).GetMethod(
                "BuildModelSources",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (readArchive == null || buildModelSources == null)
                throw new MissingMethodException(typeof(DvsModel).FullName, "ReadArchive/BuildModelSources");

            using (var stream = new MemoryStream(archive, false))
            {
                object[] readArguments = { stream, null, null };
                try
                {
                    readArchive.Invoke(null, readArguments);
                    var parsedPipeline = (JObject)readArguments[1];
                    object sources = buildModelSources.Invoke(
                        null,
                        new[] { parsedPipeline, readArguments[2], "archive-source-selftest" });
                    var sourceMap = sources as IDictionary;
                    var properties = (JObject)parsedPipeline["nodes"]?[0]?["properties"];
                    if (sourceMap == null || !sourceMap.Contains(7))
                        throw new InvalidOperationException("归档模型数据未登记为节点内存来源");
                    if (properties == null || properties["model_index"] != null)
                        throw new InvalidOperationException("归档遗留 model_index 未被移除");
                    if (!string.Equals(properties.Value<string>("model_name"), "model.dvt", StringComparison.Ordinal))
                        throw new InvalidOperationException("归档模型名称未保留");
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    throw ex.InnerException;
                }
            }
        }

        private static void VerifyReadArchivePackageSupportsCustomOverridesAndContexts()
        {
            var pipeline = new JObject
            {
                ["nodes"] = new JArray
                {
                    new JObject { ["id"] = 1, ["type"] = "input/frontend_image", ["outputs"] = new JArray { new JObject { ["type"] = "image_chan", ["links"] = new JArray(1) } } },
                    new JObject { ["id"] = 2, ["type"] = "input/build_results", ["properties"] = new JObject { ["category_name"] = "ok", ["score"] = 0.9, ["bbox_x"] = 1, ["bbox_y"] = 1, ["bbox_w"] = 2, ["bbox_h"] = 2 },
                        ["inputs"] = new JArray { new JObject { ["type"] = "image_chan", ["link"] = 1 } },
                        ["outputs"] = new JArray { new JObject { ["type"] = "image_chan", ["links"] = new JArray(2) }, new JObject { ["type"] = "result_chan", ["links"] = new JArray(3) } } },
                    new JObject { ["id"] = 3, ["type"] = "model/det", ["properties"] = new JObject { ["model_path"] = "models/a.dvt" } },
                    new JObject { ["id"] = 4, ["type"] = "model/det", ["properties"] = new JObject { ["model_path"] = "models/b.dvt" } },
                    new JObject { ["id"] = 5, ["type"] = "output/return_json", ["inputs"] = new JArray { new JObject { ["type"] = "image_chan", ["link"] = 2 }, new JObject { ["type"] = "result_chan", ["link"] = 3 } } }
                }
            };
            byte[] archive = BuildArchive(
                new[] { "pipeline.json", "models/a.dvt", "models/b.dvt" },
                new[] { Encoding.UTF8.GetBytes(pipeline.ToString(Formatting.None)), Encoding.ASCII.GetBytes("a"), Encoding.ASCII.GetBytes("b") });
            string tempDir = Path.Combine(Path.GetTempPath(), "openivs-dvs-pkg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string dvstPath = Path.Combine(tempDir, "sample.dvst"), dvspPath = Path.Combine(tempDir, "sample.dvsp");
                File.WriteAllBytes(dvstPath, archive);
                File.WriteAllBytes(dvspPath, archive);
                bool rejectedDvsp = false;
                try { DvsModel.ReadArchivePackage(dvspPath); } catch (NotSupportedException) { rejectedDvsp = true; }
                if (!rejectedDvsp) throw new InvalidOperationException("ReadArchivePackage 未拒绝 .dvsp");

                DvsArchivePackage pkg = DvsModel.ReadArchivePackage(dvstPath);
                if (!pkg.HasModelSource(3) || !pkg.HasModelSource(4) || pkg.HasModelSource(99))
                    throw new InvalidOperationException("HasModelSource 结果异常");
                var nodes = pkg.CreateNodes();
                var ctx = new ExecutionContext();
                pkg.ApplyModelSources(ctx, new[] { 4 });
                var sources = ctx.Get<IDictionary>("flow_model_sources", null);
                if (sources == null || sources[3] == null || !sources.Contains(4) || sources[4] != null)
                    throw new InvalidOperationException("ApplyModelSources 覆盖标记异常");
                // 验证同一上下文复用时全部排除会清空 flow_model_sources。
                pkg.ApplyModelSources(ctx, new[] { 3, 4 });
                if (ctx.Get<IDictionary>("flow_model_sources", null) != null)
                    throw new InvalidOperationException("复用上下文全部排除时未清空 flow_model_sources");

                var loadCtx = new ExecutionContext();
                pkg.ApplyModelSources(loadCtx, new[] { 4 });
                var loadNodes = pkg.CreateNodes();
                loadNodes.Add(new Dictionary<string, object>
                {
                    ["id"] = 99,
                    ["type"] = "model/det",
                    ["properties"] = new Dictionary<string, object> { ["model_path"] = "missing.dvt" }
                });
                var loadReport = new GraphExecutor(loadNodes, loadCtx).LoadModels();
                var modelItems = loadReport["models"] as JArray;
                if (modelItems == null || modelItems.Count != 3)
                    throw new InvalidOperationException("LoadModels 返回模型数量异常");
                if (modelItems[1]["status_message"]?.ToString().Contains("流程模型节点缺少内存数据") == true)
                    throw new InvalidOperationException("显式排除节点不应报缺少内存数据");
                if (modelItems[2]["status_message"]?.ToString().Contains("流程模型节点缺少内存数据: 99") != true)
                    throw new InvalidOperationException("未登记归档节点应报缺少内存数据");

                nodes.RemoveAll(n => Convert.ToInt32(n["id"]) == 3 || Convert.ToInt32(n["id"]) == 4);
                using (var mat = new OpenCvSharp.Mat(8, 8, OpenCvSharp.MatType.CV_8UC3, OpenCvSharp.Scalar.Black))
                {
                    ctx.Set("frontend_image_mat", mat);
                    var outputs = new GraphExecutor(nodes, ctx).Run();
                    if (!outputs.ContainsKey(2) || !outputs[2].ContainsKey("result_list"))
                        throw new InvalidOperationException("GraphExecutor 未返回中间节点输出");
                }
                pkg.ReleaseBinaryModels();
            }
            finally { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
        }

        private static byte[] BuildArchive(string[] fileNames, byte[][] fileData)
        {
            if (fileNames.Length != fileData.Length)
                throw new ArgumentException("文件名与数据数量不一致");

            var fileSizes = new JArray();
            foreach (byte[] data in fileData)
                fileSizes.Add(data.Length);
            var header = new JObject
            {
                ["file_list"] = new JArray(fileNames),
                ["file_size"] = fileSizes,
            };

            using (var stream = new MemoryStream())
            {
                WriteBytes(stream, Encoding.ASCII.GetBytes("DV\n"));
                WriteBytes(stream, Encoding.UTF8.GetBytes(header.ToString(Formatting.None) + "\n"));
                foreach (byte[] data in fileData)
                    WriteBytes(stream, data);
                return stream.ToArray();
            }
        }

        private static IDictionary ReadArchiveEntries(byte[] archive)
        {
            MethodInfo readArchive = typeof(DvsModel).GetMethod(
                "ReadArchive",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (readArchive == null)
                throw new MissingMethodException(typeof(DvsModel).FullName, "ReadArchive");

            using (var stream = new MemoryStream(archive, false))
            {
                object[] arguments = { stream, null, null };
                try
                {
                    readArchive.Invoke(null, arguments);
                }
                catch (TargetInvocationException ex) when (ex.InnerException != null)
                {
                    throw ex.InnerException;
                }
                return (IDictionary)arguments[2];
            }
        }

        private static void WriteBytes(Stream stream, byte[] data)
        {
            stream.Write(data, 0, data.Length);
        }
    }
}
