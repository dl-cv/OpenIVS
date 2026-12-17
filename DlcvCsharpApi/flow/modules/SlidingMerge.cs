using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace DlcvModules
{
	/// <summary>
	/// 在右侧和下方相邻滑窗的公共区域匹配目标，每组中每个窗口只保留一个结果。
	/// 检测框模式合并框与掩码，最小外接矩模式用每组的轮廓拟合旋转框。
	/// - C# 水平框保持 xywh
	/// - metadata.global_bbox 记录 xyxy，便于后续兼容
	/// </summary>
	public class SlidingMergeResults : BaseModule
	{
#if DEBUG
		/// <summary>
		/// 设为 true 时，在 DEBUG 构建下将各阶段耗时写入 GlobalDebug（仅用于定位热点）。
		/// </summary>
		private static bool LogSlidingMergeInternalPhases = false;
#endif

		private sealed class UnionFind
		{
			private readonly Dictionary<Tuple<int, int>, Tuple<int, int>> _parent = new Dictionary<Tuple<int, int>, Tuple<int, int>>();
			private readonly Dictionary<Tuple<int, int>, HashSet<int>> rootWindows = new Dictionary<Tuple<int, int>, HashSet<int>>();

			public void Add(Tuple<int, int> key)
			{
				if (key == null) return;
				if (!_parent.ContainsKey(key))
				{
					_parent[key] = key;
					rootWindows[key] = new HashSet<int> { key.Item1 };
				}
			}

			public Tuple<int, int> Find(Tuple<int, int> key)
			{
				if (key == null) return null;
				Add(key);
				if (!_parent[key].Equals(key))
				{
					_parent[key] = Find(_parent[key]);
				}
				return _parent[key];
			}

			public bool UnionIfDisjointWindows(Tuple<int, int> a, Tuple<int, int> b)
			{
				if (a == null || b == null) return false;
				Add(a);
				Add(b);
				var ra = Find(a);
				var rb = Find(b);
				if (ra == null || rb == null) return false;
				if (ra.Equals(rb)) return true;
				var winA = rootWindows[ra];
				var winB = rootWindows[rb];
				if (winA.Overlaps(winB)) return false;
				if (winA.Count < winB.Count)
				{
					var tmpR = ra; ra = rb; rb = tmpR;
					var tmpW = winA; winA = winB; winB = tmpW;
				}
				_parent[rb] = ra;
				winA.UnionWith(winB);
				return true;
			}
		}

		private sealed class MinAreaDetGeometry
		{
			public double[] Rbox;
			public Point2f[] Hull;
		}

		private sealed class AlignedBinMaskInfo : IDisposable
		{
			public Mat BinMask;
			public int X1;
			public int Y1;
			public int X2;
			public int Y2;

			public void Dispose()
			{
				if (BinMask != null)
				{
					BinMask.Dispose();
					BinMask = null;
				}
			}
		}

		private sealed class PassthroughDetUpdate
		{
			public JObject Det;
			public bool IsRotated;
			public double[] Aabb;
			public double[] Rbox;
		}

		private sealed class PassthroughEntryPlan
		{
			public JObject Entry;
			public ModuleImage OriginWrap;
			public int OriginIndex;
			public List<PassthroughDetUpdate> Updates;
		}

		private sealed class FastDetSnapshot
		{
			public JObject SourceDet;
			public JObject Metadata;
			public JToken CategoryIdToken;
			public JToken MaskRleToken;
			public string CategoryName;
			public bool HasCategoryName;
			public double Score;
			public bool HasScore;
			public double Area;
			public bool HasArea;
			public bool WithMask;
			public bool HasWithMask;
			public bool IsRotated;
			public double X;
			public double Y;
			public double W;
			public double H;
			public double AngleRad;
			public bool HasUnknownProps;
		}

		private sealed class MaskPlacement
		{
			public JObject Det;
			public double[] Aabb;
		}


		static SlidingMergeResults()
		{
			ModuleRegistry.Register("post_process/sliding_merge", typeof(SlidingMergeResults));
			ModuleRegistry.Register("pre_process/sliding_merge", typeof(SlidingMergeResults));
			ModuleRegistry.Register("features/sliding_merge", typeof(SlidingMergeResults));
		}

		public SlidingMergeResults(int nodeId, string title = null, Dictionary<string, object> properties = null, ExecutionContext context = null)
			: base(nodeId, title, properties, context)
		{
		}

		public override ModuleIO Process(List<ModuleImage> imageList = null, JArray resultList = null)
		{
			var wrappers = imageList ?? new List<ModuleImage>();
			var results = resultList ?? new JArray();
			if (wrappers.Count == 0)
			{
				return new ModuleIO(new List<ModuleImage>(), CloneJArray(results));
			}

#if DEBUG
			Stopwatch swPhase = null;
			if (LogSlidingMergeInternalPhases) swPhase = Stopwatch.StartNew();
#endif

			double iouThRaw = ReadDoubleProperty("iou_threshold", 0.2);
			double iouTh = (double.IsNaN(iouThRaw) || double.IsInfinity(iouThRaw)) ? 0.2 : Math.Max(0.0, iouThRaw);
			bool minRect = string.Equals(ReadStringProperty("merge_mode", "bbox").Trim(), "min_area_rect", StringComparison.OrdinalIgnoreCase);
			bool mergeByCategory = ReadBoolProperty("merge_by_category", true);
			bool dedupResults = ReadBoolProperty("dedup_results", true);

			bool hasSlidingMeta = false;
			for (int wi = 0; wi < wrappers.Count; wi++)
			{
				var w = wrappers[wi];
				if (w != null && w.SlidingMeta != null)
				{
					hasSlidingMeta = true;
					break;
				}
			}

			if (!hasSlidingMeta && !minRect)
			{
				if (TryProcessNoSlidingMetaInPlace(wrappers, results, out ModuleIO passthroughIo))
				{
					return passthroughIo;
				}
			}

			var matcher = MatchChannel(wrappers);
			bool anyId = matcher.HasAnyIdMatch(results);
			var windowDets = new Dictionary<int, List<JObject>>(wrappers.Count);
			for (int i = 0; i < wrappers.Count; i++)
			{
				windowDets[i] = new List<JObject>();
			}
			var otherResults = new List<JToken>();

			foreach (var token in results)
			{
				var entry = token as JObject;
				if (entry == null || !FlowIndex.IsLocalEntry(entry))
				{
					if (token != null) otherResults.Add(token);
					continue;
				}

				var dets = entry["sample_results"] as JArray;
				if (dets == null) continue;

				bool isFiltered = matcher.IsFilteredOther(entry, anyId);
				var positions = matcher.MatchPositions(
					entry,
					strictId: isFiltered,
					preferTransform: true,
					transformExclusive: true,
					indexExclusive: true);
				if (positions.Count == 0)
				{
					if (!isFiltered && FlowIndex.ParsePositiveImageId(entry["image_id"]) <= 0 &&
						FlowIndex.SerializeTransform(entry["transform"]) == null &&
						SafeInt(entry["index"], -1) < 0 && SafeInt(entry["origin_index"], -1) < 0)
					{
						otherResults.Add(entry);
					}
					continue;
				}

				for (int pi = 0; pi < positions.Count; pi++)
				{
					int srcIdx = matcher.SourcePositions[positions[pi]];
					var bucket = windowDets[srcIdx];
					foreach (var sample in dets)
					{
						if (sample is JObject obj) bucket.Add(obj);
					}
				}
			}

#if DEBUG
			if (LogSlidingMergeInternalPhases && swPhase != null)
			{
				swPhase.Stop();
				GlobalDebug.Log($"[sliding_merge] bind windowDets: {swPhase.Elapsed.TotalMilliseconds:F3}ms (windows={wrappers.Count})");
				swPhase.Restart();
			}
#endif

			var originIdxToImgwrap = new SortedDictionary<int, ModuleImage>();
			foreach (var wrap in wrappers)
			{
				if (wrap == null || originIdxToImgwrap.ContainsKey(wrap.OriginalIndex)) continue;
				var originWrap = BuildOriginWrap(wrap, wrap.OriginalIndex);
				if (originWrap != null) originIdxToImgwrap[wrap.OriginalIndex] = originWrap;
			}

			var tCache = new Dictionary<ModuleImage, double[]>();

			double[] getT(ModuleImage wrap)
			{
				if (wrap == null) return new double[] { 1, 0, 0, 0, 1, 0 };
				if (!tCache.TryGetValue(wrap, out double[] t))
				{
					t = BuildTC2O(wrap.TransformState);
					tCache[wrap] = t;
				}
				return t;
			}

			Point2f[] polyFromGlobalBbox(JToken token)
			{
				var bbox = token as JArray;
				if (bbox == null || bbox.Count < 4) return null;

				if (bbox.Count >= 5)
				{
					double cx = SafeDouble(bbox[0]);
					double cy = SafeDouble(bbox[1]);
					double w = Math.Abs(SafeDouble(bbox[2]));
					double h = Math.Abs(SafeDouble(bbox[3]));
					double angle = ReadAngle(bbox, null);
					if (w <= 0.0 || h <= 0.0) return null;
					var rect = new RotatedRect(
						new Point2f((float)cx, (float)cy),
						new Size2f((float)w, (float)h),
						(float)(angle * 180.0 / Math.PI));
					return Cv2.BoxPoints(rect);
				}

				double a0 = SafeDouble(bbox[0]);
				double a1 = SafeDouble(bbox[1]);
				double a2 = SafeDouble(bbox[2]);
				double a3 = SafeDouble(bbox[3]);
				double x1 = a0;
				double y1 = a1;
				double x2 = a2 > a0 && a3 > a1 ? a2 : a0 + Math.Abs(a2);
				double y2 = a2 > a0 && a3 > a1 ? a3 : a1 + Math.Abs(a3);
				return new[]
				{
					new Point2f((float)x1, (float)y1),
					new Point2f((float)x2, (float)y1),
					new Point2f((float)x2, (float)y2),
					new Point2f((float)x1, (float)y2)
				};
			}

			Point2f[] polyForDet(JObject det, ModuleImage wrap, double[] t)
			{
				if (det == null || wrap == null) return null;
				var bbox = det["bbox"] as JArray;
				if (bbox == null || bbox.Count < 4) return null;

				if (t == null) t = getT(wrap);
				if (IsRotatedDet(det))
				{
					double cx = SafeDouble(bbox[0]);
					double cy = SafeDouble(bbox[1]);
					double w = Math.Abs(SafeDouble(bbox[2]));
					double h = Math.Abs(SafeDouble(bbox[3]));
					double angle = ReadAngle(bbox, det);
					if (w <= 0.0 || h <= 0.0) return null;
					var rect = new RotatedRect(
						new Point2f((float)cx, (float)cy),
						new Size2f((float)w, (float)h),
						(float)(angle * 180.0 / Math.PI));
					return TransformPoints(t, Cv2.BoxPoints(rect));
				}

				double x = SafeDouble(bbox[0]);
				double y = SafeDouble(bbox[1]);
				double w0 = Math.Abs(SafeDouble(bbox[2]));
				double h0 = Math.Abs(SafeDouble(bbox[3]));
				if (w0 <= 0.0 || h0 <= 0.0) return null;
				return TransformPoints(t, new[]
				{
					new Point2f((float)x, (float)y),
					new Point2f((float)(x + w0), (float)y),
					new Point2f((float)(x + w0), (float)(y + h0)),
					new Point2f((float)x, (float)(y + h0))
				});
			}

			var detPolyCache = new Dictionary<long, Point2f[]>();
			var detAabbCache = new Dictionary<long, double[]>();
			Point2f[] getDetPoly(int winIdx, int detIdx, JObject det, ModuleImage wrap)
			{
				long key = DetCacheKey(winIdx, detIdx);
				if (!detPolyCache.TryGetValue(key, out Point2f[] poly))
				{
					poly = polyForDet(det, wrap, getT(wrap)) ?? polyFromGlobalBbox(ReadGlobalBbox(det));
					detPolyCache[key] = poly;
				}
				return poly;
			}

			double[] getDetAabb(int winIdx, int detIdx, JObject det, ModuleImage wrap)
			{
				long key = DetCacheKey(winIdx, detIdx);
				if (!detAabbCache.TryGetValue(key, out double[] aabb))
				{
					aabb = TryMapAxisAlignedDetToAabb(det, wrap, getT(wrap));
					if (aabb == null)
					{
						var poly = getDetPoly(winIdx, detIdx, det, wrap);
						aabb = PolyAabb(poly);
					}
					detAabbCache[key] = aabb;
				}
				return aabb;
			}

			JObject mappedAabbDet(JObject det, double[] aabb, bool setCombineFlag, List<JToken> sliceIndexTokens)
			{
				if (det == null || aabb == null) return null;

				int x1 = (int)Math.Round(aabb[0]);
				int y1 = (int)Math.Round(aabb[1]);
				int x2 = (int)Math.Round(aabb[2]);
				int y2 = (int)Math.Round(aabb[3]);
				int w = Math.Max(1, x2 - x1);
				int h = Math.Max(1, y2 - y1);

				var d2 = CloneDetForOutput(det);
				d2["bbox"] = new JArray { x1, y1, w, h };
				d2["with_bbox"] = true;
				d2["with_angle"] = false;
				d2["angle"] = -100.0;

				var meta = CloneMetadataForOutput(det["metadata"] as JObject);
				d2["metadata"] = meta;
				meta["global_bbox"] = new JArray { x1, y1, x2, y2 };
				if (setCombineFlag) meta["combine_flag"] = false;
				if (sliceIndexTokens != null && sliceIndexTokens.Count > 0)
				{
					var sliceArray = new JArray();
					foreach (var token in sliceIndexTokens) if (token != null) sliceArray.Add(token);
					meta["slice_index"] = sliceArray;
				}
				return d2;
			}

			JObject mappedRotatedDet(JObject det, double[] rbox)
			{
				if (det == null || rbox == null || rbox.Length < 5) return null;

				var d2 = CloneDetForOutput(det);
				d2["bbox"] = new JArray { rbox[0], rbox[1], rbox[2], rbox[3] };
				d2["with_bbox"] = true;
				d2["with_angle"] = true;
				d2["angle"] = rbox[4];

				var meta = CloneMetadataForOutput(det["metadata"] as JObject);
				d2["metadata"] = meta;
				meta["global_bbox"] = new JArray { rbox[0], rbox[1], rbox[2], rbox[3], rbox[4] };
				meta["is_rotated"] = true;
				return d2;
			}

			List<JObject> toGlobalItemsForWindow(int winIdx, ModuleImage wrap)
			{
				var items = new List<JObject>();
				if (wrap == null || !windowDets.TryGetValue(winIdx, out List<JObject> dets)) return items;
				var t = getT(wrap);

				for (int detIdx = 0; detIdx < dets.Count; detIdx++)
				{
					var det = dets[detIdx];
					if (det == null) continue;
					if (minRect)
					{
						var geomMin = ExtractGlobalMinAreaGeometry(det, wrap, t, null, null);
						if (geomMin == null)
						{
							geomMin = ExtractGlobalMinAreaGeometry(det, wrap, t, getDetPoly(winIdx, detIdx, det, wrap), null);
						}
						if (geomMin != null && geomMin.Rbox != null) items.Add(BuildMinAreaRectOutputDet(det, geomMin.Rbox, null));
						continue;
					}
					if (IsRotatedDet(det))
					{
						var rbox = RBoxLocalToGlobal(det, wrap, t);
						if (rbox == null)
						{
							var gb = ReadGlobalBbox(det) as JArray;
							if (gb != null && gb.Count >= 5)
							{
								rbox = new[]
								{
									SafeDouble(gb[0]),
									SafeDouble(gb[1]),
									Math.Abs(SafeDouble(gb[2])),
									Math.Abs(SafeDouble(gb[3])),
									ReadAngle(gb, null)
								};
							}
						}
						if (rbox != null) items.Add(mappedRotatedDet(det, rbox));
						continue;
					}

					var aabb = getDetAabb(winIdx, detIdx, det, wrap);
					if (aabb == null) continue;
					items.Add(mappedAabbDet(det, aabb, false, null));
				}

				return items;
			}

			var originIdxToItems = new Dictionary<int, List<JObject>>();
			if (!dedupResults || !hasSlidingMeta)
			{
#if DEBUG
				if (LogSlidingMergeInternalPhases && swPhase != null)
				{
					swPhase.Stop();
					GlobalDebug.Log($"[sliding_merge] prep passthrough (no neighbor merge): {swPhase.Elapsed.TotalMilliseconds:F3}ms");
					swPhase.Restart();
				}
#endif
				for (int i = 0; i < wrappers.Count; i++)
				{
					var wrap = wrappers[i];
					if (wrap == null) continue;
					AddRange(originIdxToItems, wrap.OriginalIndex, toGlobalItemsForWindow(i, wrap));
				}
#if DEBUG
				if (LogSlidingMergeInternalPhases && swPhase != null)
				{
					swPhase.Stop();
					GlobalDebug.Log($"[sliding_merge] passthrough toGlobalItems: {swPhase.Elapsed.TotalMilliseconds:F3}ms");
					swPhase.Restart();
				}
#endif
				var passthroughIo = BuildOutput(originIdxToImgwrap, originIdxToItems, otherResults);
#if DEBUG
				if (LogSlidingMergeInternalPhases && swPhase != null)
				{
					swPhase.Stop();
					GlobalDebug.Log($"[sliding_merge] BuildOutput: {swPhase.Elapsed.TotalMilliseconds:F3}ms");
				}
#endif
				return passthroughIo;
			}

			var groups = new Dictionary<int, List<int>>();
			for (int i = 0; i < wrappers.Count; i++)
			{
				var wrap = wrappers[i];
				if (wrap == null) continue;
				if (!groups.TryGetValue(wrap.OriginalIndex, out List<int> list))
				{
					list = new List<int>();
					groups[wrap.OriginalIndex] = list;
				}
				list.Add(i);
			}

			foreach (var group in groups)
			{
				var idxList = group.Value;
				if (idxList == null || idxList.Count == 0)
				{
					continue;
				}
				if (idxList.Count == 1)
				{
					int onlyIdx = idxList[0];
					var onlyWrap = wrappers[onlyIdx];
					if (onlyWrap != null)
					{
						AddRange(originIdxToItems, onlyWrap.OriginalIndex, toGlobalItemsForWindow(onlyIdx, onlyWrap));
					}
					continue;
				}

				var gridToIdx = new Dictionary<Tuple<int, int>, int>();
				foreach (int idx in idxList)
				{
					int gx, gy;
					if (TryGetGrid(wrappers[idx] != null ? wrappers[idx].SlidingMeta : null, out gx, out gy))
					{
						gridToIdx[Tuple.Create(gx, gy)] = idx;
					}
				}
				var uf = new UnionFind();
				var winRects = new Dictionary<int, double[]>(idxList.Count);
				var winIsRot = new Dictionary<int, bool[]>(idxList.Count);
				var winPolys = new Dictionary<int, Point2f[][]>(idxList.Count);
				var winAabbs = new Dictionary<int, double[][]>(idxList.Count);
				var winHasMask = new Dictionary<int, bool[]>(idxList.Count);

				foreach (int idx in idxList)
				{
					var wrap = wrappers[idx];
					var t = getT(wrap);
					winRects[idx] = GetSlidingWindowGlobalRect(wrap, t);
					var detsW = windowDets[idx];
					int nDets = detsW.Count;
					var rotsW = new bool[nDets];
					var polysW = new Point2f[nDets][];
					var aabbsW = new double[nDets][];
					var masksW = new bool[nDets];

					for (int j = 0; j < nDets; j++)
					{
						var det = detsW[j];
						if (det == null) continue;
						bool isRot = IsRotatedDet(det);
						rotsW[j] = isRot;
						masksW[j] = HasValidMaskPayload(det);
						Point2f[] poly = null;
						if (isRot)
						{
							var rboxG = RBoxLocalToGlobal(det, wrap, t);
							if (rboxG != null) poly = RBoxToCorners(rboxG);
						}
						if (poly == null) poly = getDetPoly(idx, j, det, wrap);
						if (!IsFinitePoly(poly)) continue;
						polysW[j] = poly;
						aabbsW[j] = PolyAabb(poly);
					}
					winIsRot[idx] = rotsW;
					winPolys[idx] = polysW;
					winAabbs[idx] = aabbsW;
					winHasMask[idx] = masksW;
				}

				var iouMaskCache = new Dictionary<long, AlignedBinMaskInfo>();
				var iouEdges = new List<Tuple<double, int, int, int, int>>();
				try
				{
					foreach (var kv in gridToIdx)
					{
						int gx = kv.Key.Item1;
						int gy = kv.Key.Item2;
						int curIdx = kv.Value;
						var detsA = windowDets[curIdx];
						if (detsA.Count == 0) continue;
						var rA = winRects[curIdx];

						foreach (var nbKey in new[] { Tuple.Create(gx + 1, gy), Tuple.Create(gx, gy + 1) })
						{
							if (!gridToIdx.TryGetValue(nbKey, out int nbIdx)) continue;
							var detsB = windowDets[nbIdx];
							if (detsB.Count == 0) continue;
							var rB = winRects[nbIdx];
							double rx1 = Math.Max(rA[0], rB[0]);
							double ry1 = Math.Max(rA[1], rB[1]);
							double rx2 = Math.Min(rA[2], rB[2]);
							double ry2 = Math.Min(rA[3], rB[3]);
							if (!(rx2 > rx1 && ry2 > ry1) || !AreFiniteCoords(rx1, ry1, rx2, ry2)) continue;

							CollectOverlapIouEdges(
								detsA, winPolys[curIdx], winAabbs[curIdx], winIsRot[curIdx], winHasMask[curIdx], curIdx,
								detsB, winPolys[nbIdx], winAabbs[nbIdx], winIsRot[nbIdx], winHasMask[nbIdx], nbIdx,
								rx1, ry1, rx2, ry2, iouTh, mergeByCategory, iouMaskCache, iouEdges);
						}
					}
				}
				finally
				{
					foreach (var kv in iouMaskCache)
					{
						if (kv.Value != null) kv.Value.Dispose();
					}
					iouMaskCache.Clear();
				}

				iouEdges.Sort((a, b) =>
				{
					int cmp = b.Item1.CompareTo(a.Item1);
					if (cmp != 0) return cmp;
					cmp = a.Item2.CompareTo(b.Item2);
					if (cmp != 0) return cmp;
					cmp = a.Item3.CompareTo(b.Item3);
					if (cmp != 0) return cmp;
					cmp = a.Item4.CompareTo(b.Item4);
					if (cmp != 0) return cmp;
					return a.Item5.CompareTo(b.Item5);
				});
				for (int ei = 0; ei < iouEdges.Count; ei++)
				{
					var e = iouEdges[ei];
					uf.UnionIfDisjointWindows(Tuple.Create(e.Item2, e.Item3), Tuple.Create(e.Item4, e.Item5));
				}

				if (!originIdxToItems.TryGetValue(group.Key, out List<JObject> mergedItems))
				{
					mergedItems = new List<JObject>();
					originIdxToItems[group.Key] = mergedItems;
				}

				var rootToMembers = new Dictionary<Tuple<int, int>, List<Tuple<int, int>>>();
				var rootsInOrder = new List<Tuple<int, int>>();
				foreach (int idx in idxList)
				{
					int nd = windowDets[idx].Count;
					for (int j = 0; j < nd; j++)
					{
						if (winPolys[idx][j] == null) continue;
						var uid = Tuple.Create(idx, j);
						uf.Add(uid);
						var root = uf.Find(uid);
						if (!rootToMembers.TryGetValue(root, out List<Tuple<int, int>> members))
						{
							members = new List<Tuple<int, int>>();
							rootToMembers[root] = members;
							rootsInOrder.Add(root);
						}
						members.Add(uid);
					}
				}

				var precomputedLocalGeoms = minRect ? PrecomputeMinAreaLocalGeometries(rootsInOrder, rootToMembers, windowDets) : null;

				void AppendMinAreaGroup(List<Tuple<int, int>> members, Mat kernel)
				{
					Tuple<int, int> bestUid = null;
					double bestScore = -1.0;
					double bestArea = -1.0;
					double[] bestRbox = null;
					var memberHulls = new List<Point2f[]>(members.Count);
					int totalHullPts = 0;
					var sliceIndexUnion = new HashSet<string>(StringComparer.Ordinal);
					var sliceIndexTokens = new List<JToken>();

					foreach (var uid in members)
					{
						var d = windowDets[uid.Item1][uid.Item2];
						var wrap = wrappers[uid.Item1];
						var tCur = getT(wrap);
						MinAreaDetGeometry geomM = null;
						long key = ((long)uid.Item1 << 32) | (uint)uid.Item2;
						if (precomputedLocalGeoms != null && precomputedLocalGeoms.TryGetValue(key, out MinAreaDetGeometry localGeom) && localGeom != null)
						{
							if (IsPureTranslationMatrix(tCur))
							{
								double tx = (tCur != null && tCur.Length >= 6) ? tCur[2] : 0.0;
								double ty = (tCur != null && tCur.Length >= 6) ? tCur[5] : 0.0;
								var rbLocal = localGeom.Rbox;
								Point2f[] hullGlobal = null;
								if (localGeom.Hull != null && localGeom.Hull.Length > 0)
								{
									hullGlobal = new Point2f[localGeom.Hull.Length];
									for (int hi = 0; hi < localGeom.Hull.Length; hi++)
									{
										hullGlobal[hi] = new Point2f((float)(localGeom.Hull[hi].X + tx), (float)(localGeom.Hull[hi].Y + ty));
									}
								}
								geomM = new MinAreaDetGeometry
								{
									Rbox = new double[] { rbLocal[0] + tx, rbLocal[1] + ty, rbLocal[2], rbLocal[3], rbLocal[4] },
									Hull = hullGlobal,
								};
							}
							else
							{
								var pts = TransformPoints(tCur, localGeom.Hull);
								var rbox = FitRBoxFromPoints(pts);
								if (rbox != null)
								{
									geomM = new MinAreaDetGeometry { Rbox = rbox, Hull = pts };
								}
							}
						}
						else
						{
							geomM = ExtractGlobalMinAreaGeometry(d, wrap, tCur, winPolys[uid.Item1][uid.Item2], kernel);
						}
						if (geomM == null || geomM.Rbox == null) continue;
						var rb = geomM.Rbox;
						if (geomM.Hull != null && geomM.Hull.Length > 0)
						{
							memberHulls.Add(geomM.Hull);
							totalHullPts += geomM.Hull.Length;
						}
						double sc = SafeDouble(d["score"]);
						double ar = rb[2] * rb[3];
						if (bestUid == null || sc > bestScore || (sc == bestScore && ar > bestArea))
						{
							bestScore = sc;
							bestArea = ar;
							bestUid = uid;
							bestRbox = rb;
						}
						var meta = d["metadata"] as JObject;
						var sliceIndex = meta != null ? meta["slice_index"] : null;
						if (sliceIndex != null)
						{
							string skey = sliceIndex.ToString(Newtonsoft.Json.Formatting.None);
							if (sliceIndexUnion.Add(skey)) sliceIndexTokens.Add(sliceIndex.DeepClone());
						}
					}

					if (bestUid == null || bestRbox == null) return;
					double[] mergedRbox = bestRbox;
					if (memberHulls.Count > 1 && totalHullPts > 0)
					{
						var mergedPts = new Point2f[totalHullPts];
						int offset = 0;
						for (int hi = 0; hi < memberHulls.Count; hi++)
						{
							var hull = memberHulls[hi];
							Array.Copy(hull, 0, mergedPts, offset, hull.Length);
							offset += hull.Length;
						}
						var fitted = FitRBoxFromPoints(mergedPts);
						if (fitted != null) mergedRbox = fitted;
					}

					var repDet = windowDets[bestUid.Item1][bestUid.Item2];
					var outDet = BuildMinAreaRectOutputDet(repDet, mergedRbox, sliceIndexTokens);
					if (outDet != null) mergedItems.Add(outDet);
				}

				using (var kernel = minRect ? Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2, 2)) : null)
				foreach (var root in rootsInOrder)
				{
					var members = rootToMembers[root];
					if (minRect)
					{
						AppendMinAreaGroup(members, kernel);
						continue;
					}
					bool hasAnyMask = false;
					bool hasAnyRot = false;
					foreach (var uid in members)
					{
						if (winHasMask[uid.Item1][uid.Item2]) hasAnyMask = true;
						if (winIsRot[uid.Item1][uid.Item2]) hasAnyRot = true;
					}

					if (!hasAnyMask && hasAnyRot)
					{
						Tuple<int, int> bestUid = null;
						double bestScore = -1.0;
						var memberPts = new List<Point2f>(members.Count * 4);
						var sliceIndexUnion = new HashSet<string>(StringComparer.Ordinal);
						var sliceIndexTokens = new List<JToken>();
						foreach (var uid in members)
						{
							var d = windowDets[uid.Item1][uid.Item2];
							var pts = winPolys[uid.Item1][uid.Item2];
							if (pts != null) memberPts.AddRange(pts);
							double sc = SafeDouble(d["score"]);
							if (bestUid == null || sc > bestScore)
							{
								bestScore = sc;
								bestUid = uid;
							}
							var meta = d["metadata"] as JObject;
							var sliceIndex = meta != null ? meta["slice_index"] : null;
							if (sliceIndex != null)
							{
								string skey = sliceIndex.ToString(Newtonsoft.Json.Formatting.None);
								if (sliceIndexUnion.Add(skey)) sliceIndexTokens.Add(sliceIndex.DeepClone());
							}
						}
						if (bestUid == null || memberPts.Count == 0) continue;
						var repDet = windowDets[bestUid.Item1][bestUid.Item2];
						double[] rbox = members.Count == 1
							? RBoxLocalToGlobal(repDet, wrappers[bestUid.Item1], getT(wrappers[bestUid.Item1]))
							: null;
						if (rbox == null) rbox = FitRBoxFromPoints(memberPts.ToArray());
						var outRot = mappedRotatedDet(repDet, rbox);
						if (outRot != null)
						{
							if (sliceIndexTokens.Count > 0 && outRot["metadata"] is JObject mRot)
							{
								var sliceArr = new JArray();
								foreach (var tok in sliceIndexTokens) if (tok != null) sliceArr.Add(tok);
								mRot["slice_index"] = sliceArr;
							}
							mergedItems.Add(outRot);
						}
						continue;
					}

					double[] unionAabb = null;
					double mergedScore = 0.0;
					double bestScoreBox = -1.0;
					JToken mergedCatId = null;
					string mergedCatName = null;
					var sliceUnion = new HashSet<string>(StringComparer.Ordinal);
					var sliceTokens = new List<JToken>();
					var maskPlacements = new List<MaskPlacement>();
					JObject seedDet = null;

					foreach (var uid in members)
					{
						var det = windowDets[uid.Item1][uid.Item2];
						var aabb = winAabbs[uid.Item1][uid.Item2];
						if (aabb == null) continue;
						if (seedDet == null) seedDet = det;
						unionAabb = CombineAabb(unionAabb, aabb);
						double score = SafeDouble(det["score"]);
						if (score > bestScoreBox)
						{
							bestScoreBox = score;
							mergedScore = score;
							if (det["category_id"] != null) mergedCatId = det["category_id"].DeepClone();
							mergedCatName = det.Value<string>("category_name");
						}
						if (mergedCatId == null && det["category_id"] != null) mergedCatId = det["category_id"].DeepClone();
						if (mergedCatName == null) mergedCatName = det.Value<string>("category_name");
						if (HasValidMaskPayload(det))
						{
							maskPlacements.Add(new MaskPlacement { Det = det, Aabb = (double[])aabb.Clone() });
						}
						var meta = det["metadata"] as JObject;
						var sliceIndex = meta != null ? meta["slice_index"] : null;
						if (sliceIndex != null)
						{
							string key = sliceIndex.ToString(Newtonsoft.Json.Formatting.None);
							if (sliceUnion.Add(key)) sliceTokens.Add(sliceIndex.DeepClone());
						}
					}
					if (unionAabb == null || seedDet == null) continue;
					var mergedMaskRle = BuildMergedMaskRle(maskPlacements, unionAabb);
					var merged = mappedAabbDet(seedDet, unionAabb, true, sliceTokens);
					if (merged != null)
					{
						merged.Remove("mask_min_area_rect");
						merged["score"] = mergedScore;
						merged["category_id"] = mergedCatId != null ? mergedCatId : JValue.CreateNull();
						merged["category_name"] = mergedCatName;
						if (mergedMaskRle != null)
						{
							merged["with_mask"] = true;
							merged["mask_rle"] = mergedMaskRle;
							double area = MaskRleUtils.CalculateMaskArea(mergedMaskRle);
							merged["area"] = area;
							if (merged["mask_area"] != null) merged["mask_area"] = area;
							merged.Remove("mask_array");
						}
						else
						{
							merged["with_mask"] = false;
							merged.Remove("mask_area");
							merged.Remove("mask_rle");
							merged.Remove("mask_array");
						}
						var metaOut = merged["metadata"] as JObject;
						if (metaOut == null)
						{
							metaOut = new JObject();
							merged["metadata"] = metaOut;
						}
						metaOut["merge_mode"] = mergedMaskRle != null ? "mask_union" : "bbox_union";
						mergedItems.Add(merged);
					}
				}
			}

			return BuildOutput(originIdxToImgwrap, originIdxToItems, otherResults);
		}

		private ModuleIO BuildOutput(
			SortedDictionary<int, ModuleImage> originIdxToImgwrap,
			Dictionary<int, List<JObject>> originIdxToItems,
			List<JToken> otherResults)
		{
			var outImages = new List<ModuleImage>();
			var outResults = new JArray();
			int outIdx = 0;

			foreach (var kv in originIdxToImgwrap)
			{
				if (kv.Value == null) continue;
				outImages.Add(kv.Value);

				var dets = new JArray();
				if (originIdxToItems.TryGetValue(kv.Key, out List<JObject> items))
				{
					foreach (var item in items) dets.Add(item);
				}

				outResults.Add(MakeLocalResult(
					kv.Value,
					dets,
					index: outIdx,
					originIndex: kv.Key,
					transform: null,
					hasTransformOverride: true));
				outIdx += 1;
			}

			foreach (var token in otherResults)
			{
				if (token != null) outResults.Add(token);
			}

			GetFlowRelations().RegisterImages(outImages);
			return new ModuleIO(outImages, outResults);
		}

		private double ReadDoubleProperty(string key, double defaultValue)
		{
			if (Properties != null && Properties.TryGetValue(key, out object value) && value != null)
			{
				try { return Convert.ToDouble(value, CultureInfo.InvariantCulture); } catch { }
			}
			return defaultValue;
		}

		private bool ReadBoolProperty(string key, bool defaultValue)
		{
			if (Properties != null && Properties.TryGetValue(key, out object value) && value != null)
			{
				if (value is bool b) return b;
				if (bool.TryParse(value.ToString(), out bool parsed)) return parsed;
				if (int.TryParse(value.ToString(), out int parsedInt)) return parsedInt != 0;
			}
			return defaultValue;
		}

		private string ReadStringProperty(string key, string defaultValue)
		{
			if (Properties != null && Properties.TryGetValue(key, out object value) && value != null)
			{
				string s = value.ToString();
				if (!string.IsNullOrWhiteSpace(s)) return s;
			}
			return defaultValue;
		}

		private ModuleImage BuildOriginWrap(ModuleImage wrap, int originIdx)
		{
			if (wrap == null) return null;
			var origin = wrap.OriginalImage;
			int w0 = origin != null && !origin.Empty() ? origin.Width : 0;
			int h0 = origin != null && !origin.Empty() ? origin.Height : 0;
			if ((w0 <= 0 || h0 <= 0) && wrap.TransformState != null)
			{
				w0 = wrap.TransformState.OriginalWidth;
				h0 = wrap.TransformState.OriginalHeight;
			}
			if (w0 <= 0 || h0 <= 0) return null;
			if (origin == null || origin.Empty())
			{
				origin = new Mat(h0, w0, MatType.CV_8UC3, Scalar.Black);
			}
			var relations = GetFlowRelations();
			long parentTarget = wrap.ParentImageId > 0 ? relations.ResolveTargetId(wrap.ParentImageId) : 0;
			var originWrap = new ModuleImage(
				origin,
				origin,
				new TransformationState(w0, h0),
				originIdx,
				imageId: 0,
				parentImageId: 0,
				targetId: parentTarget);
			relations.RegisterImage(originWrap);
			return originWrap;
		}

		private static JArray CloneJArray(JArray array)
		{
			return array != null ? (JArray)array.DeepClone() : new JArray();
		}

		private static JObject CloneDetForOutput(JObject det)
		{
			var result = new JObject();
			if (det == null) return result;
			foreach (var prop in det.Properties())
			{
				if (prop == null) continue;
				switch (prop.Name)
				{
					case "bbox":
					case "with_bbox":
					case "with_angle":
					case "angle":
					case "metadata":
						continue;
				}
				result[prop.Name] = CloneJsonTokenForOutput(prop.Value);
			}
			return result;
		}

		private static JObject CloneMetadataForOutput(JObject meta)
		{
			var result = new JObject();
			if (meta == null) return result;
			foreach (var prop in meta.Properties())
			{
				if (prop == null) continue;
				switch (prop.Name)
				{
					case "global_bbox":
					case "combine_flag":
					case "slice_index":
					case "is_rotated":
						continue;
				}
				result[prop.Name] = CloneJsonTokenForOutput(prop.Value);
			}
			return result;
		}

		private bool TryProcessNoSlidingMetaInPlace(List<ModuleImage> wrappers, JArray results, out ModuleIO io)
		{
			io = null;
			if (wrappers == null || results == null || wrappers.Count == 0) return false;

			var localEntries = new List<JObject>(wrappers.Count);
			var otherTokens = new List<JToken>();
			for (int i = 0; i < results.Count; i++)
			{
				var token = results[i];
				if (token is JObject entry && FlowIndex.IsLocalEntry(entry))
				{
					localEntries.Add(entry);
				}
				else if (token != null)
				{
					otherTokens.Add(token);
				}
			}

			if (localEntries.Count != wrappers.Count) return false;

			var plans = new List<PassthroughEntryPlan>(wrappers.Count);
			for (int i = 0; i < wrappers.Count; i++)
			{
				var wrap = wrappers[i];
				var entry = localEntries[i];
				if (wrap == null || entry == null) return false;

				long eid = FlowIndex.ParsePositiveImageId(entry["image_id"]);
				if (eid > 0 && wrap.ImageId > 0 && eid != wrap.ImageId)
				{
					return false;
				}

				string wrapSig = FlowIndex.SerializeTransform(wrap.TransformState);
				string entrySig = FlowIndex.SerializeTransform(entry["transform"]);
				if (!string.IsNullOrEmpty(wrapSig) && !string.IsNullOrEmpty(entrySig) && !string.Equals(wrapSig, entrySig, StringComparison.Ordinal))
				{
					return false;
				}

				var originWrap = BuildOriginWrap(wrap, wrap.OriginalIndex);
				if (originWrap == null) return false;

				var dets = entry["sample_results"] as JArray;
				var updates = new List<PassthroughDetUpdate>(dets != null ? dets.Count : 0);
				var t = BuildTC2O(wrap.TransformState);
				if (dets != null)
				{
					for (int detIdx = 0; detIdx < dets.Count; detIdx++)
					{
						if (!(dets[detIdx] is JObject det)) continue;

						if (IsRotatedDet(det))
						{
							var rbox = RBoxLocalToGlobal(det, wrap, t);
							if (rbox == null)
							{
								var gb = ReadGlobalBbox(det) as JArray;
								if (gb != null && gb.Count >= 5)
								{
									rbox = new[]
									{
										SafeDouble(gb[0]),
										SafeDouble(gb[1]),
										Math.Abs(SafeDouble(gb[2])),
										Math.Abs(SafeDouble(gb[3])),
										ReadAngle(gb, null)
									};
								}
							}
							if (rbox == null) return false;
							updates.Add(new PassthroughDetUpdate { Det = det, IsRotated = true, Rbox = rbox });
							continue;
						}

						var aabb = TryMapAxisAlignedDetToAabb(det, wrap, t);
						if (aabb == null) return false;
						updates.Add(new PassthroughDetUpdate { Det = det, IsRotated = false, Aabb = aabb });
					}
				}

				plans.Add(new PassthroughEntryPlan
				{
					Entry = entry,
					OriginWrap = originWrap,
					OriginIndex = wrap.OriginalIndex,
					Updates = updates
				});
			}

			var outImages = new List<ModuleImage>(plans.Count);
			var outResults = new JArray();
			for (int i = 0; i < plans.Count; i++)
			{
				var plan = plans[i];
				var mappedDets = new JArray();
				for (int j = 0; j < plan.Updates.Count; j++)
				{
					var update = plan.Updates[j];
					ApplyInPlaceMappedDet(update);
					if (update.Det != null) mappedDets.Add(update.Det);
				}

				plan.Entry["index"] = i;
				plan.Entry["origin_index"] = plan.OriginIndex;
				plan.Entry["transform"] = null;
				plan.Entry["sample_results"] = mappedDets;
				if (plan.OriginWrap.ImageId > 0)
				{
					plan.Entry["image_id"] = plan.OriginWrap.ImageId;
				}

				outImages.Add(plan.OriginWrap);
				outResults.Add(plan.Entry);
			}

			for (int i = 0; i < otherTokens.Count; i++)
			{
				outResults.Add(otherTokens[i]);
			}

			GetFlowRelations().RegisterImages(outImages);
			io = new ModuleIO(outImages, outResults);
			return true;
		}

		private static void ApplyInPlaceMappedDet(PassthroughDetUpdate update)
		{
			if (update == null || update.Det == null) return;

			if (update.IsRotated)
			{
				var rbox = update.Rbox;
				if (rbox == null || rbox.Length < 5) return;
				update.Det["bbox"] = new JArray { rbox[0], rbox[1], rbox[2], rbox[3] };
				update.Det["with_bbox"] = true;
				update.Det["with_angle"] = true;
				update.Det["angle"] = rbox[4];

				var meta = EnsureMutableMetadata(update.Det);
				meta["global_bbox"] = new JArray { rbox[0], rbox[1], rbox[2], rbox[3], rbox[4] };
				meta["is_rotated"] = true;
				meta.Remove("combine_flag");
				meta.Remove("slice_index");
				return;
			}

			var aabb = update.Aabb;
			if (aabb == null || aabb.Length < 4) return;

			int x1 = (int)Math.Round(aabb[0]);
			int y1 = (int)Math.Round(aabb[1]);
			int x2 = (int)Math.Round(aabb[2]);
			int y2 = (int)Math.Round(aabb[3]);
			int w = Math.Max(1, x2 - x1);
			int h = Math.Max(1, y2 - y1);

			update.Det["bbox"] = new JArray { x1, y1, w, h };
			update.Det["with_bbox"] = true;
			update.Det["with_angle"] = false;
			update.Det["angle"] = -100.0;

			var metaAligned = EnsureMutableMetadata(update.Det);
			metaAligned["global_bbox"] = new JArray { x1, y1, x2, y2 };
			metaAligned.Remove("combine_flag");
			metaAligned.Remove("slice_index");
			metaAligned.Remove("is_rotated");
		}

		private static JObject EnsureMutableMetadata(JObject det)
		{
			var meta = det != null ? det["metadata"] as JObject : null;
			if (meta == null)
			{
				meta = new JObject();
				if (det != null) det["metadata"] = meta;
			}
			return meta;
		}

		private static bool TryBuildMappedDetFast(JObject det, ModuleImage wrap, double[] t, out JObject mapped)
		{
			mapped = null;
			if (!TrySnapshotFastDet(det, out FastDetSnapshot snap)) return false;
			if (snap.HasUnknownProps) return false;
			if (snap.Metadata != null) return false;
			if (wrap == null) return false;

			if (snap.IsRotated)
			{
				var rbox = FastRBoxLocalToGlobal(snap, wrap, t);
				if (rbox == null) return false;
				mapped = CreateFastMappedRotatedDet(snap, rbox);
				return mapped != null;
			}

			var aabb = FastMapAxisAlignedDetToAabb(snap, t);
			if (aabb == null) return false;
			mapped = CreateFastMappedAabbDet(snap, aabb);
			return mapped != null;
		}

		private static bool TrySnapshotFastDet(JObject det, out FastDetSnapshot snap)
		{
			snap = null;
			if (det == null) return false;

			var bbox = det["bbox"] as JArray;
			if (bbox == null || bbox.Count < 4) return false;

			snap = new FastDetSnapshot();
			snap.SourceDet = det;
			snap.Metadata = det["metadata"] as JObject;
			snap.CategoryIdToken = det["category_id"];
			snap.MaskRleToken = det["mask_rle"];

			if (det["category_name"] != null && det["category_name"].Type != JTokenType.Null)
			{
				snap.CategoryName = det.Value<string>("category_name");
				snap.HasCategoryName = true;
			}
			if (det["score"] != null && det["score"].Type != JTokenType.Null)
			{
				snap.Score = SafeDouble(det["score"]);
				snap.HasScore = true;
			}
			if (det["area"] != null && det["area"].Type != JTokenType.Null)
			{
				snap.Area = SafeDouble(det["area"]);
				snap.HasArea = true;
			}
			if (det["with_mask"] != null && det["with_mask"].Type != JTokenType.Null)
			{
				snap.WithMask = det["with_mask"]?.Value<bool?>() ?? false;
				snap.HasWithMask = true;
			}

			snap.X = SafeDouble(bbox[0]);
			snap.Y = SafeDouble(bbox[1]);
			snap.W = Math.Abs(SafeDouble(bbox[2]));
			snap.H = Math.Abs(SafeDouble(bbox[3]));
			if (snap.W <= 0.0 || snap.H <= 0.0) return false;

			bool withAngle = det["with_angle"]?.Value<bool?>() ?? false;
			double angle = SafeDouble(det["angle"]);
			snap.IsRotated = (withAngle && Math.Abs(angle - (-100.0)) > 1e-8) || bbox.Count >= 5;
			if (snap.IsRotated)
			{
				snap.AngleRad = ReadAngle(bbox, det);
			}

			foreach (var prop in det.Properties())
			{
				if (prop == null) continue;
				switch (prop.Name)
				{
					case "category_id":
					case "category_name":
					case "score":
					case "area":
					case "bbox":
					case "with_bbox":
					case "with_mask":
					case "mask_rle":
					case "with_angle":
					case "angle":
					case "metadata":
						break;
					default:
						snap.HasUnknownProps = true;
						return true;
				}
			}

			return true;
		}

		private static double[] FastMapAxisAlignedDetToAabb(FastDetSnapshot snap, double[] t)
		{
			if (snap == null || snap.IsRotated) return null;
			if (t == null || !IsAxisAlignedTransform(t)) return null;

			double x1 = t[0] * snap.X + t[2];
			double y1 = t[4] * snap.Y + t[5];
			double x2 = t[0] * (snap.X + snap.W) + t[2];
			double y2 = t[4] * (snap.Y + snap.H) + t[5];
			return new[]
			{
				Math.Min(x1, x2),
				Math.Min(y1, y2),
				Math.Max(x1, x2),
				Math.Max(y1, y2)
			};
		}

		private static double[] FastRBoxLocalToGlobal(FastDetSnapshot snap, ModuleImage wrap, double[] t)
		{
			if (snap == null || !snap.IsRotated || wrap == null) return null;
			if (t == null) t = BuildTC2O(wrap.TransformState);

			double ncx = t[0] * snap.X + t[1] * snap.Y + t[2];
			double ncy = t[3] * snap.X + t[4] * snap.Y + t[5];

			double ux = Math.Cos(snap.AngleRad);
			double uy = Math.Sin(snap.AngleRad);
			double vx = -Math.Sin(snap.AngleRad);
			double vy = Math.Cos(snap.AngleRad);
			double tuxX = t[0] * ux + t[1] * uy;
			double tuxY = t[3] * ux + t[4] * uy;
			double tvxX = t[0] * vx + t[1] * vy;
			double tvxY = t[3] * vx + t[4] * vy;
			double scaleW = Math.Sqrt(tuxX * tuxX + tuxY * tuxY);
			double scaleH = Math.Sqrt(tvxX * tvxX + tvxY * tvxY);

			return new[]
			{
				ncx,
				ncy,
				Math.Max(1.0, snap.W * scaleW),
				Math.Max(1.0, snap.H * scaleH),
				Math.Atan2(tuxY, tuxX)
			};
		}

		private static JObject CreateFastMappedAabbDet(FastDetSnapshot snap, double[] aabb)
		{
			if (snap == null || aabb == null) return null;

			int x1 = (int)Math.Round(aabb[0]);
			int y1 = (int)Math.Round(aabb[1]);
			int x2 = (int)Math.Round(aabb[2]);
			int y2 = (int)Math.Round(aabb[3]);
			int w = Math.Max(1, x2 - x1);
			int h = Math.Max(1, y2 - y1);

			var result = new JObject();
			if (snap.CategoryIdToken != null && snap.CategoryIdToken.Type != JTokenType.Null) result["category_id"] = CloneJsonTokenForOutput(snap.CategoryIdToken);
			if (snap.HasCategoryName) result["category_name"] = snap.CategoryName;
			if (snap.HasScore) result["score"] = snap.Score;
			if (snap.HasArea) result["area"] = snap.Area;
			if (snap.HasWithMask) result["with_mask"] = snap.WithMask;
			if (snap.MaskRleToken != null && snap.MaskRleToken.Type != JTokenType.Null) result["mask_rle"] = CloneJsonTokenForOutput(snap.MaskRleToken);
			result["bbox"] = new JArray { x1, y1, w, h };
			result["with_bbox"] = true;
			result["with_angle"] = false;
			result["angle"] = -100.0;
			result["metadata"] = new JObject
			{
				["global_bbox"] = new JArray { x1, y1, x2, y2 }
			};
			return result;
		}


		private static JObject CreateFastMappedRotatedDet(FastDetSnapshot snap, double[] rbox)
		{
			if (snap == null || rbox == null || rbox.Length < 5) return null;

			var result = new JObject();
			if (snap.CategoryIdToken != null && snap.CategoryIdToken.Type != JTokenType.Null) result["category_id"] = CloneJsonTokenForOutput(snap.CategoryIdToken);
			if (snap.HasCategoryName) result["category_name"] = snap.CategoryName;
			if (snap.HasScore) result["score"] = snap.Score;
			if (snap.HasArea) result["area"] = snap.Area;
			if (snap.HasWithMask) result["with_mask"] = snap.WithMask;
			if (snap.MaskRleToken != null && snap.MaskRleToken.Type != JTokenType.Null) result["mask_rle"] = CloneJsonTokenForOutput(snap.MaskRleToken);
			result["bbox"] = new JArray { rbox[0], rbox[1], rbox[2], rbox[3] };
			result["with_bbox"] = true;
			result["with_angle"] = true;
			result["angle"] = rbox[4];
			result["metadata"] = new JObject
			{
				["global_bbox"] = new JArray { rbox[0], rbox[1], rbox[2], rbox[3], rbox[4] },
				["is_rotated"] = true
			};
			return result;
		}

		/// <summary>
		/// 输出侧复制：标量/日期等用新 JValue 包装，避免对整棵子树无条件 DeepClone。
		/// </summary>
		private static JToken CloneJsonTokenForOutput(JToken token)
		{
			if (token == null || token.Type == JTokenType.Null) return JValue.CreateNull();
			switch (token.Type)
			{
				case JTokenType.Integer:
				case JTokenType.Float:
				case JTokenType.String:
				case JTokenType.Boolean:
				case JTokenType.Date:
				case JTokenType.Guid:
				case JTokenType.Uri:
				case JTokenType.TimeSpan:
					return new JValue(((JValue)token).Value);
				case JTokenType.Raw:
					return token.DeepClone();
				default:
					return token.DeepClone();
			}
		}

		private static long DetCacheKey(int winIdx, int detIdx)
		{
			return ((long)(uint)winIdx << 32) | (uint)detIdx;
		}

		private static void AddRange(Dictionary<int, List<JObject>> map, int originIdx, List<JObject> items)
		{
			if (!map.TryGetValue(originIdx, out List<JObject> list))
			{
				list = new List<JObject>();
				map[originIdx] = list;
			}
			if (items != null) list.AddRange(items);
		}

		private static JToken ReadGlobalBbox(JObject det)
		{
			var meta = det != null ? det["metadata"] as JObject : null;
			return meta != null ? meta["global_bbox"] : null;
		}

		private static bool IsRotatedDet(JObject det)
		{
			if (det == null) return false;
			bool withAngle = det["with_angle"]?.Value<bool?>() ?? false;
			double angle = SafeDouble(det["angle"]);
			if (withAngle && Math.Abs(angle - (-100.0)) > 1e-8) return true;

			var bbox = det["bbox"] as JArray;
			if (bbox != null && bbox.Count >= 5) return true;

			var meta = det["metadata"] as JObject;
			return meta != null && (meta["is_rotated"]?.Value<bool?>() ?? false);
		}

		private static bool IsAxisAlignedTransform(double[] t)
		{
			if (t == null || t.Length != 6) return false;
			return Math.Abs(t[1]) <= 1e-8 && Math.Abs(t[3]) <= 1e-8;
		}

		private static double[] TryMapAxisAlignedDetToAabb(JObject det, ModuleImage wrap, double[] t)
		{
			if (det == null || wrap == null || IsRotatedDet(det)) return null;
			var bbox = det["bbox"] as JArray;
			if (bbox == null || bbox.Count < 4) return null;
			if (t == null || !IsAxisAlignedTransform(t)) return null;

			double x = SafeDouble(bbox[0]);
			double y = SafeDouble(bbox[1]);
			double w = Math.Abs(SafeDouble(bbox[2]));
			double h = Math.Abs(SafeDouble(bbox[3]));
			if (w <= 0.0 || h <= 0.0) return null;

			double x1 = t[0] * x + t[2];
			double y1 = t[4] * y + t[5];
			double x2 = t[0] * (x + w) + t[2];
			double y2 = t[4] * (y + h) + t[5];
			return new[]
			{
				Math.Min(x1, x2),
				Math.Min(y1, y2),
				Math.Max(x1, x2),
				Math.Max(y1, y2)
			};
		}

		private static double ReadAngle(JArray bbox, JObject det)
		{
			if (bbox != null && bbox.Count >= 5)
			{
				double a = SafeDouble(bbox[4]);
				return Math.Abs(a) > 3.2 ? a * Math.PI / 180.0 : a;
			}
			double angle = det != null ? SafeDouble(det["angle"]) : 0.0;
			return Math.Abs(angle) > 3.2 ? angle * Math.PI / 180.0 : angle;
		}

		private static double[] BuildTC2O(TransformationState st)
		{
			if (st == null || st.AffineMatrix2x3 == null || st.AffineMatrix2x3.Length != 6)
			{
				return new double[] { 1, 0, 0, 0, 1, 0 };
			}
			try { return TransformationState.Inverse2x3(st.AffineMatrix2x3); }
			catch { return new double[] { 1, 0, 0, 0, 1, 0 }; }
		}

		private static Point2f[] TransformPoints(double[] t, Point2f[] pts)
		{
			if (t == null || t.Length != 6 || pts == null) return null;
			var res = new Point2f[pts.Length];
			for (int i = 0; i < pts.Length; i++)
			{
				double x = pts[i].X;
				double y = pts[i].Y;
				double nx = t[0] * x + t[1] * y + t[2];
				double ny = t[3] * x + t[4] * y + t[5];
				res[i] = new Point2f((float)nx, (float)ny);
			}
			return res;
		}

		private static double[] PolyAabb(Point2f[] poly)
		{
			if (poly == null || poly.Length == 0) return null;
			double minX = double.MaxValue, minY = double.MaxValue;
			double maxX = double.MinValue, maxY = double.MinValue;
			foreach (var p in poly)
			{
				if (p.X < minX) minX = p.X;
				if (p.X > maxX) maxX = p.X;
				if (p.Y < minY) minY = p.Y;
				if (p.Y > maxY) maxY = p.Y;
			}
			return new[] { minX, minY, maxX, maxY };
		}

		private static double[] CombineAabb(double[] a, double[] b)
		{
			if (a == null) return b != null ? (double[])b.Clone() : null;
			if (b == null) return (double[])a.Clone();
			return new[]
			{
				Math.Min(a[0], b[0]),
				Math.Min(a[1], b[1]),
				Math.Max(a[2], b[2]),
				Math.Max(a[3], b[3])
			};
		}

		private static bool HasValidMaskPayload(JObject det)
		{
			if (det == null) return false;
			if (det["mask_rle"] is JObject mr)
			{
				int w = SafeInt(mr["width"], 0);
				int h = SafeInt(mr["height"], 0);
				if (w > 0 && h > 0) return true;
				if (mr["size"] is JArray sz && sz.Count >= 2 && SafeInt(sz[0], 0) > 0 && SafeInt(sz[1], 0) > 0) return true;
			}
			if (det["mask_array"] is JArray rows && rows.Count > 0 && rows[0] is JArray row0 && row0.Count > 0)
			{
				return true;
			}
			return false;
		}

		private static bool AreFiniteCoords(params double[] values)
		{
			for (int i = 0; i < values.Length; i++)
			{
				if (double.IsNaN(values[i]) || double.IsInfinity(values[i])) return false;
			}
			return true;
		}

		private static bool IsFinitePoly(Point2f[] poly)
		{
			if (poly == null || poly.Length < 3) return false;
			for (int i = 0; i < poly.Length; i++)
			{
				if (float.IsNaN(poly[i].X) || float.IsInfinity(poly[i].X) ||
					float.IsNaN(poly[i].Y) || float.IsInfinity(poly[i].Y))
				{
					return false;
				}
			}
			return true;
		}

		private static double[] GetSlidingWindowGlobalRect(ModuleImage wrap, double[] t)
		{
			var st = wrap != null ? wrap.TransformState : null;
			// 滑窗相对于父图的偏移可能还要叠加上游裁图，使用与检测框相同的逆变换。
			var size = st?.OutputSize;
			bool hasSize = size != null && size.Length >= 2 && size[0] > 0 && size[1] > 0;
			bool hasImage = wrap?.ImageObject != null && !wrap.ImageObject.Empty();
			double cw = hasSize ? size[0] : (hasImage ? wrap.ImageObject.Cols : st?.OriginalWidth ?? 0);
			double ch = hasSize ? size[1] : (hasImage ? wrap.ImageObject.Rows : st?.OriginalHeight ?? 0);
			if (cw > 0 && ch > 0 && t != null && t.Length >= 6)
			{
				double[] xs = { 0.0, cw, cw, 0.0 };
				double[] ys = { 0.0, 0.0, ch, ch };
				double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
				double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
				for (int k = 0; k < 4; k++)
				{
					double gx = t[0] * xs[k] + t[1] * ys[k] + t[2];
					double gy = t[3] * xs[k] + t[4] * ys[k] + t[5];
					if (gx < minX) minX = gx;
					if (gy < minY) minY = gy;
					if (gx > maxX) maxX = gx;
					if (gy > maxY) maxY = gy;
				}
				if (maxX > minX && maxY > minY && AreFiniteCoords(minX, minY, maxX, maxY))
				{
					return new[] { minX, minY, maxX, maxY };
				}
			}
			double w0 = st != null ? st.OriginalWidth : 0.0;
			double h0 = st != null ? st.OriginalHeight : 0.0;
			return AreFiniteCoords(w0, h0) ? new[] { 0.0, 0.0, w0, h0 } : new[] { 0.0, 0.0, 0.0, 0.0 };
		}

		private static AlignedBinMaskInfo GetOrBuildIouBinMask(
			Dictionary<long, AlignedBinMaskInfo> cache,
			int winIdx,
			int detIdx,
			JObject detObj,
			double[] aabbG)
		{
			long key = DetCacheKey(winIdx, detIdx);
			if (cache.TryGetValue(key, out AlignedBinMaskInfo cached)) return cached;
			AlignedBinMaskInfo created = null;
			Mat srcMask = DecodeDetMaskMat(detObj);
			if (srcMask != null && !srcMask.Empty() && aabbG != null && aabbG.Length >= 4 && AreFiniteCoords(aabbG))
			{
				Mat resized = null;
				Mat binMask = null;
				try
				{
					int x1i = (int)Math.Round(aabbG[0]);
					int y1i = (int)Math.Round(aabbG[1]);
					int x2i = (int)Math.Round(aabbG[2]);
					int y2i = (int)Math.Round(aabbG[3]);
					int bw = x2i - x1i;
					int bh = y2i - y1i;
					if (bw > 0 && bh > 0)
					{
						Mat working = srcMask;
						if (srcMask.Rows != bh || srcMask.Cols != bw)
						{
							resized = new Mat();
							Cv2.Resize(srcMask, resized, new Size(bw, bh), 0, 0, InterpolationFlags.Linear);
							working = resized;
						}
						binMask = new Mat();
						Cv2.Threshold(working, binMask, 127.0, 255.0, ThresholdTypes.Binary);
						created = new AlignedBinMaskInfo
						{
							BinMask = binMask,
							X1 = x1i,
							Y1 = y1i,
							X2 = x2i,
							Y2 = y2i
						};
						binMask = null;
					}
				}
				catch
				{
					if (binMask != null) binMask.Dispose();
					created = null;
				}
				finally
				{
					if (resized != null) resized.Dispose();
					srcMask.Dispose();
				}
			}
			else if (srcMask != null)
			{
				srcMask.Dispose();
			}
			cache[key] = created;
			return created;
		}

		private static double ComputeIouPairInOverlap(
			JObject da, Point2f[] polyA, double[] aabbA, bool rotA, bool hasMaskA, int curIdx, int ia,
			JObject db, Point2f[] polyB, double[] aabbB, bool rotB, bool hasMaskB, int nbIdx, int ib,
			double cax1, double cay1, double cax2, double cay2,
			double cbx1, double cby1, double cbx2, double cby2,
			double rx1, double ry1, int irx1, int iry1, int irx2, int iry2,
			Point2f[] roiLocalPoly,
			Dictionary<long, AlignedBinMaskInfo> iouMaskCache)
		{
			if (hasMaskA && hasMaskB)
			{
				var infoA = GetOrBuildIouBinMask(iouMaskCache, curIdx, ia, da, aabbA);
				var infoB = GetOrBuildIouBinMask(iouMaskCache, nbIdx, ib, db, aabbB);
				if (infoA != null && infoB != null && infoA.BinMask != null && infoB.BinMask != null)
				{
					int arx1 = Math.Max(infoA.X1, irx1);
					int ary1 = Math.Max(infoA.Y1, iry1);
					int arx2 = Math.Min(infoA.X2, irx2);
					int ary2 = Math.Min(infoA.Y2, iry2);
					int brx1 = Math.Max(infoB.X1, irx1);
					int bry1 = Math.Max(infoB.Y1, iry1);
					int brx2 = Math.Min(infoB.X2, irx2);
					int bry2 = Math.Min(infoB.Y2, iry2);
					if (!(arx2 > arx1 && ary2 > ary1 && brx2 > brx1 && bry2 > bry1)) return 0.0;
					int areaAr, areaBr;
					using (var subAr = new Mat(infoA.BinMask, new Rect(arx1 - infoA.X1, ary1 - infoA.Y1, arx2 - arx1, ary2 - ary1)))
					using (var subBr = new Mat(infoB.BinMask, new Rect(brx1 - infoB.X1, bry1 - infoB.Y1, brx2 - brx1, bry2 - bry1)))
					{
						areaAr = Cv2.CountNonZero(subAr);
						areaBr = Cv2.CountNonZero(subBr);
					}
					if (areaAr <= 0 || areaBr <= 0) return 0.0;
					int ix1 = Math.Max(arx1, brx1);
					int iy1 = Math.Max(ary1, bry1);
					int ix2 = Math.Min(arx2, brx2);
					int iy2 = Math.Min(ary2, bry2);
					int interPx = 0;
					if (ix2 > ix1 && iy2 > iy1)
					{
						using (var subA = new Mat(infoA.BinMask, new Rect(ix1 - infoA.X1, iy1 - infoA.Y1, ix2 - ix1, iy2 - iy1)))
						using (var subB = new Mat(infoB.BinMask, new Rect(ix1 - infoB.X1, iy1 - infoB.Y1, ix2 - ix1, iy2 - iy1)))
						using (var ovMat = new Mat())
						{
							Cv2.BitwiseAnd(subA, subB, ovMat);
							interPx = Cv2.CountNonZero(ovMat);
						}
					}
					int unionPx = areaAr + areaBr - interPx;
					return unionPx > 0 ? (double)interPx / unionPx : 0.0;
				}
			}

			if (rotA || rotB)
			{
				try
				{
					var paS = new Point2f[polyA.Length];
					var pbS = new Point2f[polyB.Length];
					for (int pi = 0; pi < polyA.Length; pi++)
						paS[pi] = new Point2f((float)(polyA[pi].X - rx1), (float)(polyA[pi].Y - ry1));
					for (int pi = 0; pi < polyB.Length; pi++)
						pbS[pi] = new Point2f((float)(polyB[pi].X - rx1), (float)(polyB[pi].Y - ry1));
					double areaAr = Cv2.IntersectConvexConvex(paS, roiLocalPoly, out Point2f[] clipA);
					double areaBr = Cv2.IntersectConvexConvex(pbS, roiLocalPoly, out Point2f[] clipB);
					if (areaAr > 0.0 && areaBr > 0.0 && clipA != null && clipA.Length >= 3 && clipB != null && clipB.Length >= 3)
					{
						double interR = Cv2.IntersectConvexConvex(clipA, clipB, out Point2f[] _);
						double unionR = areaAr + areaBr - interR;
						return unionR > 0.0 ? interR / unionR : 0.0;
					}
				}
				catch
				{
					return 0.0;
				}
				return 0.0;
			}

			double areaBoxA = (cax2 - cax1) * (cay2 - cay1);
			double areaBoxB = (cbx2 - cbx1) * (cby2 - cby1);
			double bx1 = Math.Max(cax1, cbx1);
			double by1 = Math.Max(cay1, cby1);
			double bx2 = Math.Min(cax2, cbx2);
			double by2 = Math.Min(cay2, cby2);
			double interBox = Math.Max(0.0, bx2 - bx1) * Math.Max(0.0, by2 - by1);
			double unionBox = areaBoxA + areaBoxB - interBox;
			return unionBox > 0.0 ? interBox / unionBox : 0.0;
		}

		private static void CollectOverlapIouEdges(
			List<JObject> detsA, Point2f[][] polysA, double[][] aabbsA, bool[] rotsA, bool[] masksA, int curIdx,
			List<JObject> detsB, Point2f[][] polysB, double[][] aabbsB, bool[] rotsB, bool[] masksB, int nbIdx,
			double rx1, double ry1, double rx2, double ry2,
			double iouTh, bool mergeByCategory,
			Dictionary<long, AlignedBinMaskInfo> iouMaskCache,
			List<Tuple<double, int, int, int, int>> iouEdges)
		{
			int irx1 = (int)Math.Round(rx1);
			int iry1 = (int)Math.Round(ry1);
			int irx2 = (int)Math.Round(rx2);
			int iry2 = (int)Math.Round(ry2);
			float rwF = (float)(rx2 - rx1);
			float rhF = (float)(ry2 - ry1);
			var roiLocalPoly = new[]
			{
				new Point2f(0f, 0f),
				new Point2f(rwF, 0f),
				new Point2f(rwF, rhF),
				new Point2f(0f, rhF)
			};

			for (int ia = 0; ia < detsA.Count; ia++)
			{
				var aabbA = aabbsA[ia];
				if (aabbA == null) continue;
				double cax1 = Math.Max(aabbA[0], rx1);
				double cay1 = Math.Max(aabbA[1], ry1);
				double cax2 = Math.Min(aabbA[2], rx2);
				double cay2 = Math.Min(aabbA[3], ry2);
				if (!(cax2 > cax1 && cay2 > cay1)) continue;
				var da = detsA[ia];

				for (int ib = 0; ib < detsB.Count; ib++)
				{
					var db = detsB[ib];
					if (mergeByCategory && !SameCategory(da, db)) continue;
					var aabbB = aabbsB[ib];
					if (aabbB == null) continue;
					double cbx1 = Math.Max(aabbB[0], rx1);
					double cby1 = Math.Max(aabbB[1], ry1);
					double cbx2 = Math.Min(aabbB[2], rx2);
					double cby2 = Math.Min(aabbB[3], ry2);
					if (!(cbx2 > cbx1 && cby2 > cby1)) continue;
					if (!(cax2 > cbx1 && cbx2 > cax1 && cay2 > cby1 && cby2 > cay1)) continue;

					double iouVal = ComputeIouPairInOverlap(
						da, polysA[ia], aabbA, rotsA[ia], masksA[ia], curIdx, ia,
						db, polysB[ib], aabbB, rotsB[ib], masksB[ib], nbIdx, ib,
						cax1, cay1, cax2, cay2, cbx1, cby1, cbx2, cby2,
						rx1, ry1, irx1, iry1, irx2, iry2, roiLocalPoly, iouMaskCache);
					if (iouVal > iouTh)
					{
						iouEdges.Add(Tuple.Create(iouVal, curIdx, ia, nbIdx, ib));
					}
				}
			}
		}

		private static bool TryAabbToIntXYXY(double[] aabb, out int x1, out int y1, out int x2, out int y2)
		{
			x1 = y1 = x2 = y2 = 0;
			if (aabb == null || aabb.Length < 4) return false;
			double ax1 = Math.Min(aabb[0], aabb[2]);
			double ay1 = Math.Min(aabb[1], aabb[3]);
			double ax2 = Math.Max(aabb[0], aabb[2]);
			double ay2 = Math.Max(aabb[1], aabb[3]);
			x1 = (int)Math.Floor(ax1);
			y1 = (int)Math.Floor(ay1);
			x2 = (int)Math.Ceiling(ax2);
			y2 = (int)Math.Ceiling(ay2);
			if (x2 <= x1) x2 = x1 + 1;
			if (y2 <= y1) y2 = y1 + 1;
			return true;
		}

		private static Mat TryParseMaskArrayToMat(JToken token)
		{
			var ja = token as JArray;
			if (ja == null || ja.Count == 0) return null;
			var row0 = ja[0] as JArray;
			if (row0 == null || row0.Count == 0) return null;
			int h = ja.Count;
			int w = row0.Count;
			var mat = new Mat(h, w, MatType.CV_8UC1);
			try
			{
				for (int y = 0; y < h; y++)
				{
					var row = ja[y] as JArray;
					if (row == null || row.Count != w)
					{
						mat.Dispose();
						return null;
					}
					for (int x = 0; x < w; x++)
					{
						byte v = 0;
						try
						{
							double dv = Convert.ToDouble(((JValue)row[x]).Value, CultureInfo.InvariantCulture);
							v = (byte)(dv > 0.0 ? 255 : 0);
						}
						catch
						{
							v = 0;
						}
						mat.Set(y, x, v);
					}
				}
				return mat;
			}
			catch
			{
				mat.Dispose();
				return null;
			}
		}

		private static bool TryBuildAlignedMaskFromDet(JObject det, double[] aabb, out Mat alignedMask)
		{
			alignedMask = null;
			if (det == null || aabb == null) return false;
			if (!TryAabbToIntXYXY(aabb, out int x1, out int y1, out int x2, out int y2)) return false;
			int w = x2 - x1;
			int h = y2 - y1;
			if (w <= 0 || h <= 0) return false;

			Mat srcMask = null;
			try
			{
				var maskRle = det["mask_rle"];
				if (maskRle != null && maskRle.Type != JTokenType.Null)
				{
					srcMask = MaskRleUtils.MaskInfoToMat(maskRle);
				}
				if ((srcMask == null || srcMask.Empty()) && det["mask_array"] != null && det["mask_array"].Type != JTokenType.Null)
				{
					srcMask = TryParseMaskArrayToMat(det["mask_array"]);
				}
				if (srcMask == null || srcMask.Empty()) return false;

				if (srcMask.Rows != h || srcMask.Cols != w)
				{
					alignedMask = new Mat();
					Cv2.Resize(srcMask, alignedMask, new Size(w, h), 0, 0, InterpolationFlags.Nearest);
				}
				else
				{
					alignedMask = srcMask.Clone();
				}
				return alignedMask != null && !alignedMask.Empty();
			}
			catch
			{
				if (alignedMask != null)
				{
					alignedMask.Dispose();
					alignedMask = null;
				}
				return false;
			}
			finally
			{
				if (srcMask != null) srcMask.Dispose();
			}
		}

		private static JToken BuildMergedMaskRle(List<MaskPlacement> placements, double[] unionAabb)
		{
			if (placements == null || placements.Count == 0 || unionAabb == null) return null;
			if (!TryAabbToIntXYXY(unionAabb, out int ux1, out int uy1, out int ux2, out int uy2)) return null;
			int uw = ux2 - ux1;
			int uh = uy2 - uy1;
			if (uw <= 0 || uh <= 0) return null;

			using (var mergedMask = new Mat(uh, uw, MatType.CV_8UC1, Scalar.Black))
			{
				for (int i = 0; i < placements.Count; i++)
				{
					var placement = placements[i];
					if (placement == null || placement.Det == null || placement.Aabb == null) continue;
					if (!TryAabbToIntXYXY(placement.Aabb, out int sx1, out int sy1, out int sx2, out int sy2)) continue;
					int sw = sx2 - sx1;
					int sh = sy2 - sy1;
					if (sw <= 0 || sh <= 0) continue;

					Mat src = null;
					try
					{
						if (!TryBuildAlignedMaskFromDet(placement.Det, placement.Aabb, out src) || src == null || src.Empty()) continue;

						int dstX = sx1 - ux1;
						int dstY = sy1 - uy1;
						int srcX = 0;
						int srcY = 0;
						int rw = src.Cols;
						int rh = src.Rows;

						if (dstX < 0)
						{
							srcX = -dstX;
							rw += dstX;
							dstX = 0;
						}
						if (dstY < 0)
						{
							srcY = -dstY;
							rh += dstY;
							dstY = 0;
						}

						rw = Math.Min(rw, uw - dstX);
						rh = Math.Min(rh, uh - dstY);
						if (rw <= 0 || rh <= 0) continue;
						if (srcX + rw > src.Cols || srcY + rh > src.Rows) continue;

						using (var srcRoi = new Mat(src, new Rect(srcX, srcY, rw, rh)))
						using (var dstRoi = new Mat(mergedMask, new Rect(dstX, dstY, rw, rh)))
						{
							Cv2.Max(dstRoi, srcRoi, dstRoi);
						}
					}
					finally
					{
						if (src != null) src.Dispose();
					}
				}

				if (Cv2.CountNonZero(mergedMask) <= 0) return null;
				return MaskRleUtils.MatToMaskInfo(mergedMask);
			}
		}

		private static bool TryGetGrid(JObject slidingMeta, out int gx, out int gy)
		{
			gx = -1;
			gy = -1;
			if (slidingMeta == null) return false;

			var sliceIndex = slidingMeta["slice_index"] as JArray;
			if (sliceIndex != null)
			{
				if (sliceIndex.Count >= 2 && !(sliceIndex[0] is JArray))
				{
					gy = SafeInt(sliceIndex[0], -1);
					gx = SafeInt(sliceIndex[1], -1);
				}
				else if (sliceIndex.Count > 0 && sliceIndex[0] is JArray nested && nested.Count >= 2)
				{
					gy = SafeInt(nested[0], -1);
					gx = SafeInt(nested[1], -1);
				}
			}

			if (gx < 0 || gy < 0)
			{
				gx = SafeInt(slidingMeta["grid_x"], -1);
				gy = SafeInt(slidingMeta["grid_y"], -1);
			}
			return gx >= 0 && gy >= 0;
		}

		private static bool SameCategory(JObject a, JObject b)
		{
			if (a == null || b == null) return false;
			if (a["category_id"] != null && b["category_id"] != null)
			{
				try { return a["category_id"].Value<int>() == b["category_id"].Value<int>(); } catch { }
			}
			string ca = (a.Value<string>("category_name") ?? string.Empty).Trim().ToLowerInvariant();
			string cb = (b.Value<string>("category_name") ?? string.Empty).Trim().ToLowerInvariant();
			if (ca.Length > 0 || cb.Length > 0) return ca == cb;
			return true;
		}

		private static double[] RBoxLocalToGlobal(JObject det, ModuleImage wrap, double[] t = null)
		{
			if (det == null || wrap == null) return null;
			var bbox = det["bbox"] as JArray;
			if (bbox == null || bbox.Count < 4) return null;

			double cx = SafeDouble(bbox[0]);
			double cy = SafeDouble(bbox[1]);
			double w = Math.Abs(SafeDouble(bbox[2]));
			double h = Math.Abs(SafeDouble(bbox[3]));
			if (w <= 0.0 || h <= 0.0) return null;

			double ang = ReadAngle(bbox, det);
			if (t == null) t = BuildTC2O(wrap.TransformState);
			double ncx = t[0] * cx + t[1] * cy + t[2];
			double ncy = t[3] * cx + t[4] * cy + t[5];

			double ux = Math.Cos(ang);
			double uy = Math.Sin(ang);
			double vx = -Math.Sin(ang);
			double vy = Math.Cos(ang);
			double tuxX = t[0] * ux + t[1] * uy;
			double tuxY = t[3] * ux + t[4] * uy;
			double tvxX = t[0] * vx + t[1] * vy;
			double tvxY = t[3] * vx + t[4] * vy;
			double scaleW = Math.Sqrt(tuxX * tuxX + tuxY * tuxY);
			double scaleH = Math.Sqrt(tvxX * tvxX + tvxY * tvxY);

			return new[]
			{
				ncx,
				ncy,
				Math.Max(1.0, w * scaleW),
				Math.Max(1.0, h * scaleH),
				Math.Atan2(tuxY, tuxX)
			};
		}

		private static double NormalizeAngleLe90Rad(double aRad)
		{
			double x = (aRad + Math.PI / 2.0) % Math.PI;
			if (x < 0.0) x += Math.PI;
			return x - Math.PI / 2.0;
		}

		private static double[] NormalizeRBoxLe90(double cx, double cy, double w, double h, double angRad)
		{
			double nw = Math.Max(1.0, Math.Abs(w));
			double nh = Math.Max(1.0, Math.Abs(h));
			double ang = angRad;
			if (nw < nh)
			{
				double tmp = nw;
				nw = nh;
				nh = tmp;
				ang += Math.PI / 2.0;
			}
			return new[] { cx, cy, nw, nh, NormalizeAngleLe90Rad(ang) };
		}

		private static double[] TransformLocalRBoxToGlobal(double[] localRbox, double[] t)
		{
			if (localRbox == null || localRbox.Length < 5) return null;
			if (t == null || t.Length != 6) t = new double[] { 1, 0, 0, 0, 1, 0 };
			double cx = localRbox[0];
			double cy = localRbox[1];
			double w = Math.Abs(localRbox[2]);
			double h = Math.Abs(localRbox[3]);
			double ang = localRbox[4];

			double ncx = t[0] * cx + t[1] * cy + t[2];
			double ncy = t[3] * cx + t[4] * cy + t[5];
			double ux = Math.Cos(ang);
			double uy = Math.Sin(ang);
			double vx = -Math.Sin(ang);
			double vy = Math.Cos(ang);
			double tuxX = t[0] * ux + t[1] * uy;
			double tuxY = t[3] * ux + t[4] * uy;
			double tvxX = t[0] * vx + t[1] * vy;
			double tvxY = t[3] * vx + t[4] * vy;
			double scaleW = Math.Sqrt(tuxX * tuxX + tuxY * tuxY);
			double scaleH = Math.Sqrt(tvxX * tvxX + tvxY * tvxY);
			return NormalizeRBoxLe90(ncx, ncy, w * Math.Max(scaleW, 1e-8), h * Math.Max(scaleH, 1e-8), Math.Atan2(tuxY, tuxX));
		}

		private const double RadToDeg = 180.0 / Math.PI;

		private static bool IsPureTranslationMatrix(double[] t)
		{
			if (t == null || t.Length != 6) return true;
			return Math.Abs(t[0] - 1.0) <= 1e-9 &&
				Math.Abs(t[1]) <= 1e-9 &&
				Math.Abs(t[3]) <= 1e-9 &&
				Math.Abs(t[4] - 1.0) <= 1e-9;
		}

		private static bool TryGetLocalBboxXywh(JObject det, out double bx, out double by, out double bw, out double bh)
		{
			bx = by = bw = bh = 0.0;
			if (det == null || IsRotatedDet(det)) return false;
			var bbox = det["bbox"] as JArray;
			if (bbox == null || bbox.Count < 4) return false;
			bx = SafeDouble(bbox[0]);
			by = SafeDouble(bbox[1]);
			bw = Math.Abs(SafeDouble(bbox[2]));
			bh = Math.Abs(SafeDouble(bbox[3]));
			return bw > 0.0 && bh > 0.0;
		}

		private static Mat DecodeDetMaskMat(JObject det)
		{
			if (det == null) return null;
			Mat srcMask = null;
			var maskRle = det["mask_rle"];
			if (maskRle != null && maskRle.Type != JTokenType.Null)
			{
				srcMask = MaskRleUtils.MaskInfoToMat(maskRle);
			}
			if ((srcMask == null || srcMask.Empty()) && det["mask_array"] != null && det["mask_array"].Type != JTokenType.Null)
			{
				if (srcMask != null) srcMask.Dispose();
				srcMask = TryParseMaskArrayToMat(det["mask_array"]);
			}
			if (srcMask != null && srcMask.Empty())
			{
				srcMask.Dispose();
				return null;
			}
			return srcMask;
		}

		private static Point[] FlattenContours(Point[][] contours)
		{
			if (contours == null || contours.Length == 0) return null;
			int total = 0;
			int nonEmptyCount = 0;
			int firstIdx = -1;
			for (int i = 0; i < contours.Length; i++)
			{
				var c = contours[i];
				if (c == null || c.Length == 0) continue;
				if (firstIdx < 0) firstIdx = i;
				total += c.Length;
				nonEmptyCount++;
			}
			if (total <= 0 || firstIdx < 0) return null;
			if (nonEmptyCount == 1) return contours[firstIdx];
			var all = new Point[total];
			int offset = 0;
			for (int i = 0; i < contours.Length; i++)
			{
				var c = contours[i];
				if (c == null || c.Length == 0) continue;
				Array.Copy(c, 0, all, offset, c.Length);
				offset += c.Length;
			}
			return all;
		}

		private static double[] FitRBoxFromPoints(Point2f[] pts)
		{
			if (pts == null || pts.Length == 0) return null;
			var rr = Cv2.MinAreaRect(pts);
			return NormalizeRBoxLe90(
				rr.Center.X,
				rr.Center.Y,
				rr.Size.Width,
				rr.Size.Height,
				rr.Angle * Math.PI / 180.0);
		}

		private static Point2f[] RBoxToCorners(double[] rbox)
		{
			if (rbox == null || rbox.Length < 5) return null;
			var rect = new RotatedRect(
				new Point2f((float)rbox[0], (float)rbox[1]),
				new Size2f((float)rbox[2], (float)rbox[3]),
				(float)(rbox[4] * RadToDeg));
			return Cv2.BoxPoints(rect);
		}

		private sealed class MinAreaGeomTask
		{
			public long Key;
			public int Width;
			public int Height;
			public int[] Runs;
			public double Bx;
			public double By;
			public double Bw;
			public double Bh;
			public MinAreaDetGeometry Result;
		}

		private static readonly ThreadLocal<Mat> _slidingKernel2x2 = new ThreadLocal<Mat>(
			() => Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2, 2)), trackAllValues: false);

		private static Dictionary<long, MinAreaDetGeometry> PrecomputeMinAreaLocalGeometries(
			List<Tuple<int, int>> rootsInOrder,
			Dictionary<Tuple<int, int>, List<Tuple<int, int>>> rootToMembers,
			Dictionary<int, List<JObject>> windowDets)
		{
			var tasks = new List<MinAreaGeomTask>(rootsInOrder.Count);
			var seenKeys = new HashSet<long>();
			for (int ri = 0; ri < rootsInOrder.Count; ri++)
			{
				var members = rootToMembers[rootsInOrder[ri]];
				for (int mi = 0; mi < members.Count; mi++)
				{
					var uid = members[mi];
					long key = ((long)uid.Item1 << 32) | (uint)uid.Item2;
					if (!seenKeys.Add(key)) continue;
					var det = windowDets[uid.Item1][uid.Item2];
					if (det == null) continue;
					if (!TryGetLocalBboxXywh(det, out double bx, out double by, out double bwVal, out double bhVal)) continue;
					var maskRle = det["mask_rle"];
					if (maskRle == null || maskRle.Type == JTokenType.Null) continue;
					if (!MaskRleUtils.TryGetMaskRuns(maskRle, out int mw, out int mh, out int[] runs)) continue;
					tasks.Add(new MinAreaGeomTask
					{
						Key = key,
						Width = mw,
						Height = mh,
						Runs = runs,
						Bx = bx,
						By = by,
						Bw = bwVal,
						Bh = bhVal
					});
				}
			}

			if (tasks.Count == 0) return null;

			if (tasks.Count >= 16)
			{
				Parallel.For(0, tasks.Count, ti =>
				{
					var t = tasks[ti];
					using (var srcMask = MaskRleUtils.MaskRunsToMat(t.Width, t.Height, t.Runs))
					{
						t.Result = ExtractLocalMinAreaGeometryFromMat(srcMask, t.Bx, t.By, t.Bw, t.Bh, _slidingKernel2x2.Value);
					}
				});
			}
			else
			{
				var k2 = _slidingKernel2x2.Value;
				for (int ti = 0; ti < tasks.Count; ti++)
				{
					var t = tasks[ti];
					using (var srcMask = MaskRleUtils.MaskRunsToMat(t.Width, t.Height, t.Runs))
					{
						t.Result = ExtractLocalMinAreaGeometryFromMat(srcMask, t.Bx, t.By, t.Bw, t.Bh, k2);
					}
				}
			}

			var map = new Dictionary<long, MinAreaDetGeometry>(tasks.Count);
			for (int ti = 0; ti < tasks.Count; ti++)
			{
				if (tasks[ti].Result != null) map[tasks[ti].Key] = tasks[ti].Result;
			}
			return map;
		}

		private static MinAreaDetGeometry ExtractLocalMinAreaGeometry(JObject det, Mat sharedKernel2x2)
		{
			if (!TryGetLocalBboxXywh(det, out double bx, out double by, out double bwVal, out double bhVal)) return null;

			Mat srcMask = DecodeDetMaskMat(det);
			if (srcMask == null) return null;
			try
			{
				return ExtractLocalMinAreaGeometryFromMat(srcMask, bx, by, bwVal, bhVal, sharedKernel2x2);
			}
			finally
			{
				srcMask.Dispose();
			}
		}

		private static MinAreaDetGeometry ExtractLocalMinAreaGeometryFromMat(
			Mat srcMask,
			double bx,
			double by,
			double bwVal,
			double bhVal,
			Mat sharedKernel2x2)
		{
			if (srcMask == null || srcMask.Empty()) return null;

			Mat ownedKernel = null;
			try
			{
				int bw = Math.Max(1, (int)Math.Round(bwVal));
				int bh = Math.Max(1, (int)Math.Round(bhVal));

				using (var resized = new Mat())
				using (var bin = new Mat())
				{
					Mat working = srcMask;
					if (srcMask.Rows != bh || srcMask.Cols != bw)
					{
						Cv2.Resize(srcMask, resized, new Size(bw, bh), 0, 0, InterpolationFlags.Linear);
						working = resized;
					}

					Cv2.Threshold(working, bin, 153.0, 255.0, ThresholdTypes.Binary);
					int kernelSize = Math.Min(2, Math.Min(bw, bh) / 30);
					Mat kernel2x2 = sharedKernel2x2;
					if (kernelSize > 1 && kernel2x2 == null)
					{
						ownedKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2, 2));
						kernel2x2 = ownedKernel;
					}

					Point[] ptsInt = null;

					if (kernelSize > 1)
					{
						// 2x2 腐蚀对 8 连通分量满足可分配性：erode(A U B) == erode(A) U erode(B)。
						// 腐蚀后若仅剩 1 条外轮廓且面积大于 100，可跳过腐蚀前 FindContours 与连通域筛选。
						using (var eroded = new Mat())
						{
							Cv2.Erode(bin, eroded, kernel2x2, iterations: 1);
							Cv2.FindContours(eroded, out Point[][] erodedContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
							if (erodedContours != null && erodedContours.Length == 1 &&
								erodedContours[0] != null && erodedContours[0].Length > 0 &&
								Cv2.ContourArea(erodedContours[0]) > 100.0)
							{
								ptsInt = erodedContours[0];
							}
						}
					}

					if (ptsInt == null)
					{
						Cv2.FindContours(bin, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
						if (contours != null && contours.Length > 0)
						{
							Point[] largest = null;
							double bestArea = -1.0;
							double bestPerim = -1.0;
							int bestLen = -1;
							if (contours.Length == 1)
							{
								largest = contours[0];
								bestArea = largest != null && largest.Length > 0 ? Cv2.ContourArea(largest) : 0.0;
							}
							else
							{
								for (int ci = 0; ci < contours.Length; ci++)
								{
									var c = contours[ci];
									if (c == null || c.Length == 0) continue;
									double ca = Cv2.ContourArea(c);
									double cp = Cv2.ArcLength(c, true);
									if (largest == null || ca > bestArea ||
										(ca == bestArea && (cp > bestPerim || (cp == bestPerim && c.Length > bestLen))))
									{
										largest = c;
										bestArea = ca;
										bestPerim = cp;
										bestLen = c.Length;
									}
								}
							}

							if (largest != null && largest.Length > 0)
							{
								if (kernelSize > 1 && bestArea > 100.0)
								{
									Mat largestMask = bin;
									Mat drawnMask = null;
									try
									{
										if (contours.Length > 1)
										{
											drawnMask = new Mat(bh, bw, MatType.CV_8UC1, Scalar.Black);
											Cv2.DrawContours(drawnMask, new[] { largest }, -1, Scalar.White, -1);
											largestMask = drawnMask;
										}
										using (var eroded = new Mat())
										{
											Cv2.Erode(largestMask, eroded, kernel2x2, iterations: 1);
											Cv2.FindContours(eroded, out Point[][] erodedContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
											var flat = FlattenContours(erodedContours);
											if (flat != null && flat.Length > 0)
											{
												ptsInt = flat;
											}
											else
											{
												ptsInt = largest;
											}
										}
									}
									finally
									{
										if (drawnMask != null) drawnMask.Dispose();
									}
								}
								else
								{
									ptsInt = largest;
								}
							}
						}
						else
						{
							using (var fallbackBin = new Mat())
							{
								Cv2.Threshold(working, fallbackBin, 127.0, 255.0, ThresholdTypes.Binary);
								Cv2.FindContours(fallbackBin, out Point[][] fbContours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
								var flat = FlattenContours(fbContours);
								if (flat != null && flat.Length > 0)
								{
									ptsInt = flat;
								}
							}
						}
					}

					if (ptsInt == null || ptsInt.Length == 0) return null;

					Point[] hullInt = Cv2.ConvexHull(ptsInt);
					if (hullInt == null || hullInt.Length == 0) return null;
					var hullF = new Point2f[hullInt.Length];
					for (int i = 0; i < hullInt.Length; i++)
					{
						hullF[i] = new Point2f((float)(hullInt[i].X + bx), (float)(hullInt[i].Y + by));
					}
					var rbox = FitRBoxFromPoints(hullF);
					if (rbox == null) return null;
					return new MinAreaDetGeometry
					{
						Rbox = rbox,
						Hull = hullF,
					};
				}
			}
			catch
			{
				return null;
			}
			finally
			{
				if (ownedKernel != null) ownedKernel.Dispose();
			}
		}

		private static MinAreaDetGeometry ExtractGlobalMinAreaGeometry(
			JObject det,
			ModuleImage wrap,
			double[] t,
			Point2f[] fallbackPoly,
			Mat sharedKernel2x2)
		{
			if (det == null) return null;
			if (t == null && wrap != null) t = BuildTC2O(wrap.TransformState);

			var localGeom = ExtractLocalMinAreaGeometry(det, sharedKernel2x2);
			if (localGeom != null)
			{
				if (IsPureTranslationMatrix(t))
				{
					double tx = (t != null && t.Length >= 6) ? t[2] : 0.0;
					double ty = (t != null && t.Length >= 6) ? t[5] : 0.0;
					var hullG = localGeom.Hull;
					for (int i = 0; i < hullG.Length; i++)
					{
						hullG[i] = new Point2f((float)(hullG[i].X + tx), (float)(hullG[i].Y + ty));
					}
					var rboxG = new[]
					{
						localGeom.Rbox[0] + tx,
						localGeom.Rbox[1] + ty,
						localGeom.Rbox[2],
						localGeom.Rbox[3],
						localGeom.Rbox[4]
					};
					return new MinAreaDetGeometry
					{
						Rbox = rboxG,
						Hull = hullG,
					};
				}

				var transformedHull = TransformPoints(t, localGeom.Hull);
				if (transformedHull == null || transformedHull.Length == 0) return null;
				var rboxMapped = TransformLocalRBoxToGlobal(localGeom.Rbox, t) ?? FitRBoxFromPoints(transformedHull);
				if (rboxMapped == null) return null;
				return new MinAreaDetGeometry
				{
					Rbox = rboxMapped,
					Hull = transformedHull,
				};
			}

			if (IsRotatedDet(det))
			{
				var rboxG = RBoxLocalToGlobal(det, wrap, t);
				if (rboxG != null && rboxG.Length >= 5)
				{
					var rboxNorm = NormalizeRBoxLe90(rboxG[0], rboxG[1], rboxG[2], rboxG[3], rboxG[4]);
					var corners = RBoxToCorners(rboxNorm);
					if (corners != null && corners.Length > 0)
					{
						return new MinAreaDetGeometry
						{
							Rbox = rboxNorm,
							Hull = corners,
						};
					}
				}
			}

			if (fallbackPoly != null && fallbackPoly.Length > 0)
			{
				var rboxNorm = FitRBoxFromPoints(fallbackPoly);
				if (rboxNorm != null)
				{
					return new MinAreaDetGeometry
					{
						Rbox = rboxNorm,
						Hull = fallbackPoly,
					};
				}
			}
			return null;
		}

		private static JObject BuildMinAreaRectOutputDet(JObject repDet, double[] rbox, List<JToken> sliceIndexTokens)
		{
			if (repDet == null || rbox == null || rbox.Length < 5) return null;

			var d2 = CloneDetForOutput(repDet);
			d2.Remove("mask_rle");
			d2.Remove("mask_array");
			d2.Remove("mask");
			d2.Remove("mask_min_area_rect");
			d2.Remove("mask_area");
			d2["bbox"] = new JArray { rbox[0], rbox[1], rbox[2], rbox[3], rbox[4] };
			d2["with_bbox"] = true;
			d2["with_angle"] = true;
			d2["angle"] = rbox[4];
			d2["with_mask"] = false;
			d2["area"] = rbox[2] * rbox[3];

			var meta = CloneMetadataForOutput(repDet["metadata"] as JObject);
			d2["metadata"] = meta;
			meta["global_bbox"] = new JArray { rbox[0], rbox[1], rbox[2], rbox[3], rbox[4] };
			meta["is_rotated"] = true;
			meta["merge_mode"] = "min_area_rect";
			if (sliceIndexTokens != null && sliceIndexTokens.Count > 0)
			{
				var sliceArray = new JArray();
				foreach (var token in sliceIndexTokens) if (token != null) sliceArray.Add(token);
				meta["slice_index"] = sliceArray;
			}
			return d2;
		}

		private static double[] PolyMinAreaRect(Point2f[] poly)
		{
			if (poly == null || poly.Length == 0) return null;
			var rr = Cv2.MinAreaRect(poly);
			return new[]
			{
				(double)rr.Center.X,
				(double)rr.Center.Y,
				Math.Max(1.0, rr.Size.Width),
				Math.Max(1.0, rr.Size.Height),
				(double)(rr.Angle * Math.PI / 180.0)
			};
		}

		private static int SafeInt(JToken token, int defaultValue)
		{
			if (token == null || token.Type == JTokenType.Null) return defaultValue;
			try { return token.Value<int>(); } catch { return defaultValue; }
		}

		private static double SafeDouble(JToken token)
		{
			if (token == null || token.Type == JTokenType.Null) return 0.0;
			try { return Convert.ToDouble(((JValue)token).Value, CultureInfo.InvariantCulture); } catch { return 0.0; }
		}
	}
}
