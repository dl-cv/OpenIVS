using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using dlcv_infer_csharp;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using static dlcv_infer_csharp.Utils;

namespace DLCV
{
    public class ImageViewer : Panel
    {
        private const float NormalizedDpi = 96.0f;
        private const float LabelClickMaxMovePx = 4.0f;
        private const int VisualizationBaseJpegQuality = 80;
        private const int VisualizationOutputJpegQuality = 95;
        private const int ImwriteJpegSamplingFactor = 7;
        private const int ImwriteJpegSamplingFactor444 = 0x111111;
        private Image _image;
        private float _scale = 1.0f;
        private System.Drawing.PointF _imagePosition = new PointF(0, 0);
        private System.Drawing.Point _lastMousePosition;
        private System.Drawing.Point _leftMouseDownPosition;
        private bool _isDragging = false;

        private List<int> _labelDrawOrder = new List<int>();
        private RectangleF[] _labelRects = Array.Empty<RectangleF>();

        public Image image
        {
            get
            {
                lock (_Lock)
                {
                    return _image;
                }
            }
            set
            {
                Image clonedImage = value == null ? null : (Image)value.Clone();
                if (clonedImage is Bitmap bitmap)
                {
                    NormalizeBitmapDpi(bitmap);
                }

                lock (_Lock)
                {
                    Image oldImage = _image;
                    _image = clonedImage;

                    if (_image != null)
                    {
                        FitImageToPanelUnsafe();
                        CalculateMinScaleUnsafe();
                    }
                    else
                    {
                        _scale = 1.0f;
                        _imagePosition = new PointF(0, 0);
                    }

                    ResetLabelOrderUnsafe();
                    oldImage?.Dispose();
                }
            }
        }


        public float MaxScale { get; set; } = 100.0f;
        public float MinScale { get; set; } = 0.5f;

        public void FocusImageRegion(RectangleF region)
        {
            lock (_Lock)
            {
                if (_image == null || region.Width <= 0 || region.Height <= 0
                    || !new RectangleF(0, 0, _image.Width, _image.Height).Contains(region))
                    throw new ArgumentOutOfRangeException(nameof(region), "显示区域超出输入图片范围。");
                _scale = Math.Max(MinScale, Math.Min(MaxScale,
                    Math.Min(ClientSize.Width / region.Width, ClientSize.Height / region.Height)));
                _imagePosition = new PointF(ClientSize.Width / 2f - (region.X + region.Width / 2) * _scale,
                    ClientSize.Height / 2f - (region.Y + region.Height / 2) * _scale);
            }
            Invalidate();
        }

        [DefaultValue(24f)]
        public float VisualizationBaseFontSize { get; set; } = 24f;

        [DefaultValue(8f)]
        public float VisualizationMinFontSize { get; set; } = 8f;

        // 新增参数控制是否显示状态文本
        public bool ShowStatusText { get; set; } = false;

        // 控制是否显示可视化结果（框、Mask、文字等）
        public bool ShowVisualization { get; set; } = true;

        [DefaultValue(true)]
        public bool ShowBbox { get; set; } = true;

        // 标签文字显示模式：类别+分数 / 仅类别 / 不显示
        public enum LabelTextMode
        {
            CategoryAndScore = 0,
            CategoryOnly = 1,
            None = 2
        }

        // 当前标签显示模式，按 C 键在三种模式之间循环切换。
        public LabelTextMode LabelDisplayMode { get; set; } = LabelTextMode.CategoryAndScore;

        // 兼容旧属性：保持 bool 语义——None 关闭，其他模式为显示。
        public bool ShowLabelText
        {
            get => LabelDisplayMode != LabelTextMode.None;
            set => LabelDisplayMode = value ? LabelTextMode.CategoryAndScore : LabelTextMode.None;
        }

        // 标签字体缩放倍率（默认 1.0），支持运行时通过快捷键调整。
        private float _labelFontScale = 1.0f;
        public float LabelFontScale
        {
            get => _labelFontScale;
            set
            {
                float v = value;
                if (v < MinLabelFontScale) v = MinLabelFontScale;
                if (v > MaxLabelFontScale) v = MaxLabelFontScale;
                if (Math.Abs(v - _labelFontScale) > 1e-4f)
                {
                    _labelFontScale = v;
                    Invalidate();
                }
            }
        }

        public float MinLabelFontScale { get; set; } = 0.3f;
        public float MaxLabelFontScale { get; set; } = 5.0f;
        public float LabelFontScaleStep { get; set; } = 1.1f;

