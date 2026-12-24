using System;
using System.Collections.Generic;
using DlcvModules;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvCSharpTest
{
    internal static class CategoryAreaSelfTest
    {
        public static int Run()
        {
            int failures = 0;
            void Check(Action test)
            {
                try { test(); }
                catch (Exception ex) { failures++; Console.WriteLine(test.Method.Name + " 失败 " + ex); }
            }

            GraphExecutor.EnsureModulesRegistered();
            Check(TestGrouping);
            Check(TestBinding);
            Check(TestWithoutImages);
            Check(TestInvalidDetections);
            Check(TestOverflow);
            Check(TestExtraInfo);
            Check(TestThresholds);
            Check(TestChainedNodes);
            Check(TestAreaSources);
            Check(TestInvalidProperties);
            Check(TestFlow);
            Console.WriteLine(failures == 0 ? "计算类别面积节点自测通过" : "计算类别面积自测失败数 " + failures);
            return failures == 0 ? 0 : 1;
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static CategoryArea Node(object category = null, object min = null, object max = null)
        {
            return new CategoryArea(1, properties: new Dictionary<string, object>
            {
                ["category_name"] = category ?? "", ["min_area"] = min ?? "", ["max_area"] = max ?? ""
            });
        }

        private static void TestGrouping()
        {
            using (var image = new Mat(40, 40, MatType.CV_8UC3, Scalar.Black))
            using (var second = image.Clone())
            {
                var images = new List<ModuleImage>
                {
                    new ModuleImage(image, image, new TransformationState(40, 40), 1),
                    new ModuleImage(second, null, new TransformationState(40, 40), 2)
                };
                var input = JArray.Parse(@"[
                    {'type':'local','index':0,'origin_index':1,'sample_results':[{'area':40}]},
                    {'type':'local','index':0,'sample_results':[{'area':60}]}]");
                var pure = Node("  ");
                var rows = pure.Process(images, input).ResultList;
                Require(rows.Count == 3 && (int)rows[2]["origin_index"] == 2 && (int)rows[2]["index"] == 1,
                    "原图编号与位置重合时仍应补齐空图");
                var empty = rows[2];
                Require((long)empty["image_id"] == images[1].ImageId && empty["transform"] is JObject &&
                    !empty["sample_results"].HasValues && (double)empty["extra_info"]["category_area"] == 0, "空图信息错误");
                Require(empty["ok"] == null && empty["reason"] == null && pure.ScalarOutputsByName.Count == 0, "无阈值不判定");
                Require((double)rows[0]["extra_info"]["category_area"] == 100 &&
                    (double)rows[1]["extra_info"]["category_area"] == 100, "位置索引未映射到原图");
                var minimum = Node(min: "1e-7");
                var checkedRows = minimum.Process(images, input).ResultList;
                Require((bool)checkedRows[0]["ok"] && !(bool)checkedRows[2]["ok"] && !(bool)minimum.ScalarOutputsByName["ok"] &&
                    (string)checkedRows[2]["reason"][0] == "全部类别总面积为 0 < 最小阈值 1e-07", "空图下限判定错误");
            }
        }

        private static void TestBinding()
        {
            using (var image = new Mat(40, 40, MatType.CV_8UC1, Scalar.Black))
            using (var second = image.Clone())
            {
                var first = new ModuleImage(image, null, new TransformationState(40, 40));
                var other = new ModuleImage(second, null, new TransformationState(40, 40));
                var crop = first.DeriveCrop(image, new TransformationState(40, 40, new[] { 1, 2, 10, 10 }));
                var images = new List<ModuleImage> { first, other, crop };
                var input = JArray.Parse(@"[
                    {'type':'local','index':0,'origin_index':0,'sample_results':[{'area':7}]},
                    {'type':'global'}, {'type':'local','sample_results':[{'area':3}]},
                    {'type':'local','index':1,'origin_index':0,'sample_results':[{'area':2}]}]");
                input[0]["image_id"] = other.ImageId;
                input[2]["image_id"] = first.ImageId;
                input[3]["transform"] = FlowIndex.TransformStateToJObject(crop.TransformState);
                var rows = Node().Process(images, input).ResultList;
                Require(rows.Count == 4 && (double)rows[0]["extra_info"]["category_area"] == 7 &&
                    JToken.DeepEquals(rows[1], input[1]) && (double)rows[2]["extra_info"]["category_area"] == 5 &&
                    (double)rows[3]["extra_info"]["category_area"] == 5 && (int)rows[3]["index"] == 2 &&
                    (int)input[3]["index"] == 1, "同编号独立原图、共享裁图或旧位置绑定错误 " + rows);
                rows = Node().Process(images, new JArray(input[2])).ResultList;
                Require(rows.Count == 2 && (long)rows[1]["image_id"] == other.ImageId, "仅有 image_id 时误补空图");
                images.Insert(0, null);
                rows = Node().Process(images, null).ResultList;
                Require(rows.Count == 2 && (int)rows[0]["index"] == 1 && (int)rows[1]["index"] == 2, "空引用导致位置偏移");
                images.RemoveAt(0);
                images[0] = new ModuleImage(image, null, first.TransformState, 8);
                input[3]["origin_index"] = 8;
                rows = Node().Process(images, new JArray(input[3])).ResultList;
                Require(rows.Count == 2 && (int)rows[0]["index"] == 0 && (int)rows[1]["index"] == 1, "原图编号应优先于旧位置");
            }
        }

        private static void TestWithoutImages()
        {
            var input = JArray.Parse(@"[
                {'type':'local','image_id':4000000000,'sample_results':[{'category_name':0,'area':2},{'area':9}]},
                {'type':'local','image_id':2,'sample_results':[{'category_name':'0','area':3}]},
                {'type':'local','image_id':'4000000000','sample_results':[{'category_name':0.0,'area':5}]}]");
            foreach (var category in new object[] { 0, " 0 " })
            {
                var rows = Node(category).Process(null, input).ResultList;
                Require((double)rows[0]["extra_info"]["category_areas"]["0"] == 7 &&
                    (double)rows[1]["extra_info"]["category_area"] == 3, "无图输入串算或数字类别 0 丢失");
            }
        }

        private static void TestInvalidDetections()
        {
            var input = JArray.Parse(@"[{'type':'local','sample_results':[null,3,'bad',
                {'area':NaN,'bbox':[0,0,2,3]}, {'area':4,'bbox':{'w':Infinity,'h':2}},
                {'category_name':'B','bbox':[0,-Infinity,2,2]}]}]");
            var row = Node().Process(null, input).ResultList[0];
            var samples = (JArray)row["sample_results"];
            Require(samples.Count == 3 && samples[0]["area"] == null && samples[1]["bbox"] == null &&
                samples[2]["bbox"] == null && (double)row["extra_info"]["category_area"] == 10 &&
                input[0]["sample_results"][3]["area"] != null && !row.ToString().Contains("Infinity"), "无效检测未清洗");
        }

        private static void TestOverflow()
        {
            try { Node().Process(null, JArray.Parse("[{'type':'local','sample_results':[{'area':1e308},{'area':1e308}]}]")); }
            catch (ArgumentException ex) when (ex.Message.Contains("总面积")) { return; }
            throw new Exception("总面积溢出未报错");
        }

        private static void TestExtraInfo()
        {
            var input = JArray.Parse(@"[
                {'type':'local','index':0,'origin_index':1,'sample_results':[{'category_name':1.0,'area':40}],
                 'extra_info':{'part':1,'category_areas':{'A':2}}},
                {'type':'local','index':1,'origin_index':1,'sample_results':[{'area':60}],
                 'extra_info':{'part':2,'other':3,'category_areas':{'B':4}}}]");
            var rows = Node().Process(null, input).ResultList;
            var first = rows[0]["extra_info"];
            var second = rows[1]["extra_info"];
            Require((int)first["part"] == 1 && first["other"] == null && (int)second["part"] == 2 &&
                (int)second["other"] == 3, "同组条目相互覆盖");
            Require((double)first["category_area"] == 100 && (double)second["category_area"] == 100 &&
                (double)first["category_areas"]["B"] == 4 && (double)second["category_areas"]["A"] == 2 &&
                (double)second["category_areas"]["*"] == 100, "组内类别面积未合并");
            var failed = Node(max: 50).Process(null, input).ResultList;
            failed[0]["reason"][0] = "修改";
            Require((string)failed[1]["reason"][0] == "全部类别总面积为 100 > 最大阈值 50" &&
                input[0]["reason"] == null, "判定原因共享或覆盖输入");
            input[0]["reason"] = "上游";
            input[1]["reason"] = new JArray("上游", null, "", "另一原因");
            Require(JToken.DeepEquals(Node(min: 0).Process(null, input).ResultList[0]["reason"],
                new JArray("上游", "另一原因")), "上游原因顺序或去重错误");
            var numeric = Node(1).Process(null, input).ResultList;
            Require((double)numeric[0]["extra_info"]["category_areas"]["1"] == 40, "数字类别面积错误");
            first["category_areas"]["A"] = 9;
            Require((int)second["category_areas"]["A"] == 2 && input[0]["extra_info"]["category_area"] == null, "修改污染其他条目或输入");
        }

        private static void TestThresholds()
        {
            var input = JArray.Parse(@"[{'type':'local','index':0,'sample_results':[{'area':1e-7}]}]");
            var node = Node(min: " 1e-7 ", max: 1e-7);
            var row = node.Process(null, input).ResultList[0];
            Require((bool)row["ok"] && row["reason"].Type == JTokenType.Null &&
                (bool)node.ScalarOutputsByName["ok"] && (string)node.ScalarOutputsByName["reason"] == "", "闭区间端点应通过");
            node.Properties.Clear();
            row = node.Process(null, input).ResultList[0];
            Require(row["ok"] == null && node.ScalarOutputsByName.Count == 0, "重复执行残留上次判定");
            row = Node(max: "-0.0").Process(null, input).ResultList[0];
            Require(!(bool)row["ok"] && (string)row["reason"][0] == "全部类别总面积为 1e-07 > 最大阈值 0", "极小面积显示错误");
            input[0]["sample_results"][0]["category_name"] = "Ab";
            input[0]["sample_results"][0]["area"] = 1e15;
            row = Node("　Ab　", max: -0.0).Process(null, input).ResultList[0];
            Require((string)row["reason"][0] == "类别Ab总面积为 1000000000000000 > 最大阈值 0", "大数或负零格式错误");
            row = Node(min: double.MaxValue).Process(null, input).ResultList[0];
            Require(((string)row["reason"][0]).EndsWith("1.7976931348623157e+308"), "最大有限阈值格式错误");
        }

        private static void TestChainedNodes()
        {
            var input = JArray.Parse(@"[{'type':'local','index':0,'ok':false,'reason':['上游缺陷'],
                'sample_results':[{'category_name':'划痕','area':80},{'category_name':'污渍','area':150.25}]}]");
            var pure = Node("划痕").Process(null, input).ResultList;
            var passed = Node("污渍", 100, 200).Process(null, pure).ResultList;
            foreach (var rows in new[] { pure, passed })
                Require(!(bool)rows[0]["ok"] && JToken.DeepEquals(rows[0]["reason"], input[0]["reason"]) &&
                    JToken.DeepEquals(rows[0]["sample_results"], input[0]["sample_results"]), "上游判定或目标丢失");
            var node = Node("污渍", max: "150");
            var row = node.Process(null, passed).ResultList[0];
            Require((double)row["extra_info"]["category_areas"]["划痕"] == 80 &&
                (double)row["extra_info"]["category_area"] == 150.25, "串联面积错误");
            const string reason = "类别污渍总面积为 150.25 > 最大阈值 150";
            Require(!(bool)row["ok"] && JToken.DeepEquals(row["reason"], new JArray("上游缺陷", reason)) &&
                !(bool)node.ScalarOutputsByName["ok"] && (string)node.ScalarOutputsByName["reason"] == "上游缺陷; " + reason,
                "失败原因未追加或标量错误");
        }

        private static void TestAreaSources()
        {
            var detections = JArray.Parse(@"[
                {'area':12.5,'mask_area':99}, {'area':0,'mask_area':15,'mask_rle':{'width':10,'height':10,'runs':[0,20,80]}},
                {'area':0,'mask_rle':{'width':10,'height':10,'runs':[0,20,80]}}, {'area':0,'bbox':[0,0,10,10]},
                {'bbox':[10,20,30,40]}, {'bbox':[50,50,10,8,0.5]}, {'bbox':{'x1':1,'y1':2,'x2':6,'y2':8}},
                {'area':'NaN','bbox':{'w':3,'h':7}},
                {'bbox':[0,0,4,4],'mask_rle':{'width':2,'height':2,'runs':[4]}},
                {'bbox':[0,0,4,4],'mask_rle':{'width':2,'height':2,'runs':[0,1]}},
                {'area':0,'bbox':[0,0,4,4],'mask_rle':{'width':2,'height':2,'runs':[4]}},
                {'bbox':[0,0,4,4],'mask_array':[[127,128],[255,0]]},
                {'area':0,'bbox':[0,0,4,4],'mask_array':[[0]]},
                {'bbox':[0,0,1e308,10]}, {'bbox':{'x1':'x','y1':1,'x2':3,'y2':5,'w':3,'h':4}}]");
            double[] expected = { 12.5, 15, 20, 0, 1200, 80, 30, 21, 0, 16, 0, 8, 0, 0, 0 };
            var input = new JArray();
            for (int i = 0; i < detections.Count; i++)
                input.Add(FlowIndex.MakeLocalResult(null, new JArray(detections[i]), i));
            var rows = new CategoryArea(1).Process(null, input).ResultList;
            for (int i = 0; i < expected.Length; i++)
                Require((double)rows[i]["extra_info"]["category_area"] == expected[i], "面积来源错误 " + detections[i]);
        }

        private static void TestInvalidProperties()
        {
            foreach (var value in new object[] { -1, true, "NaN", "Inf", "1e309", "1_000", "１２", "1\0", "abc",
                double.NaN, double.PositiveInfinity, new JArray() })
            {
                try { Node(min: value).Process(); }
                catch (ArgumentException) { continue; }
                throw new Exception("未拒绝非法阈值 " + value);
            }
            try { Node(min: 51, max: 50).Process(); throw new Exception("未拒绝倒置的上下限"); }
            catch (ArgumentException) { }
            try { Node().Process(null, JArray.Parse("[{'type':'local','extra_info':'bad'}]")); }
            catch (ArgumentException) { return; }
            throw new Exception("未拒绝非法 extra_info");
        }

        private static void TestFlow()
        {
            Require(ModuleRegistry.Get("post_process/category_area") == typeof(CategoryArea), "未注册计算类别面积");
            var nodes = JArray.Parse(@"[
                {'id':1,'order':1,'type':'input/frontend_image','outputs':[{'type':'image_chan','links':[1]},{'type':'result_chan','links':[2]}]},
                {'id':2,'order':2,'type':'input/build_results','properties':{'category_name':'划痕','bbox_x':1,'bbox_y':1,'bbox_w':10,'bbox_h':5},
                 'inputs':[{'type':'image_chan','link':1},{'type':'result_chan','link':2}],
                 'outputs':[{'type':'image_chan','links':[3]},{'type':'result_chan','links':[4]}]},
                {'id':3,'order':3,'type':'post_process/category_area','properties':{'category_name':'划痕'},
                 'inputs':[{'type':'image_chan','link':3},{'type':'result_chan','link':4}],
                 'outputs':[{'type':'image_chan','links':[5]},{'type':'result_chan','links':[6]}]},
                {'id':4,'order':4,'type':'output/return_json','inputs':[{'type':'image_chan','link':5},{'type':'result_chan','link':6}]}]");
            Require(GraphExecutor.Compile(nodes.ToObject<List<Dictionary<string, object>>>()).Nodes[2].DownstreamNeedsMaskAlways,
                "流程跳过了类别面积所需的掩膜");
            using (var image = new Mat(40, 40, MatType.CV_8UC3, Scalar.Black))
            foreach (var limit in new[] { "", "50", "40" })
            {
                nodes[2]["properties"]["max_area"] = limit;
                var context = new ExecutionContext();
                context.Set("frontend_image_mat", image);
                new GraphExecutor(nodes.ToObject<List<Dictionary<string, object>>>(), context).Run();
                var last = JObject.FromObject(context.Get<Dictionary<string, object>>("frontend_json")["last"]);
                var row = last["by_image"][0];
                Require((double)row["extra_info"]["category_area"] == 50, "流程面积错误");
                if (limit == "")
                    Require(last["okng"] == null && row["ok"] == null && row["reason"] == null, "纯计算流程不应输出判定");
                else
                    Require((bool)row["ok"] == (limit == "50") && (string)last["okng"] == (limit == "50" ? "OK" : "NG"),
                        "流程判定错误 " + last);
                if (limit == "40")
                    Require((string)row["reason"][0] == "类别划痕总面积为 50 > 最大阈值 40", "流程失败原因错误");
            }
        }
    }
}
