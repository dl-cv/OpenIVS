using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
    /// <summary>
    /// 表示从原图到当前图的线性变换状态（仿射：2x3），以及尺寸信息
    /// 仅实现数学变换链路的维护，图像实际变换由具体功能模块完成
    /// </summary>
    public class TransformationState
    {
        public int OriginalWidth { get; private set; }
        public int OriginalHeight { get; private set; }
        public int[] CropBox { get; private set; } // [x, y, w, h] or null
        public double[] AffineMatrix2x3 { get; private set; } // 长度6，按行主序存储
        public int[] OutputSize { get; private set; } // [w, h] or null

        public TransformationState(int originalWidth, int originalHeight, int[] cropBox = null, double[] affine2x3 = null, int[] outputSize = null)
        {
            OriginalWidth = originalWidth;
            OriginalHeight = originalHeight;
            CropBox = cropBox;
            AffineMatrix2x3 = affine2x3;
            OutputSize = outputSize;
        }

        public TransformationState Clone()
        {
            return new TransformationState(
                OriginalWidth,
                OriginalHeight,
                CropBox != null ? (int[])CropBox.Clone() : null,
                AffineMatrix2x3 != null ? (double[])AffineMatrix2x3.Clone() : null,
                OutputSize != null ? (int[])OutputSize.Clone() : null
            );
        }

        public Dictionary<string, object> ToDict()
        {
            var dict = new Dictionary<string, object>();
            dict["original_width"] = OriginalWidth;
            dict["original_height"] = OriginalHeight;
            if (CropBox != null) dict["crop_box"] = new[] { CropBox[0], CropBox[1], CropBox[2], CropBox[3] };
            if (AffineMatrix2x3 != null) dict["affine_2x3"] = (double[])AffineMatrix2x3.Clone();
            if (OutputSize != null) dict["output_size"] = new[] { OutputSize[0], OutputSize[1] };
            return dict;
        }

        public static TransformationState FromDict(Dictionary<string, object> data)
        {
            if (data == null) return null;
            int ow = SafeGetInt(data, "original_width", 0);
            int oh = SafeGetInt(data, "original_height", 0);
            int[] crop = null;
            if (data.TryGetValue("crop_box", out object cropObj))
            {
                if (cropObj is Array cropArr && cropArr.Length >= 4)
                {
                    crop = new int[] { Convert.ToInt32(((Array)cropArr).GetValue(0)), Convert.ToInt32(((Array)cropArr).GetValue(1)), Convert.ToInt32(((Array)cropArr).GetValue(2)), Convert.ToInt32(((Array)cropArr).GetValue(3)) };
                }
                else if (cropObj is JArray jCrop && jCrop.Count >= 4)
                {
                    crop = new int[] { jCrop[0].Value<int>(), jCrop[1].Value<int>(), jCrop[2].Value<int>(), jCrop[3].Value<int>() };
                }
            }
            double[] a23 = null;
            if (data.TryGetValue("affine_2x3", out object a23Obj))
            {
                if (a23Obj is Array a23Arr && a23Arr.Length >= 6)
                {
                    a23 = new double[]
                    {
                        Convert.ToDouble(a23Arr.GetValue(0)), Convert.ToDouble(a23Arr.GetValue(1)), Convert.ToDouble(a23Arr.GetValue(2)),
                        Convert.ToDouble(a23Arr.GetValue(3)), Convert.ToDouble(a23Arr.GetValue(4)), Convert.ToDouble(a23Arr.GetValue(5))
                    };
                }
                else if (a23Obj is JArray jA23 && jA23.Count >= 6)
                {
                    a23 = new double[]
                    {
                        jA23[0].Value<double>(), jA23[1].Value<double>(), jA23[2].Value<double>(),
                        jA23[3].Value<double>(), jA23[4].Value<double>(), jA23[5].Value<double>()
                    };
                }
            }
            int[] osize = null;
            if (data.TryGetValue("output_size", out object osObj))
            {
                if (osObj is Array osArr && osArr.Length >= 2)
                {
                    osize = new int[] { Convert.ToInt32(osArr.GetValue(0)), Convert.ToInt32(osArr.GetValue(1)) };
                }
                else if (osObj is JArray jOs && jOs.Count >= 2)
                {
                    osize = new int[] { jOs[0].Value<int>(), jOs[1].Value<int>() };
                }
            }
            return new TransformationState(ow, oh, crop, a23, osize);
        }

        public TransformationState DeriveChild(double[] currentToNew2x3, int newWidth, int newHeight)
        {
            if (currentToNew2x3 == null || currentToNew2x3.Length != 6)
                throw new ArgumentException("currentToNew2x3 must be length-6 array");

            double[] parent2x3 = AffineMatrix2x3 ?? new double[] { 1, 0, 0, 0, 1, 0 };
            double[] parent3x3 = To3x3(parent2x3);
            double[] child3x3 = To3x3(currentToNew2x3);
            double[] composed3x3 = Mul3x3(child3x3, parent3x3); // original -> new
            double[] composed2x3 = To2x3(composed3x3);

            return new TransformationState(
                OriginalWidth,
                OriginalHeight,
                CropBox != null ? (int[])CropBox.Clone() : null,
                composed2x3,
                new[] { newWidth, newHeight }
            );
        }

        public static double[] To3x3(double[] a2x3)
        {
            if (a2x3 == null || a2x3.Length != 6) return new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
            return new double[]
            {
                a2x3[0], a2x3[1], a2x3[2],
                a2x3[3], a2x3[4], a2x3[5],
                0,       0,       1
            };
        }

        public static double[] To2x3(double[] a3x3)
        {
            if (a3x3 == null || a3x3.Length != 9) return new double[] { 1, 0, 0, 0, 1, 0 };
            return new double[] { a3x3[0], a3x3[1], a3x3[2], a3x3[3], a3x3[4], a3x3[5] };
        }

        public static double[] Mul3x3(double[] A, double[] B)
        {
            // C = A * B
            if (A == null || B == null || A.Length != 9 || B.Length != 9)
                throw new ArgumentException("Mul3x3 requires two 3x3 matrices");
            double[] C = new double[9];
            for (int r = 0; r < 3; r++)
            {
                for (int c = 0; c < 3; c++)
                {
                    C[r * 3 + c] = A[r * 3 + 0] * B[0 * 3 + c] + A[r * 3 + 1] * B[1 * 3 + c] + A[r * 3 + 2] * B[2 * 3 + c];
                }
            }
            return C;
        }

        public static double[] Inverse2x3(double[] a2x3)
        {
            if (a2x3 == null || a2x3.Length != 6) throw new ArgumentException("Inverse2x3 requires 2x3 matrix");
            // A = [ a b tx ; c d ty ]
            double a = a2x3[0], b = a2x3[1], tx = a2x3[2];
            double c = a2x3[3], d = a2x3[4], ty = a2x3[5];
            double det = a * d - b * c;
            if (Math.Abs(det) < 1e-12) throw new InvalidOperationException("Matrix not invertible");
            double invDet = 1.0 / det;
            double ia = d * invDet;
            double ib = -b * invDet;
            double ic = -c * invDet;
            double id = a * invDet;
            double itx = -(ia * tx + ib * ty);
            double ity = -(ic * tx + id * ty);
            return new double[] { ia, ib, itx, ic, id, ity };
        }

        private static int SafeGetInt(Dictionary<string, object> dict, string key, int defaultValue)
        {
            if (dict == null || key == null) return defaultValue;
            if (!dict.TryGetValue(key, out object v) || v == null) return defaultValue;
            try { return Convert.ToInt32(v); } catch { return defaultValue; }
        }
    }

    /// <summary>
    /// 携带图像对象与变换状态的包装器
    /// imageObject 建议传入 OpenCvSharp.Mat 或 Bitmap；框架对类型不做强约束
    /// </summary>
    public class ModuleImage
    {
        public Mat ImageObject { get; private set; }
        public Mat AffineImage { get; set; }
        public Mat OriginalImage { get; private set; }
        public TransformationState TransformState { get; private set; }
        public int OriginalIndex { get; private set; }
        public long ImageId { get; private set; }
        public long ParentImageId { get; private set; }
        public long TargetId { get; private set; }
        public string UniqueId { get; set; } = "";
        public JObject SlidingMeta { get; set; }

        public ModuleImage(
            Mat imageObject,
            Mat originalImage,
            TransformationState transformState,
            int originalIndex = 0,
            long imageId = 0,
            long parentImageId = 0,
            long targetId = 0)
        {
            ImageObject = imageObject;
            OriginalImage = originalImage ?? imageObject;
            TransformState = transformState;
            OriginalIndex = originalIndex;
            ImageId = imageId > 0 ? imageId : FlowIndex.AllocateImageId();
            ParentImageId = parentImageId > 0 ? parentImageId : 0;
            TargetId = targetId > 0 ? targetId : ImageId;
        }

        /// <summary>
        /// 基于当前图像派生裁图子图：分配新 ImageId 与独立 TargetId，并记录 ParentImageId。
        /// </summary>
        public ModuleImage DeriveCrop(
            Mat cropImage,
            TransformationState childState,
            string uniqueId = null,
            JObject slidingMeta = null)
        {
            var child = new ModuleImage(
                cropImage,
                OriginalImage ?? ImageObject,
                childState ?? (TransformState != null ? TransformState.Clone() : null),
                OriginalIndex,
                imageId: 0,
                parentImageId: ImageId,
                targetId: 0);
            if (!string.IsNullOrEmpty(uniqueId))
            {
                child.UniqueId = uniqueId;
            }
            if (slidingMeta != null)
            {
                child.SlidingMeta = (JObject)slidingMeta.DeepClone();
            }
            return child;
        }

        /// <summary>
        /// 基于当前图像派生一对一变换图（旋转/翻转/缩放等）：分配新 ImageId，共享 TargetId 与 ParentImageId。
        /// </summary>
        public ModuleImage DeriveTransform(
            Mat transformedImage,
            TransformationState childState = null,
            bool copyAffine = false,
            bool copySlidingMeta = false)
        {
            var child = new ModuleImage(
                transformedImage,
                OriginalImage ?? ImageObject,
                childState ?? (TransformState != null ? TransformState.Clone() : null),
                OriginalIndex,
                imageId: 0,
                parentImageId: ParentImageId,
                targetId: TargetId);
            child.UniqueId = UniqueId ?? "";
            if (copyAffine)
            {
                child.AffineImage = AffineImage;
            }
            if (copySlidingMeta && SlidingMeta != null)
            {
                child.SlidingMeta = (JObject)SlidingMeta.DeepClone();
            }
            return child;
        }

        public Mat GetImage()
        {
            return ImageObject;
        }

        public Dictionary<string, object> ToMeta()
        {
            var meta = new Dictionary<string, object>();
            meta["origin_index"] = OriginalIndex;
            meta["image_id"] = ImageId;
            if (!string.IsNullOrEmpty(UniqueId)) meta["unique_id"] = UniqueId;
            meta["transform"] = TransformState != null ? (object)TransformState.ToDict() : null;
            if (SlidingMeta != null) meta["sliding_meta"] = SlidingMeta.DeepClone();
            return meta;
        }
    }

    /// <summary>
    /// 模块 I/O：统一强类型图像序列与 JArray 结果序列
    /// </summary>
    public class ModuleIO
    {
        public List<ModuleImage> ImageList { get; private set; }
        public JArray ResultList { get; private set; }
        public List<SimpleTemplate> TemplateList { get; private set; }

        public ModuleIO(List<ModuleImage> images = null, JArray results = null, List<SimpleTemplate> templates = null)
        {
            ImageList = images ?? new List<ModuleImage>();
            ResultList = results ?? new JArray();
            TemplateList = templates ?? new List<SimpleTemplate>();
        }
    }

    /// <summary>
    /// 模块输入/输出对（便于承载额外通道）
    /// </summary>
    public class ModuleChannel
    {
        public List<ModuleImage> ImageList { get; private set; }
        public JArray ResultList { get; private set; }
        public List<SimpleTemplate> TemplateList { get; private set; }

        public ModuleChannel(List<ModuleImage> images, JArray results, List<SimpleTemplate> templates = null)
        {
            ImageList = images ?? new List<ModuleImage>();
            ResultList = results ?? new JArray();
            TemplateList = templates ?? new List<SimpleTemplate>();
        }
    }

    /// <summary>
    /// 模块基类：统一签名 Process(image_list, result_list) -> (image_list, result_list)
    /// </summary>
    public class BaseModule
    {
        private static readonly ConcurrentDictionary<Type, bool> ProcessItemsOverrideCache =
            new ConcurrentDictionary<Type, bool>();

        public int NodeId { get; private set; }
        public string Title { get; private set; }
        public Dictionary<string, object> Properties { get; private set; }
        public ExecutionContext Context { get; private set; }

        // 额外输入/输出对，索引与执行器的“扩展端口对”对应
        public List<ModuleChannel> ExtraInputsIn { get; private set; } = new List<ModuleChannel>();
        public List<ModuleChannel> ExtraOutputs { get; private set; } = new List<ModuleChannel>();

        // 主对模版输入
        public List<SimpleTemplate> MainTemplateList { get; set; } = new List<SimpleTemplate>();
        // 标量输入/输出（按索引与名称）
        public Dictionary<int, object> ScalarInputsByIndex { get; set; } = new Dictionary<int, object>();
        public Dictionary<string, object> ScalarInputsByName { get; set; } = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, object> ScalarOutputsByName { get; set; } = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        protected List<JToken> ActivePassthroughResults { get; private set; } = new List<JToken>();
        protected virtual bool PreserveInputImages { get { return false; } }

        public BaseModule(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
        {
            NodeId = nodeId;
            Title = title;
            Properties = properties ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            Context = context ?? new ExecutionContext();
        }

        internal void BindExecutionContext(ExecutionContext context)
        {
            Context = context ?? new ExecutionContext();
            ExtraInputsIn.Clear();
            ExtraOutputs.Clear();
            MainTemplateList = new List<SimpleTemplate>();
            ScalarInputsByIndex.Clear();
            ScalarInputsByName.Clear();
            ScalarOutputsByName.Clear();
            ActivePassthroughResults.Clear();
        }

        internal void ResetPerRequestState()
        {
            Context = null;
            ExtraInputsIn.Clear();
            ExtraOutputs.Clear();
            MainTemplateList = new List<SimpleTemplate>();
            ScalarInputsByIndex.Clear();
            ScalarInputsByName.Clear();
            ScalarOutputsByName.Clear();
            ActivePassthroughResults.Clear();
        }

        private static bool HasProcessItemsOverride(Type moduleType)
        {
            return ProcessItemsOverrideCache.GetOrAdd(moduleType, t =>
            {
                var method = t.GetMethod(
                    nameof(ProcessItems),
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(List<FlowItem>) },
                    null);
                return method != null && method.DeclaringType != typeof(BaseModule);
            });
        }

        /// <summary>
        /// 基于 FlowItem 的业务处理入口；覆写本方法后由 Process() 自动打包与解包。
        /// </summary>
        protected virtual List<FlowItem> ProcessItems(List<FlowItem> items)
        {
            return items;
        }

        public virtual ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            var images = imageList ?? new List<ModuleImage>();
            var results = resultList ?? new JArray();
            var type = GetType();
            if (HasProcessItemsOverride(type))
            {
                var packed = PackItems(images, results);
                // PackItems 已保存各检测项的引用。一次解绑，避免逐项 Remove 的二次复杂度。
                if (Context.OwnsResults && (type == typeof(ResultFilter) || type == typeof(MultiCategoryFilter) || type == typeof(PadPostProcess) || type == typeof(ContourSmooth)))
                    foreach (var item in packed.Items)
                        (item.RawEntry?["sample_results"] as JArray)?.RemoveAll();
                ActivePassthroughResults = new List<JToken>(packed.PassthroughResults);
                ExtraOutputs.Clear();
                List<FlowItem> outItems;
                List<JToken> passthrough;
                try
                {
                    outItems = ProcessItems(packed.Items) ?? new List<FlowItem>();
                }
                finally
                {
                    passthrough = new List<JToken>(ActivePassthroughResults);
                    ActivePassthroughResults.Clear();
                }
                return UnpackItems(
                    outItems,
                    passthroughResults: passthrough,
                    preserveImages: PreserveInputImages ? images : null);
            }
            // 缺省透传
            return new ModuleIO(images, results, new List<SimpleTemplate>());
        }

        public FlowRelations GetFlowRelations()
        {
            return FlowIndex.GetFlowRelations(Context);
        }

        public ChannelMatcher MatchChannel(IList<ModuleImage> imageList = null, bool? allNative = null)
        {
            return new ChannelMatcher(imageList ?? new List<ModuleImage>(), GetFlowRelations(), allNative: allNative);
        }

        public PackedFlowChannel PackItems(
            IList<ModuleImage> imageList = null,
            JArray resultList = null,
            bool includeUnmatchedImages = true)
        {
            return FlowIndex.PackFlowItems(
                imageList ?? new List<ModuleImage>(),
                resultList ?? new JArray(),
                relations: GetFlowRelations(),
                includeUnmatchedImages: includeUnmatchedImages);
        }

        public ModuleIO UnpackItems(
            IList<FlowItem> items,
            IList<JToken> passthroughResults = null,
            IList<ModuleImage> preserveImages = null)
        {
            var io = FlowIndex.UnpackFlowItems(items, passthroughResults: passthroughResults, preserveImages: preserveImages);
            GetFlowRelations().RegisterImages(io.ImageList);
            return io;
        }

        protected ModuleChannel SetExtraItems(
            int extraSlot,
            IList<FlowItem> items,
            IList<JToken> passthroughResults = null)
        {
            var passthrough = passthroughResults ?? ActivePassthroughResults;
            var io = UnpackItems(items, passthroughResults: passthrough);
            var channel = new ModuleChannel(io.ImageList, io.ResultList);
            while (ExtraOutputs.Count <= extraSlot)
            {
                ExtraOutputs.Add(new ModuleChannel(new List<ModuleImage>(), new JArray()));
            }
            ExtraOutputs[extraSlot] = channel;
            return channel;
        }

        public FlowResultLookup LookupResults(
            JArray sourceResults,
            IList<ModuleImage> sourceImages = null,
            bool allowParent = true,
            bool allowLegacyFallback = true)
        {
            return new FlowResultLookup(
                sourceResults,
                sourceImages,
                relations: GetFlowRelations(),
                allowParent: allowParent,
                allowLegacyFallback: allowLegacyFallback);
        }

        protected JObject MakeLocalResult(
            ModuleImage image,
            JArray sampleResults,
            int index = 0,
            string originatingModule = null,
            int? originIndex = null,
            JToken transform = null,
            bool hasTransformOverride = false,
            bool includeUniqueId = false)
        {
            return FlowIndex.MakeLocalResult(
                image,
                sampleResults,
                index: index,
                originatingModule: originatingModule,
                originIndex: originIndex,
                transform: transform,
                hasTransformOverride: hasTransformOverride,
                includeUniqueId: includeUniqueId);
        }

        protected string ReadStringOrDefault(string key, string defaultValue)
        {
            if (Properties != null && Properties.TryGetValue(key, out object value) && value != null)
            {
                var text = value.ToString();
                return string.IsNullOrWhiteSpace(text) ? defaultValue : text;
            }
            return defaultValue;
        }
    }

    /// <summary>
    /// 输入模块基类：忽略输入，由 Generate 产生首对输出
    /// </summary>
    public class BaseInputModule : BaseModule
    {
        public BaseInputModule(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
            : base(nodeId, title, properties, context)
        {
        }

        public virtual ModuleIO Generate()
        {
            return new ModuleIO(new List<ModuleImage>(), new JArray());
        }

        public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
        {
            return Generate();
        }
    }
}
