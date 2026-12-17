using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using System.Runtime.InteropServices;

namespace DlcvModules
{
	public static class MaskRleUtils
	{
		private static readonly ConditionalWeakTable<JObject, int[]> _runsCache = new ConditionalWeakTable<JObject, int[]>();

		/// <summary>
		/// 将单通道掩膜 Mat 按行优先展开为数字 RLE：首段永远为 0，随后每段在 0/1 间切换。
		/// 仅存储 width, height, runs（像素值非零视为 1）。
		/// </summary>
		public static unsafe JObject MatToMaskInfo(Mat mask)
		{
			int width = 0;
			int height = 0;
			int[] runsArray = null;

			if (mask != null && !mask.Empty())
			{
				height = Math.Max(0, mask.Rows);
				width = Math.Max(0, mask.Cols);
				if (width > 0 && height > 0)
				{
					Mat single = null;
					try
					{
						if (mask.Channels() == 1 && mask.Type() == MatType.CV_8UC1)
						{
							single = mask;
						}
						else if (mask.Channels() == 1)
						{
							single = new Mat();
							mask.ConvertTo(single, MatType.CV_8UC1);
						}
						else
						{
							single = new Mat();
							if (mask.Channels() == 3)
								Cv2.CvtColor(mask, single, ColorConversionCodes.BGR2GRAY);
							else if (mask.Channels() == 4)
								Cv2.CvtColor(mask, single, ColorConversionCodes.BGRA2GRAY);
							else
								Cv2.ExtractChannel(mask, single, 0);
							if (single.Type() != MatType.CV_8UC1)
							{
								var u8 = new Mat();
								single.ConvertTo(u8, MatType.CV_8UC1);
								single.Dispose();
								single = u8;
							}
						}

						long step = single.Step();
						byte* basePtr = (byte*)single.Data;
						bool hasGtOne = false;
						for (int r = 0; r < height && !hasGtOne; r++)
						{
							byte* row = basePtr + (long)r * step;
							for (int c = 0; c < width; c++)
							{
								if (row[c] > 1)
								{
									hasGtOne = true;
									break;
								}
							}
						}

						byte thresholdExclusive = hasGtOne ? (byte)127 : (byte)0;
						var runs = new List<int>(64);
						int currentValue = 0; // 首段固定为 0
						int count = 0;
						for (int r = 0; r < height; r++)
						{
							byte* row = basePtr + (long)r * step;
							for (int c = 0; c < width; c++)
							{
								int bit = row[c] > thresholdExclusive ? 1 : 0;
								if (bit == currentValue)
								{
									count++;
								}
								else
								{
									runs.Add(count);
									currentValue = bit;
									count = 1;
								}
							}
						}
						runs.Add(count);
						runsArray = runs.ToArray();
					}
					finally
					{
						if (!ReferenceEquals(single, mask)) single?.Dispose();
					}
				}
			}

			var runsJArray = new JArray();
			if (runsArray != null && runsArray.Length > 0)
			{
				for (int i = 0; i < runsArray.Length; i++)
				{
					runsJArray.Add(runsArray[i]);
				}
			}

			var obj = new JObject
			{
				["width"] = width,
				["height"] = height,
				["runs"] = runsJArray
			};
			if (runsArray != null)
			{
				_runsCache.Add(obj, runsArray);
			}
			return obj;
		}

		internal static bool TryGetMaskRuns(JToken maskInfo, out int width, out int height, out int[] runs)
		{
			width = 0;
			height = 0;
			runs = null;
			var obj = maskInfo as JObject;
			if (obj == null) return false;

			var wTok = obj["width"];
			var hTok = obj["height"];
			if (wTok == null || hTok == null) return false;
			try
			{
				width = wTok.Value<int>();
				height = hTok.Value<int>();
			}
			catch
			{
				return false;
			}
			if (width <= 0 || height <= 0) return false;

			if (_runsCache.TryGetValue(obj, out runs) && runs != null)
			{
				return true;
			}

			var runsArr = obj["runs"] as JArray;
			if (runsArr == null) return false;
			var parsedRuns = new int[runsArr.Count];
			for (int i = 0; i < runsArr.Count; i++)
			{
				var tok = runsArr[i];
				if (tok is JValue jv && jv.Value is long lv)
				{
					parsedRuns[i] = (int)lv;
				}
				else if (tok is JValue jv2 && jv2.Value is int iv)
				{
					parsedRuns[i] = iv;
				}
				else
				{
					try { parsedRuns[i] = tok.Value<int>(); } catch { parsedRuns[i] = 0; }
				}
			}
			runs = _runsCache.GetValue(obj, _ => parsedRuns);
			return true;
		}

