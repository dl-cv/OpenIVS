using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Drawing;
using System.Drawing.Imaging;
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
        private Image _image;
        private float _scale = 1.0f;
        private System.Drawing.PointF _imagePosition = new PointF(0, 0);
        private System.Drawing.Point _lastMousePosition;
        private System.Drawing.Point _leftMouseDownPosition;
        private bool _clickCandidate = false;
        private bool _isDragging = false;

        private sealed class LabelRenderItem
        {
            public string Text;
            public RectangleF TextRect;
            public Color Color;
            public RectangleF BboxRect;
            public PointF[] Polygon;
        }

        private List<int> _lastBoxHits = new List<int>();
        private List<int> _labelDrawOrder = new List<int>();
        private List<LabelRenderItem> _renderedLabels = new List<LabelRenderItem>();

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
            lock (_Lock)
            {
                _clickCandidate = false;
                if (_image == null) return;
            }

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
                _clickCandidate = e.Button == MouseButtons.Left;
                if (_clickCandidate)
                {
                    _isDragging = true;
                    _lastMousePosition = e.Location;
                    _leftMouseDownPosition = e.Location;
                }
            }
        }

        private bool WithinClickDistance(System.Drawing.Point point)
        {
            float dx = point.X - _leftMouseDownPosition.X;
            float dy = point.Y - _leftMouseDownPosition.Y;
            return dx * dx + dy * dy <= LabelClickMaxMovePx * LabelClickMaxMovePx;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool shouldInvalidate = false;
            lock (_Lock)
            {
                if (_isDragging)
                {
                    if (_clickCandidate && WithinClickDistance(e.Location)) return;
                    _clickCandidate = false;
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
            bool shouldInvalidate = false;
            lock (_Lock)
            {
                if (e.Button == MouseButtons.Left)
                {
                    _isDragging = false;
                    if (_clickCandidate && WithinClickDistance(e.Location) && ShowVisualization &&
                        LabelDisplayMode != LabelTextMode.None && _image != null && _scale > 0f)
                    {
                        var imagePoint = new PointF(
                            (e.X - _imagePosition.X) / _scale,
                            (e.Y - _imagePosition.Y) / _scale);
                        shouldInvalidate = PromoteLabelAtImagePointUnsafe(imagePoint);
                    }
                    _clickCandidate = false;
                }
            }
            if (shouldInvalidate)
            {
                Invalidate();
            }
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
                // 计算图片右/下边界
                float farEdge = position + scaledSize;

                // 核心逻辑：确保图片始终在可视区域内至少露出 100px
                float minEdge = 100 - scaledSize;  // 当图片完全左/上移时，右/下边界至少露出 100px
                float maxEdge = panelSize - 100;   // 当图片完全右/下移时，左/上边界至少露出 100px

                newPosition = Clamp(position, minEdge, maxEdge);

                // 特殊场景优化：当图片尺寸小于 Panel 时，强制居中（可选）
                //if (scaledSize < panelSize)
                //{
                //    newPosition = Clamp(position, 100, panelSize - scaledSize - 100);
                //}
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
            _lastBoxHits.Clear();
            _renderedLabels.Clear();
            _clickCandidate = false;
        }

        private bool PromoteLabelAtImagePointUnsafe(PointF imagePoint)
        {
            if (_renderedLabels.Count == 0) return false;
            foreach (int index in _labelDrawOrder)
            {
                var entry = _renderedLabels[index];
                if (entry.TextRect.Contains(imagePoint))
                {
                    _lastBoxHits.Clear();
                    return MoveLabelToFront(index);
                }
            }

            // 同一组框按面积从小到大循环，面积相同按原始索引排序。
            var hits = Enumerable.Range(0, _renderedLabels.Count).Where(index =>
            {
                var entry = _renderedLabels[index];
                return entry.Polygon != null
                    ? IsPointInPolygon(imagePoint, entry.Polygon)
                    : entry.BboxRect.Contains(imagePoint);
            }).OrderBy(index =>
            {
                var entry = _renderedLabels[index];
                return entry.Polygon != null
                    ? ComputePolygonArea(entry.Polygon)
                    : entry.BboxRect.Width * entry.BboxRect.Height;
            }).ToList();
            int previous = hits.SequenceEqual(_lastBoxHits) ? hits.IndexOf(_labelDrawOrder[_labelDrawOrder.Count - 1]) : -1;
            _lastBoxHits = hits;
            return hits.Count > 0 && MoveLabelToFront(hits[(previous + 1) % hits.Count]);
        }

        private bool MoveLabelToFront(int index)
        {
            if (_labelDrawOrder[_labelDrawOrder.Count - 1] == index) return false;
            _labelDrawOrder.Remove(index);
            _labelDrawOrder.Add(index);
            return true;
        }

        private static bool IsPointInPolygon(PointF point, PointF[] polygon)
        {
            if (polygon == null || polygon.Length < 3) return false;
            bool inside = false;
            for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
            {
                bool intersects = ((polygon[i].Y > point.Y) != (polygon[j].Y > point.Y)) &&
                    (point.X < (polygon[j].X - polygon[i].X) * (point.Y - polygon[i].Y) / (polygon[j].Y - polygon[i].Y) + polygon[i].X);
                if (intersects) inside = !inside;
            }
            return inside;
        }

        private static float ComputePolygonArea(PointF[] polygon)
        {
            if (polygon == null || polygon.Length < 3) return 0f;
            float sum = 0f;
            for (int i = 0; i < polygon.Length; i++)
            {
                PointF a = polygon[i];
                PointF b = polygon[(i + 1) % polygon.Length];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return Math.Abs(sum) * 0.5f;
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
            bool? statusOk = sampleResults != null && sampleResults.Count > 0
                ? sampleResults[0].Ok
                : null;
            string legacyStatusText = "OK";
            bool drawLegacyStatus = ShowStatusText;
            if (!statusOk.HasValue && (sampleResults == null || sampleResults.Count == 0))
            {
                legacyStatusText = "No Result";
                drawLegacyStatus = true;
            }

            if (!ShowVisualization)
            {
                if (recordHitItems) _renderedLabels.Clear();
                if (statusOk.HasValue) DrawStatusBadge(e.Graphics, statusOk.Value);
                return;
            }

            float borderWidth = Math.Max(1, 2 / _scale); // 更细的边框

            // 屏幕渲染字号按 clamp(baseFont * scale, baseFont, 128) * labelFontScale 计算
            const float MaxFontPx = 128f;
            float baseFontPx = VisualizationBaseFontSize;
            float screenFontPx = Math.Min(Math.Max(baseFontPx * _scale, baseFontPx), MaxFontPx) * _labelFontScale;
            float fontSize = Math.Max(VisualizationMinFontSize, screenFontPx / _scale);

            var pendingLabels = new List<LabelRenderItem>();

            // 第一遍绘制所有掩膜、折线和边框，第二遍按顺序绘制全部标签，避免框/掩膜遮挡文字
            if (sampleResults != null && sampleResults.Count > 0)
            {
                var sampleResult = sampleResults[0];
                int topLeftLabelIndex = 0;
                float safeScale = Math.Max(_scale, 1e-6f);
                float topLeftPadding = Math.Max(2f, 10f / safeScale);

                using (Font font = CreateLabelFont(fontSize))
                {
                    foreach (var objResult in sampleResult.Results)
                    {
                        string categoryName = objResult.CategoryName ?? string.Empty;
                        float score = objResult.Score;
                        var bbox = objResult.Bbox;
                        bool hasBbox = objResult.WithBbox && bbox != null && bbox.Count >= 4;

                        string categoryNameLower = categoryName.ToLower();
                        Color color = categoryNameLower.Contains("ok") ? Color.Green : Color.Red;
                        string label = LabelDisplayMode == LabelTextMode.None ? null
                            : LabelDisplayMode == LabelTextMode.CategoryAndScore ? $"{categoryName} {score:F2}" : categoryName;
                        SizeF textSize = string.IsNullOrEmpty(label) ? SizeF.Empty : e.Graphics.MeasureString(label, font);

                        if (!statusOk.HasValue && !categoryNameLower.Contains("ok"))
                        {
                            legacyStatusText = "NG";
                        }

                        if (!hasBbox)
                        {
                            if (!string.IsNullOrEmpty(label))
                            {
                                float textTopY = topLeftPadding + topLeftLabelIndex * (textSize.Height + topLeftPadding / 2f);
                                pendingLabels.Add(new LabelRenderItem
                                {
                                    Text = label,
                                    TextRect = new RectangleF(topLeftPadding, textTopY, textSize.Width, textSize.Height),
                                    Color = color,
                                });
                                topLeftLabelIndex++;
                            }
                            continue;
                        }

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

                        if (objResult.WithAngle)
                        {
                            float cx = (float)bbox[0];
                            float cy = (float)bbox[1];
                            float w = (float)bbox[2];
                            float h = (float)bbox[3];
                            float angle = objResult.Angle;

                            PointF[] points = new PointF[4];
                            float cos = (float)Math.Cos(angle);
                            float sin = (float)Math.Sin(angle);
                            float[] offsets = new float[] {
                                -w / 2, -h / 2,
                                w / 2, -h / 2,
                                w / 2, h / 2,
                                -w / 2, h / 2
                            };
                            for (int i = 0; i < 4; i++)
                            {
                                float ox = offsets[i * 2];
                                float oy = offsets[i * 2 + 1];
                                points[i] = new PointF(cx + ox * cos - oy * sin, cy + ox * sin + oy * cos);
                            }

                            using (Pen pen = new Pen(color, borderWidth))
                            {
                                for (int i = 0; i < 4; i++)
                                {
                                    e.Graphics.DrawLine(pen, points[i], points[(i + 1) % 4]);
                                }
                            }

                            if (!string.IsNullOrEmpty(label))
                            {
                                PointF textLoc = ComputeRotatedLabelLocation(points, textSize);
                                pendingLabels.Add(new LabelRenderItem
                                {
                                    Text = label,
                                    TextRect = new RectangleF(textLoc.X, textLoc.Y, textSize.Width, textSize.Height),
                                    Color = color,
                                    Polygon = points,
                                });
                            }
                        }
                        else
                        {
                            float x = (float)bbox[0];
                            float y = (float)bbox[1];
                            float w = (float)bbox[2];
                            float h = (float)bbox[3];

                            // 完整原图尺寸的掩膜沿用原图坐标，局部掩膜映射到检测框。
                            if (objResult.WithMask && objResult.Mask != null && !objResult.Mask.Empty())
                            {
                                bool fullImageMask = _image != null
                                    && objResult.Mask.Width == _image.Width
                                    && objResult.Mask.Height == _image.Height;
                                DrawVisiblePixels(e.Graphics, objResult.Mask, fullImageMask
                                    ? new RectangleF(0, 0, _image.Width, _image.Height)
                                    : new RectangleF(x, y, w, h), null);
                            }

                            using (Pen pen = new Pen(color, borderWidth))
                            {
                                e.Graphics.DrawRectangle(pen, x, y, w, h);
                            }

                            if (!string.IsNullOrEmpty(label))
                            {
                                float textY = y - textSize.Height - 2;
                                pendingLabels.Add(new LabelRenderItem
                                {
                                    Text = label,
                                    TextRect = new RectangleF(x, textY, textSize.Width, textSize.Height),
                                    Color = color,
                                    BboxRect = new RectangleF(x, y, w, h),
                                });
                            }
                        }
                    }

                    if (pendingLabels.Count > 0)
                    {
                        var order = _labelDrawOrder.Count == pendingLabels.Count
                            ? _labelDrawOrder : Enumerable.Range(0, pendingLabels.Count).ToList();
                        if (recordHitItems) _labelDrawOrder = order;
                        using (SolidBrush backgroundBrush = new SolidBrush(Color.FromArgb(255, 0, 0, 0)))
                        {
                            for (int i = 0; i < order.Count; i++)
                            {
                                var item = pendingLabels[order[i]];
                                e.Graphics.FillRectangle(backgroundBrush, item.TextRect);
                                using (SolidBrush textBrush = new SolidBrush(item.Color))
                                {
                                    e.Graphics.DrawString(item.Text, font, textBrush, item.TextRect.X, item.TextRect.Y);
                                }
                            }
                        }
                    }
                }
            }

            if (recordHitItems)
            {
                _renderedLabels = pendingLabels;
            }

            if (statusOk.HasValue)
            {
                DrawStatusBadge(e.Graphics, statusOk.Value);
            }
            else if (drawLegacyStatus)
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
                using (Graphics graphics = Graphics.FromImage(output))
                {
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;

                    float originalScale = _scale;
                    try
                    {
                        _scale = 1.0f;
                        DrawBaseImage(graphics);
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

                return output;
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

            // 计算MinScale，使得图像能缩小到panel最短边的一半大小
            MinScale = (panelMinDimension / 2) / imageMaxDimension;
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