        public ImageViewer()
        {
            this.DoubleBuffered = true; // Enable double buffering
            this.SetStyle(ControlStyles.ResizeRedraw, true); // Redraw on resize
            this.SetStyle(ControlStyles.Selectable, true); // Allow control to accept focus
            this.TabStop = true;
        }

        // 处理键盘事件
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            switch (e.KeyCode)
            {
                case Keys.V:
                    ShowVisualization = !ShowVisualization;
                    Invalidate();
                    break;
                case Keys.B when !e.Control && !e.Alt:
                    ShowBbox = !ShowBbox;
                    Invalidate();
                    e.SuppressKeyPress = true;
                    break;
                case Keys.C:
                    LabelDisplayMode = (LabelTextMode)(((int)LabelDisplayMode + 1) % 3);
                    Invalidate();
                    break;
                case Keys.Oemplus:
                case Keys.Add:
                    LabelFontScale = _labelFontScale * LabelFontScaleStep;
                    break;
                case Keys.OemMinus:
                case Keys.Subtract:
                    LabelFontScale = _labelFontScale / LabelFontScaleStep;
                    break;
                case Keys.D0:
                case Keys.NumPad0:
                    LabelFontScale = 1.0f;
                    break;
            }
        }

        private readonly object _Lock = new object();

        private void FitImageToPanelUnsafe()
        {
            if (_image == null)
            {
                return;
            }

            if (Width <= 0 || Height <= 0)
            {
                _scale = 1.0f;
                _imagePosition = new PointF(0, 0);
                return;
            }

            float panelAspect = (float)Width / Height;
            float imageAspect = (float)_image.Width / _image.Height;

            if (panelAspect > imageAspect)
            {
                // 面板更宽，按高度填充
                _scale = (float)Height / _image.Height;
            }
            else
            {
                // 面板更高，按宽度填充
                _scale = (float)Width / _image.Width;
            }

            // 计算图像初始位置以居中
            _imagePosition.X = (Width - _image.Width * _scale) / 2;
            _imagePosition.Y = (Height - _image.Height * _scale) / 2;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            lock (_Lock)
            {
                base.OnPaint(e);
                if (_image != null)
                {
                    e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;

                    e.Graphics.TranslateTransform(_imagePosition.X, _imagePosition.Y);
                    e.Graphics.ScaleTransform(_scale, _scale);
                    DrawBaseImage(e.Graphics);
                }

                if (currentResults != null)
                {
                    DrawResultsInternal(e, recordHitItems: true);
                }
            }
        }