		internal static Mat MaskRunsToMat(int width, int height, int[] runs)
		{
			if (width <= 0 || height <= 0 || runs == null) return new Mat();
			var dst = new Mat(height, width, MatType.CV_8UC1, Scalar.Black);
			int total = width * height;
			IntPtr basePtr = dst.Data;
			int idx = 0;
			int value = 0; // 首段为 0
			for (int i = 0; i < runs.Length && idx < total; i++)
			{
				int count = runs[i];
				if (count <= 0)
				{
					value ^= 1;
					continue;
				}
				int writeCount = count <= (total - idx) ? count : (total - idx);
				if (value == 1 && writeCount > 0)
				{
					memset(IntPtr.Add(basePtr, idx), 0xFF, (UIntPtr)writeCount);
				}
				idx += writeCount;
				value ^= 1;
			}
			return dst;
		}

		/// <summary>
		/// 从数字 RLE 信息还原单通道掩膜（CV_8UC1），1 段写入 255，0 段写入 0。
		/// 期望字段：width(int), height(int), runs(int[])；首段为 0。
		/// </summary>
		public static Mat MaskInfoToMat(JToken maskInfo)
		{
			if (!TryGetMaskRuns(maskInfo, out int width, out int height, out int[] runs))
			{
				return new Mat();
			}
			return MaskRunsToMat(width, height, runs);
		}

		/// <summary>
		/// 从 RLE mask 直接提取最小外接旋转框。
		/// 相比逐像素 FindNonZero，使用轮廓点可显著减少参与 MinAreaRect 的点数。
		/// </summary>
		public static bool TryComputeMinAreaRectFromMaskInfo(JToken maskInfo, out RotatedRect rotatedRect)
		{
			rotatedRect = default(RotatedRect);
			using (var maskMat = MaskInfoToMat(maskInfo))
			{
				return TryComputeMinAreaRect(maskMat, out rotatedRect);
			}
		}

		/// <summary>
		/// 从二值 mask 提取最小外接旋转框。
		/// 使用所有外轮廓点，保证与“全部非零像素”的几何结果一致。
		/// </summary>
		public static bool TryComputeMinAreaRect(Mat maskMat, out RotatedRect rotatedRect)
		{
			rotatedRect = default(RotatedRect);
			if (maskMat == null || maskMat.Empty()) return false;

			Point[][] contours;
			HierarchyIndex[] hierarchy;
			Cv2.FindContours(maskMat, out contours, out hierarchy, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
			if (contours == null || contours.Length == 0) return false;

			int totalPoints = 0;
			int firstNonEmptyIndex = -1;
			int nonEmptyContourCount = 0;
			for (int i = 0; i < contours.Length; i++)
			{
				var contour = contours[i];
				if (contour == null || contour.Length == 0) continue;
				if (firstNonEmptyIndex < 0) firstNonEmptyIndex = i;
				totalPoints += contour.Length;
				nonEmptyContourCount += 1;
			}

			if (totalPoints <= 0 || firstNonEmptyIndex < 0) return false;

			if (nonEmptyContourCount == 1)
			{
				rotatedRect = Cv2.MinAreaRect(contours[firstNonEmptyIndex]);
				return true;
			}

			var allPoints = new Point[totalPoints];
			int offset = 0;
			for (int i = 0; i < contours.Length; i++)
			{
				var contour = contours[i];
				if (contour == null || contour.Length == 0) continue;
				Array.Copy(contour, 0, allPoints, offset, contour.Length);
				offset += contour.Length;
			}

			rotatedRect = Cv2.MinAreaRect(allPoints);
			return true;
		}

		[DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr memset(IntPtr dest, int c, UIntPtr count);

		/// <summary>
		/// 计算 RLE Mask 的非零面积（累加 runs 中奇数索引的长度）
		/// </summary>
		public static double CalculateMaskArea(JToken maskInfo)
		{
			if (maskInfo == null) return 0.0;
			try
			{
				var obj = maskInfo as JObject;
				if (obj == null) return 0.0;
				var runs = obj["runs"] as JArray;
				if (runs == null) return 0.0;

				long area = 0;
				// runs: [0-len, 1-len, 0-len, 1-len, ...]
				for (int i = 1; i < runs.Count; i += 2)
				{
					area += runs[i].Value<long>();
				}
				return (double)area;
			}
			catch
			{
				return 0.0;
			}
		}
	}
}
