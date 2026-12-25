using System;
using System.Collections.Generic;
using System.Linq;
using dlcv_infer_csharp;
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
        private const double MergeIouThreshold = 0.2;
        private const double MergeIosThreshold = 0.2;
        private const double CrossCategoryMergeIouThreshold = 0.5;
        private const double CrossCategoryMergeIosThreshold = 0.5;
        private const double InternalWindowEdgeMarginPx = 6.0;

        public static Rect2d GetAabbFromObject(CSharpObjectResult obj)
        {
            if (obj.Bbox == null || obj.Bbox.Count < 4)
            {
                return new Rect2d();
            }

            double w = Math.Abs(obj.Bbox[2]);
            double h = Math.Abs(obj.Bbox[3]);
            if (w <= 0 || h <= 0)
            {
                return new Rect2d();
            }

            if (obj.WithAngle || obj.Bbox.Count == 5)
            {
                double cx = obj.Bbox[0];
                double cy = obj.Bbox[1];
                double angleRad = DetectionGeometryUtils.ResolveObjectAngleRad(obj);
                double cosAbs = Math.Abs(Math.Cos(angleRad));
                double sinAbs = Math.Abs(Math.Sin(angleRad));
                double aabbW = w * cosAbs + h * sinAbs;
                double aabbH = w * sinAbs + h * cosAbs;
                return new Rect2d(cx - aabbW / 2.0, cy - aabbH / 2.0, aabbW, aabbH);
            }

            return new Rect2d(obj.Bbox[0], obj.Bbox[1], w, h);
        }

        public static bool TouchesInternalWindowEdge(
            Rect2d aabb,
            Rect window,
            int fullImageWidth,
            int fullImageHeight,
            double marginPx = InternalWindowEdgeMarginPx)
        {
            if (aabb.Width <= 0 || aabb.Height <= 0 || window.Width <= 0 || window.Height <= 0)
            {
                return false;
            }

            double margin = Math.Max(0.0, marginPx);
            if (window.X > 0 && aabb.X <= window.X + margin)
            {
                return true;
            }

            if (window.Y > 0 && aabb.Y <= window.Y + margin)
            {
                return true;
            }

            if (window.X + window.Width < fullImageWidth
                && aabb.X + aabb.Width >= window.X + window.Width - margin)
            {
                return true;
            }

            if (window.Y + window.Height < fullImageHeight
                && aabb.Y + aabb.Height >= window.Y + window.Height - margin)
            {
                return true;
            }

            return false;
        }

        private sealed class RankedDetection
        {
            public ExtractDetection Detection;
            public string BaseCategory;
        }

        public static List<ExtractDetection> MergeExtractResults(List<ExtractDetection> fullImageDetections)
        {
            var mergedAll = new List<ExtractDetection>();
            if (fullImageDetections == null || fullImageDetections.Count == 0)
            {
                return mergedAll;
            }

            var ranked = new List<RankedDetection>(fullImageDetections.Count);
            foreach (var item in fullImageDetections)
            {
                Rect2d aabb = item.MergeAabb;
                if (aabb.Width <= 0 || aabb.Height <= 0)
                {
                    aabb = GetAabbFromObject(item.ObjectResult);
                }

                if (aabb.Width <= 0 || aabb.Height <= 0)
                {
                    continue;
                }

                string baseName;
                int parsedAngle;
                DetectionGeometryUtils.ParseCategoryAndAngle(item.ObjectResult.CategoryName, out baseName, out parsedAngle);
                ranked.Add(new RankedDetection
                {
                    Detection = new ExtractDetection
                    {
                        ObjectResult = item.ObjectResult,
                        MergeAabb = aabb,
                        Order = item.Order,
                        TouchesInternalWindowEdge = item.TouchesInternalWindowEdge
                    },
                    BaseCategory = baseName ?? string.Empty
                });
            }

            ranked.Sort((a, b) => CompareRepresentativePriority(a.Detection, b.Detection));

            var clusters = new List<RankedDetection>(ranked.Count);
            foreach (var item in ranked)
            {
                bool merged = false;
                for (int i = 0; i < clusters.Count; i++)
                {
                    if (!CanMerge(clusters[i].Detection, clusters[i].BaseCategory, item.Detection, item.BaseCategory))
                    {
                        continue;
                    }

                    clusters[i].Detection.Order = Math.Min(clusters[i].Detection.Order, item.Detection.Order);
                    merged = true;
                    break;
                }

                if (!merged)
                {
                    clusters.Add(item);
                }
            }

            foreach (var cluster in clusters)
            {
                mergedAll.Add(cluster.Detection);
            }

            mergedAll.Sort((a, b) => a.Order.CompareTo(b.Order));
            return mergedAll;
        }

        private static int CompareRepresentativePriority(ExtractDetection a, ExtractDetection b)
        {
            if (a.TouchesInternalWindowEdge != b.TouchesInternalWindowEdge)
            {
                return a.TouchesInternalWindowEdge ? 1 : -1;
            }

            double areaA = GetObjectArea(a.ObjectResult);
            double areaB = GetObjectArea(b.ObjectResult);
            if (Math.Abs(areaA - areaB) > 1e-6)
            {
                return areaA > areaB ? -1 : 1;
            }

            if (Math.Abs(a.ObjectResult.Score - b.ObjectResult.Score) > 1e-6)
            {
                return a.ObjectResult.Score > b.ObjectResult.Score ? -1 : 1;
            }

            return a.Order.CompareTo(b.Order);
        }

        private static double GetObjectArea(CSharpObjectResult obj)
        {
            if (obj.Bbox != null && obj.Bbox.Count >= 4)
            {
                return Math.Abs(obj.Bbox[2] * obj.Bbox[3]);
            }

            return obj.Area > 0 ? obj.Area : 0.0;
        }

        private static bool CanMerge(
            ExtractDetection clusterRep,
            string clusterBaseCategory,
            ExtractDetection candidate,
            string candidateBaseCategory)
        {
            Rect2d a = clusterRep.MergeAabb;
            Rect2d b = candidate.MergeAabb;
            double inter = IntersectionArea(a, b);
            if (inter <= 0)
            {
                return false;
            }

            double areaA = Math.Max(0, a.Width) * Math.Max(0, a.Height);
            double areaB = Math.Max(0, b.Width) * Math.Max(0, b.Height);
            double union = areaA + areaB - inter;
            if (union <= 0)
            {
                return false;
            }

            double iou = inter / union;
            double ios = inter / Math.Max(1e-6, Math.Min(areaA, areaB));
            if (string.Equals(clusterBaseCategory, candidateBaseCategory, StringComparison.Ordinal))
            {
                return iou >= MergeIouThreshold || ios >= MergeIosThreshold;
            }

            if (iou >= CrossCategoryMergeIouThreshold)
            {
                return true;
            }

            return (clusterRep.TouchesInternalWindowEdge || candidate.TouchesInternalWindowEdge)
                && ios >= CrossCategoryMergeIosThreshold;
        }

        private static double IntersectionArea(Rect2d a, Rect2d b)
        {
            double x1 = Math.Max(a.X, b.X);
            double y1 = Math.Max(a.Y, b.Y);
            double x2 = Math.Min(a.X + a.Width, b.X + b.Width);
            double y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
            if (x2 <= x1 || y2 <= y1)
            {
                return 0;
            }

            return (x2 - x1) * (y2 - y1);
        }
    }
}