        public void UpdateImageAndResult(dynamic image, CSharpResult currentResults)
        {
            lock (_Lock)
            {
                UpdateImage(image);
                UpdateResults(currentResults);
                Update();
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_image == null) return;

            // Ctrl + 滚轮：调整标签字体大小，不缩放图像
            if ((Control.ModifierKeys & Keys.Control) == Keys.Control)
            {
                if (e.Delta > 0)
                {
                    LabelFontScale = _labelFontScale * LabelFontScaleStep;
                }
                else if (e.Delta < 0)
                {
                    LabelFontScale = _labelFontScale / LabelFontScaleStep;
                }
                return;
            }

            bool shouldInvalidate = false;
            lock (_Lock)
            {
                if (_image == null) return;

                float oldScale = _scale;

                if (e.Delta > 0 && _scale < MaxScale)
                {
                    _scale *= 1.1f;
                }
                else if (e.Delta < 0 && _scale > MinScale)
                {
                    _scale /= 1.1f;
                }

                // Calculate the new image position to zoom around the mouse pointer
                float scaleChange = _scale / oldScale;
                _imagePosition.X = e.X - scaleChange * (e.X - _imagePosition.X);
                _imagePosition.Y = e.Y - scaleChange * (e.Y - _imagePosition.Y);

                AdjustImagePositionUnsafe();
                shouldInvalidate = true;
            }

            if (shouldInvalidate)
            {
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            this.Focus(); // 获取焦点以便接收键盘事件
            base.OnMouseDown(e);
            lock (_Lock)
            {
                if (e.Button == MouseButtons.Left)
                {
                    _isDragging = true;
                    _leftMouseDownPosition = _lastMousePosition = e.Location;
                }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool shouldInvalidate = false;
            lock (_Lock)
            {
                if (_isDragging)
                {
                    float dx = e.X - _lastMousePosition.X;
                    float dy = e.Y - _lastMousePosition.Y;
                    _imagePosition.X += dx;
                    _imagePosition.Y += dy;
                    _lastMousePosition = e.Location;

                    AdjustImagePositionUnsafe();
                    shouldInvalidate = true;
                }
            }

            if (shouldInvalidate)
            {
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            lock (_Lock)
            {
                if (!_isDragging) return;
                _isDragging = false;
                float dx = e.X - _leftMouseDownPosition.X;
                float dy = e.Y - _leftMouseDownPosition.Y;
                if (dx * dx + dy * dy > LabelClickMaxMovePx * LabelClickMaxMovePx ||
                    !ShowVisualization || !ShowLabelText || _image == null || _scale <= 0f) return;

                var point = new PointF((e.X - _imagePosition.X) / _scale, (e.Y - _imagePosition.Y) / _scale);
                if (!PromoteLabelAtImagePointUnsafe(point)) return;
            }
            Invalidate();
        }

        private void AdjustImagePosition()
        {
            lock (_Lock)
            {
                AdjustImagePositionUnsafe();
            }
        }

        private void AdjustImagePositionUnsafe()
        {
            if (_image == null) return;

            int panelWidth = Width;
            int panelHeight = Height;
            float scaledWidth = _image.Width * _scale;
            float scaledHeight = _image.Height * _scale;

            // 自定义 Clamp 方法
            float Clamp(float value, float min, float max)
            {
                return value < min ? min : (value > max ? max : value);
            }

            // 分轴独立计算坐标边界
            void CalculateAxisBoundary(float position, float scaledSize, int panelSize, out float newPosition)
            {
                // 确保图片至少露出 min(100, scaledSize)，避免缩到小于 100px 时边界反转
                float visibleMargin = Math.Min(100f, scaledSize);
                float minEdge = visibleMargin - scaledSize;
                float maxEdge = panelSize - visibleMargin;

                newPosition = minEdge > maxEdge
                    ? (panelSize - scaledSize) * 0.5f
                    : Clamp(position, minEdge, maxEdge);
            }

            // 计算 X 轴位置
            CalculateAxisBoundary(_imagePosition.X, scaledWidth, panelWidth, out float newX);

            // 计算 Y 轴位置
            CalculateAxisBoundary(_imagePosition.Y, scaledHeight, panelHeight, out float newY);

            _imagePosition = new PointF(newX, newY);
        }

        public CSharpResult? currentResults;
        // 外部可以调用的，更新图像内容
        public void UpdateImage(Image image)
        {
            this.image = image;
        }

        // 支持 opencv 的 Mat 类型（显示仅三通道；四通道先 BGRA→BGR 再转 Bitmap）
        public void UpdateImage(Mat image)
        {
            if (image == null || image.Empty())
                return;
            Mat display = image;
            Mat converted = null;
            try
            {
                if (image.Type() == MatType.CV_16UC1)
                {
                    converted = new Mat();
                    image.ConvertTo(converted, MatType.CV_8UC1, 1.0 / 256.0);
                    display = converted;
                }
                else if (image.Channels() == 4)
                {
                    converted = new Mat();
                    Cv2.CvtColor(image, converted, ColorConversionCodes.BGRA2BGR);
                    display = converted;
                }
                using (Bitmap bitmap = OpenCvSharp.Extensions.BitmapConverter.ToBitmap(display))
                {
                    UpdateImage(bitmap);
                }
            }
            finally
            {
                converted?.Dispose();
            }
        }

        public void UpdateResults(dynamic result)
        {
            lock (_Lock)
            {
                currentResults = result;
                ResetLabelOrderUnsafe();
            }
        }



        public void ClearResults()
        {
            lock (_Lock)
            {
                currentResults = null;
                ResetLabelOrderUnsafe();
            }
        }

        private void ResetLabelOrderUnsafe()
        {
            _labelDrawOrder.Clear();
            _labelRects = Array.Empty<RectangleF>();
        }

        private bool PromoteLabelAtImagePointUnsafe(PointF imagePoint)
        {
            if (_labelRects.Length == 0) return false;
            int position = _labelDrawOrder.FindIndex(i => _labelRects[i].Contains(imagePoint));
            if (position < 0 || position == _labelDrawOrder.Count - 1) return false;

            int index = _labelDrawOrder[position];
            _labelDrawOrder.RemoveAt(position);
            _labelDrawOrder.Add(index);
            return true;
        }

        public void DrawResults(PaintEventArgs e)
        {
            lock (_Lock)
            {
                DrawResultsInternal(e, recordHitItems: false);
            }
        }

        private void DrawResultsInternal(PaintEventArgs e, bool recordHitItems)
        {
            if (currentResults == null) return;

            var sampleResults = currentResults.Value.SampleResults;
            if (sampleResults == null || sampleResults.Count == 0)
            {
                if (recordHitItems) ResetLabelOrderUnsafe();
                if (ShowVisualization) DrawLegacyStatusText(e.Graphics, "No Result");
                return;
            }

            var sampleResult = sampleResults[0];
            bool? statusOk = sampleResult.Ok;
            if (!ShowVisualization)
            {
                if (recordHitItems) _labelRects = Array.Empty<RectangleF>();
                if (statusOk.HasValue) DrawStatusBadge(e.Graphics, statusOk.Value);
                return;
            }

            string legacyStatusText = "OK";
            float borderWidth = Math.Max(1, 2 / _scale); // 更细的边框

            // 屏幕渲染字号按 clamp(baseFont * scale, baseFont, 128) * labelFontScale 计算
            const float MaxFontPx = 128f;
            float baseFontPx = VisualizationBaseFontSize;
            float screenFontPx = Math.Min(Math.Max(baseFontPx * _scale, baseFontPx), MaxFontPx) * _labelFontScale;
            float fontSize = Math.Max(VisualizationMinFontSize, screenFontPx / _scale);

            using (Font font = CreateLabelFont(fontSize))
            {
                int topLeftLabelIndex = 0;
                float safeScale = Math.Max(_scale, 1e-6f);
                float topLeftPadding = Math.Max(2f, 10f / safeScale);
                var labels = new List<(string Text, RectangleF Rect, Color Color)>();

                foreach (var objResult in sampleResult.Results)
                {
                    string categoryName = objResult.CategoryName ?? string.Empty;
                    float score = objResult.Score;
                    var bbox = objResult.Bbox;
                    bool hasBbox = objResult.WithBbox && bbox != null && bbox.Count >= 4;
                    bool ok = categoryName.ToLower().Contains("ok");
                    Color color = ok ? Color.Green : Color.Red;
                    if (!statusOk.HasValue && !ok) legacyStatusText = "NG";

                    string label = LabelDisplayMode == LabelTextMode.CategoryAndScore
                        ? $"{categoryName} {score:F2}" : categoryName;
                    bool showLabel = ShowLabelText && !string.IsNullOrEmpty(label);
                    SizeF textSize = showLabel ? e.Graphics.MeasureString(label, font) : SizeF.Empty;
                    if (!hasBbox)
                    {
                        if (showLabel)
                        {
                            float textTopY = topLeftPadding + topLeftLabelIndex * (textSize.Height + topLeftPadding / 2f);
                            labels.Add((label, new RectangleF(new PointF(topLeftPadding, textTopY), textSize), color));
                            topLeftLabelIndex++;
                        }
                        continue;
                    }

                    // 若 extra_info 中存在 polyline，优先叠加绘制开放折线（不闭合）。
                    var polyline = GetExtraInfoPolyline(objResult.ExtraInfo);
                    if (polyline != null && polyline.Count >= 2)
                    {
                        var linePoints = new PointF[polyline.Count];
                        for (int pi = 0; pi < polyline.Count; pi++)
                        {
                            var p = polyline[pi];
                            linePoints[pi] = new PointF((float)p.X, (float)p.Y);
                        }
                        using (Pen linePen = new Pen(color, borderWidth))
                        {
                            e.Graphics.DrawLines(linePen, linePoints);
                        }
                    }

                    float x = (float)bbox[0], y = (float)bbox[1];
                    float w = (float)bbox[2], h = (float)bbox[3];
                    float angle = objResult.Angle == -100 && bbox.Count == 5 ? (float)bbox[4] : objResult.Angle;
                    bool rotated = (objResult.WithAngle || bbox.Count == 5) && angle != -100 &&
                        !float.IsNaN(angle) && !float.IsInfinity(angle);
                    if (objResult.WithMask && objResult.Mask != null && !objResult.Mask.Empty())
                    {
                        if (_image != null && objResult.Mask.Width == _image.Width && objResult.Mask.Height == _image.Height)
                            DrawVisiblePixels(e.Graphics, objResult.Mask, new RectangleF(0, 0, _image.Width, _image.Height), null);
                        else if (w > 0 && h > 0)
                        {
                            if (!rotated || angle == 0)
                            {
                                var bounds = rotated
                                    ? new RectangleF(x - w / 2, y - h / 2, w, h)
                                    : new RectangleF(x, y, w, h);
                                DrawVisiblePixels(e.Graphics, objResult.Mask, bounds, null);
                            }
                            else
                            {
                                var state = e.Graphics.Save();
                                try
                                {
                                    e.Graphics.TranslateTransform(x, y);
                                    e.Graphics.RotateTransform(angle * (180f / (float)Math.PI));
                                    DrawVisiblePixels(e.Graphics, objResult.Mask, new RectangleF(-w / 2, -h / 2, w, h), null);
                                }
                                finally { e.Graphics.Restore(state); }
                            }
                        }
                    }

                    if (rotated)
                    {
                        if (!ShowBbox && !showLabel) continue;
                        // 计算旋转框的四个角点
                        PointF[] points = new PointF[4];
                        float cos = (float)Math.Cos(angle);
                        float sin = (float)Math.Sin(angle);

                        // 计算相对于中心点的偏移
                        float[] offsets = new float[] {
                        -w/2, -h/2,  // 左上
                        w/2, -h/2,   // 右上
                        w/2, h/2,    // 右下
                        -w/2, h/2    // 左下
                    };

                        // 计算旋转后的四个角点
                        for (int i = 0; i < 4; i++)
                        {
                            float dx = offsets[i * 2];
                            float dy = offsets[i * 2 + 1];
                            points[i] = new PointF(
                                x + dx * cos - dy * sin,
                                y + dx * sin + dy * cos
                            );
                        }

                        // 绘制旋转框
                        if (ShowBbox)
                        {
                            using (Pen pen = new Pen(color, borderWidth))
                            {
                                // 绘制四条边
                                for (int i = 0; i < 4; i++)
                                {
                                    e.Graphics.DrawLine(pen, points[i], points[(i + 1) % 4]);
                                }
                            }
                        }

                        if (showLabel)
                            labels.Add((label, new RectangleF(ComputeRotatedLabelLocation(points, textSize), textSize), color));
                    }
                    else
                    {
                        // 绘制边界框
                        if (ShowBbox)
                        {
                            using (Pen pen = new Pen(color, borderWidth))
                            {
                                e.Graphics.DrawRectangle(pen, x, y, w, h);
                            }
                        }

                        if (showLabel)
                            labels.Add((label, new RectangleF(x, y - textSize.Height - 2, textSize.Width, textSize.Height), color));
                    }
                }

                // 标签最后绘制，离屏导出只读取当前顺序。
                var order = _labelDrawOrder.Count == labels.Count
                    ? _labelDrawOrder : Enumerable.Range(0, labels.Count).ToList();
                if (recordHitItems)
                {
                    _labelDrawOrder = order;
                    _labelRects = labels.Select(item => item.Rect).ToArray();
                }
                foreach (int index in order)
                {
                    var item = labels[index];
                    e.Graphics.FillRectangle(Brushes.Black, item.Rect);
                    using (var brush = new SolidBrush(item.Color))
                        e.Graphics.DrawString(item.Text, font, brush, item.Rect.Location);
                }
            }

            if (statusOk.HasValue)
            {
                DrawStatusBadge(e.Graphics, statusOk.Value);
            }
            else if (ShowStatusText)
            {
                DrawLegacyStatusText(e.Graphics, legacyStatusText);
            }
        }

        internal static Font CreateLabelFont(float fontSize)
        {
            return new Font("Microsoft YaHei", fontSize, GraphicsUnit.Pixel);
        }

        internal static PointF ComputeRotatedLabelLocation(PointF[] points, SizeF textSize)
        {
            float minX = points[0].X;
            float maxX = points[0].X;
            float minY = points[0].Y;
            for (int i = 1; i < points.Length; i++)
            {
                if (points[i].X < minX) minX = points[i].X;
                if (points[i].X > maxX) maxX = points[i].X;
                if (points[i].Y < minY) minY = points[i].Y;
            }
            return new PointF((minX + maxX) / 2f - textSize.Width / 2f, minY - textSize.Height - 2f);
        }

        private static void DrawLegacyStatusText(Graphics graphics, string statusText)
        {
            var state = graphics.Save();
            try
            {
                graphics.ResetTransform();
                using (var font = new Font("微软雅黑", 24))
                using (var brush = new SolidBrush(statusText == "OK" ? Color.Green : Color.Red))
                {
                    graphics.DrawString(statusText, font, brush, 10, 10);
                }
            }
            finally
            {
                graphics.Restore(state);
            }
        }

        private static void DrawStatusBadge(Graphics graphics, bool ok)
        {
            var state = graphics.Save();
            try
            {
                graphics.ResetTransform();
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

                const float left = 10f;
                const float top = 10f;
                const float width = 128f;
                const float height = 80f;
                var badgeRect = new RectangleF(left, top, width, height);

                using (var backgroundBrush = new SolidBrush(Color.FromArgb(230, 72, 72, 72)))
                using (var font = new Font("Microsoft YaHei", 32f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var textBrush = new SolidBrush(ok ? Color.Green : Color.Red))
                using (var format = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center
                })
                {
                    graphics.FillRectangle(backgroundBrush, badgeRect);
                    graphics.DrawString(ok ? "OK" : "NG", font, textBrush, badgeRect, format);
                }
            }
            finally
            {
                graphics.Restore(state);
            }
        }

        public Bitmap CreateVisualizationBitmap()
        {
            lock (_Lock)
            {
                if (_image == null)
                {
                    throw new InvalidOperationException("当前没有可导出的图像。");
                }

                Bitmap output = new Bitmap(_image.Width, _image.Height, PixelFormat.Format24bppRgb);
                try
                {
                    DrawVisualizationOnBitmapUnsafe(output, drawBaseImage: true);
                    return output;
                }
                catch
                {
                    output.Dispose();
                    throw;
                }
            }
        }

        public byte[] EncodeVisualizationJpeg()
        {
            lock (_Lock)
            {
                if (_image == null)
                {
                    throw new InvalidOperationException("当前没有可导出的图像。");
                }

                using (var baseBgr = ImageToBgrMat(_image))
                {
                    byte[] baseJpg;
                    if (!Cv2.ImEncode(".jpg", baseBgr, out baseJpg, new[] { (int)ImwriteFlags.JpegQuality, VisualizationBaseJpegQuality }) ||
                        baseJpg == null || baseJpg.Length == 0)
                    {
                        throw new InvalidOperationException("底图 JPEG 预压缩失败。");
                    }

                    using (var precompressed = Cv2.ImDecode(baseJpg, ImreadModes.Color))
                    {
                        if (precompressed == null || precompressed.Empty())
                        {
                            throw new InvalidOperationException("底图 JPEG 预压缩解码失败。");
                        }

                        using (var output = BgrMatToBitmap24(precompressed))
                        {
                            DrawVisualizationOnBitmapUnsafe(output, drawBaseImage: false);
                            using (var outMat = Bitmap24ToBgrMat(output))
                            {
                                byte[] outJpg;
                                if (!Cv2.ImEncode(".jpg", outMat, out outJpg, new[]
                                    {
                                        (int)ImwriteFlags.JpegQuality, VisualizationOutputJpegQuality,
                                        ImwriteJpegSamplingFactor, ImwriteJpegSamplingFactor444
                                    }) || outJpg == null || outJpg.Length == 0)
                                {
                                    throw new InvalidOperationException("可视化图像 JPEG 4:4:4 编码失败。");
                                }
                                return outJpg;
                            }
                        }
                    }
                }
            }
        }

        public void SaveVisualizationJpeg(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                throw new ArgumentException("保存路径不能为空。", nameof(fileName));
            }

            byte[] jpgBytes = EncodeVisualizationJpeg();
            File.WriteAllBytes(fileName, jpgBytes);
        }

        private void DrawVisualizationOnBitmapUnsafe(Bitmap output, bool drawBaseImage)
        {
            using (Graphics graphics = Graphics.FromImage(output))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;

                float originalScale = _scale;
                try
                {
                    _scale = 1.0f;
                    if (drawBaseImage)
                    {
                        DrawBaseImage(graphics);
                    }
                    using (PaintEventArgs paintArgs = new PaintEventArgs(graphics, new Rectangle(0, 0, output.Width, output.Height)))
                    {
                        DrawResultsInternal(paintArgs, recordHitItems: false);
                    }
                }
                finally
                {
                    _scale = originalScale;
                }
            }
        }

        private static unsafe Mat ImageToBgrMat(Image image)
        {
            if (image is Bitmap bitmap)
            {
                if (bitmap.PixelFormat == PixelFormat.Format24bppRgb)
                {
                    return Bitmap24ToBgrMat(bitmap);
                }

                if (bitmap.PixelFormat == PixelFormat.Format32bppArgb ||
                    bitmap.PixelFormat == PixelFormat.Format32bppRgb)
                {
                    int width = bitmap.Width;
                    int height = bitmap.Height;
                    var bgra = new Mat(height, width, MatType.CV_8UC4);
                    try
                    {
                        var rect = new Rectangle(0, 0, width, height);
                        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, bitmap.PixelFormat);
                        try
                        {
                            long rowBytes = (long)width * 4;
                            long dstStep = bgra.Step();
                            byte* srcBase = (byte*)data.Scan0;
                            byte* dstBase = (byte*)bgra.Data;
                            for (int y = 0; y < height; y++)
                            {
                                Buffer.MemoryCopy(
                                    srcBase + (long)y * data.Stride,
                                    dstBase + (long)y * dstStep,
                                    dstStep,
                                    rowBytes);
                            }
                        }
                        finally
                        {
                            bitmap.UnlockBits(data);
                        }

                        var bgr = new Mat();
                        try
                        {
                            Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
                            return bgr;
                        }
                        catch
                        {
                            bgr.Dispose();
                            throw;
                        }
                    }
                    finally
                    {
                        bgra.Dispose();
                    }
                }
            }

            using (var rgb24 = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb))
            {
                rgb24.SetResolution(NormalizedDpi, NormalizedDpi);
                using (var graphics = Graphics.FromImage(rgb24))
                {
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                    graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                    graphics.DrawImage(image, 0, 0, image.Width, image.Height);
                }
                return Bitmap24ToBgrMat(rgb24);
            }
        }

        private static unsafe Mat Bitmap24ToBgrMat(Bitmap bitmap)
        {
            int width = bitmap.Width;
            int height = bitmap.Height;
            var mat = new Mat(height, width, MatType.CV_8UC3);
            try
            {
                var rect = new Rectangle(0, 0, width, height);
                var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    long rowBytes = (long)width * 3;
                    long dstStep = mat.Step();
                    byte* srcBase = (byte*)data.Scan0;
                    byte* dstBase = (byte*)mat.Data;
                    for (int y = 0; y < height; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + (long)y * data.Stride,
                            dstBase + (long)y * dstStep,
                            dstStep,
                            rowBytes);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }
                return mat;
            }
            catch
            {
                mat.Dispose();
                throw;
            }
        }

        private static unsafe Bitmap BgrMatToBitmap24(Mat mat)
        {
            int width = mat.Width;
            int height = mat.Height;
            var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            try
            {
                bitmap.SetResolution(NormalizedDpi, NormalizedDpi);
                var rect = new Rectangle(0, 0, width, height);
                var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                try
                {
                    long rowBytes = (long)width * 3;
                    long srcStep = mat.Step();
                    byte* srcBase = (byte*)mat.Data;
                    byte* dstBase = (byte*)data.Scan0;
                    for (int y = 0; y < height; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + (long)y * srcStep,
                            dstBase + (long)y * data.Stride,
                            data.Stride,
                            rowBytes);
                    }
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private void DrawBaseImage(Graphics graphics)
        {
            if ((long)_image.Width * _image.Height * 4 > int.MaxValue && _image is Bitmap bitmap)
                DrawLargeImage(graphics, bitmap);
            else
                graphics.DrawImage(_image, 0, 0, _image.Width, _image.Height);
        }

        // 保留原图；只把可见像素交给 GDI+，避免其整图缩放缓冲区超过 2 GiB。
        private void DrawLargeImage(Graphics graphics, Bitmap bitmap)
        {
            var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                ImageLockMode.ReadOnly, bitmap.PixelFormat);
            try
            {
                int channels = Image.GetPixelFormatSize(bitmap.PixelFormat) / 8;
                using (var pixels = Mat.FromPixelData(bitmap.Height, bitmap.Width,
                    MatType.CV_8UC(channels), data.Scan0, data.Stride))
                    DrawVisiblePixels(graphics, pixels, new RectangleF(0, 0, bitmap.Width, bitmap.Height), bitmap);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }

        private void DrawVisiblePixels(Graphics graphics, Mat pixels, RectangleF bounds, Bitmap sourceBitmap)
        {
            RectangleF visible = RectangleF.Intersect(bounds, graphics.VisibleClipBounds);
            if (visible.Width <= 0 || visible.Height <= 0) return;
            float unitX = bounds.Width / pixels.Width;
            float unitY = bounds.Height / pixels.Height;
            // 多取一圈原像素，避免高倍率下把裁剪边缘当作图像外的透明区域。
            int left = Math.Max(0, (int)Math.Floor((visible.Left - bounds.Left) / unitX) - 1);
            int top = Math.Max(0, (int)Math.Floor((visible.Top - bounds.Top) / unitY) - 1);
            int right = Math.Min(pixels.Width, (int)Math.Ceiling((visible.Right - bounds.Left) / unitX) + 1);
            int bottom = Math.Min(pixels.Height, (int)Math.Ceiling((visible.Bottom - bounds.Top) / unitY) + 1);
            float scaleX = unitX * _scale;
            float scaleY = unitY * _scale;
            // 屏幕绘制通常一次完成；原尺寸导出按小块生成透明 Mask，限制临时内存。
            int stepX = Math.Max(1, (int)Math.Min(int.MaxValue, Math.Floor(2048.0 / scaleX)));
            int stepY = Math.Max(1, (int)Math.Min(int.MaxValue, Math.Floor(2048.0 / scaleY)));
            for (int y = top; y < bottom; y += Math.Min(stepY, bottom - y))
            for (int x = left; x < right; x += Math.Min(stepX, right - x))
            {
                int width = Math.Min(stepX, right - x);
                int height = Math.Min(stepY, bottom - y);
                using (var region = new Mat(pixels, new OpenCvSharp.Rect(x, y, width, height)))
                using (var display = new Mat())
                {
                    var size = new OpenCvSharp.Size(
                        Math.Min(width, Math.Max(1, (int)Math.Ceiling(width * scaleX))),
                        Math.Min(height, Math.Max(1, (int)Math.Ceiling(height * scaleY))));
                    Cv2.Resize(region, display, size, 0, 0, InterpolationFlags.Nearest);
                    using (Bitmap layer = sourceBitmap == null
                        ? CreateTransparentMaskDirect(display)
                        : BitmapConverter.ToBitmap(display, sourceBitmap.PixelFormat))
                    {
                        if (sourceBitmap != null && sourceBitmap.PixelFormat == PixelFormat.Format8bppIndexed)
                            layer.Palette = sourceBitmap.Palette;
                        graphics.DrawImage(layer, new RectangleF(bounds.X + x * unitX, bounds.Y + y * unitY,
                            width * unitX, height * unitY), new RectangleF(0, 0, layer.Width, layer.Height), GraphicsUnit.Pixel);
                    }
                }
            }
        }

        // 操作Mat数据创建透明蒙版
        private unsafe Bitmap CreateTransparentMaskDirect(Mat mask)
        {
            int width = mask.Width;
            int height = mask.Height;

            // 创建目标Bitmap
            Bitmap result = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            BitmapData bmpData = result.LockBits(
                new Rectangle(0, 0, width, height),
                ImageLockMode.WriteOnly,
                PixelFormat.Format32bppArgb);

            try
            {
                // 直接访问Mat数据（假设mask是8UC1格式）
                byte* maskPtr = (byte*)mask.DataPointer;
                byte* bmpPtr = (byte*)bmpData.Scan0;

                // 预定义颜色值（ARGB格式，半透明绿色）
                const int alpha = 128;
                const int blue = 0;
                const int green = 255;
                const int red = 0;

                // 并行处理每个像素
                Parallel.For(0, height, y =>
                {
                    byte* maskRow = maskPtr + y * mask.Step();
                    byte* bmpRow = bmpPtr + y * bmpData.Stride;

                    for (int x = 0; x < width; x++)
                    {
                        int bmpPos = x * 4;
                        if (maskRow[x] > 0) // 掩码有效区域
                        {
                            bmpRow[bmpPos] = blue;     // B
                            bmpRow[bmpPos + 1] = green; // G
                            bmpRow[bmpPos + 2] = red;   // R
                            bmpRow[bmpPos + 3] = alpha; // A
                        }
                        else // 透明区域
                        {
                            *(int*)(bmpRow + bmpPos) = 0; // 一次性置零
                        }
                    }
                });
            }
            finally
            {
                result.UnlockBits(bmpData);
            }

            return result;
        }

        private static void NormalizeBitmapDpi(Bitmap bitmap)
        {
            if (Math.Abs(bitmap.HorizontalResolution - NormalizedDpi) < 0.01f &&
                Math.Abs(bitmap.VerticalResolution - NormalizedDpi) < 0.01f)
            {
                return;
            }

            bitmap.SetResolution(NormalizedDpi, NormalizedDpi);
        }

        new public void Update()
        {
            Invalidate();
        }

        // 新增的计算MinScale的方法
        private void CalculateMinScale()
        {
            lock (_Lock)
            {
                CalculateMinScaleUnsafe();
            }
        }

        private void CalculateMinScaleUnsafe()
        {
            if (_image == null) return;

            if (Width <= 0 || Height <= 0)
            {
                return;
            }

            // 计算面板的最短边长度
            float panelMinDimension = Math.Min(this.Width, this.Height);

            // 计算图像的最长边长度
            float imageMaxDimension = Math.Max(_image.Width, _image.Height);

            // 计算 MinScale，使得图像最长边能缩小到 panel 最短边的 0.1 倍大小
            MinScale = Math.Max(1e-5f, Math.Min(MaxScale, (panelMinDimension * 0.1f) / imageMaxDimension));
        }

        // 当Panel大小改变时重新计算MinScale
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            lock (_Lock)
            {
                CalculateMinScaleUnsafe();
                AdjustImagePositionUnsafe();
            }
        }

        // 添加右键点击事件处理
        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            bool shouldInvalidate = false;
            lock (_Lock)
            {
                if (e.Button == MouseButtons.Right && _image != null)
                {
                    FitImageToPanelUnsafe();

                    // 调整位置确保图像始终可见
                    AdjustImagePositionUnsafe();
                    shouldInvalidate = true;
                }
            }

            if (shouldInvalidate)
            {
                Invalidate();
            }
        }
    }
}
