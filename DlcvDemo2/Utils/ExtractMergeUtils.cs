using System;
using System.Collections.Generic;
using OpenCvSharp;
using CSharpObjectResult = dlcv_infer_csharp.Utils.CSharpObjectResult;

namespace DlcvDemo2
{
    internal sealed class ExtractDetection
    {
        public CSharpObjectResult ObjectResult { get; set; }
        public Rect2d MergeAabb { get; set; }
        public int Order { get; set; }
        public bool TouchesInternalWindowEdge { get; set; }
    }

    internal static class ExtractMergeUtils
    {
        public static bool TouchesInternalWindowEdge(Rect2d box, Rect window, int width, int height)
        {
            const int margin = 6;
            return (window.X > 0 && box.X <= window.X + margin)
                || (window.Y > 0 && box.Y <= window.Y + margin)
                || (window.Right < width && box.Right >= window.Right - margin)
                || (window.Bottom < height && box.Bottom >= window.Bottom - margin);
        }

        private static int CompareRepresentativePriority(ExtractDetection a, ExtractDetection b)
        {
            int edge = a.TouchesInternalWindowEdge.CompareTo(b.TouchesInternalWindowEdge);
            if (edge != 0) return edge;
            var x = a.ObjectResult;
            var y = b.ObjectResult;
            int area = (y.Bbox[2] * y.Bbox[3]).CompareTo(x.Bbox[2] * x.Bbox[3]);
            if (area != 0) return area;
            int score = y.Score.CompareTo(x.Score);
            return score != 0 ? score : a.Order.CompareTo(b.Order);
        }

        public static void MergeExtractResults(List<ExtractDetection> items)
        {
            for (int i = 0; i < items.Count; ++i) items[i].Order = i;
            items.Sort(CompareRepresentativePriority);
            int kept = 0;
            for (int i = 0; i < items.Count; ++i)
            {
                var item = items[i];
                int j = 0;
                while (j < kept && !CanMerge(items[j], item)) ++j;
                if (j < kept)
                    items[j].Order = Math.Min(items[j].Order, item.Order);
                else
                    items[kept++] = item;
            }
            items.RemoveRange(kept, items.Count - kept);
            items.Sort((a, b) => a.Order.CompareTo(b.Order));
        }

        private static bool CanMerge(ExtractDetection rep, ExtractDetection candidate)
        {
            var a = rep.MergeAabb;
            var b = candidate.MergeAabb;
            double w = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X);
            if (w <= 0) return false;
            double h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
            if (h <= 0) return false;

            double areaA = a.Width * a.Height, areaB = b.Width * b.Height;
            if (w * h < 0.2 * Math.Min(areaA, areaB)) return false;
            if (rep.ObjectResult.CategoryName == candidate.ObjectResult.CategoryName) return true;
            string left = (rep.ObjectResult.CategoryName ?? "").Trim();
            string right = (candidate.ObjectResult.CategoryName ?? "").Trim();
            DetectionGeometryUtils.ParseCategoryAngle(left, out int lenA);
            DetectionGeometryUtils.ParseCategoryAngle(right, out int lenB);
            if (lenA == lenB && string.CompareOrdinal(left, 0, right, 0, lenA) == 0)
                return true;
            return candidate.TouchesInternalWindowEdge && !rep.TouchesInternalWindowEdge
                && areaB < areaA && w * h >= 0.5 * areaB;
        }
    }
}
