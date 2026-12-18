using System;
using System.Collections.Generic;
using System.Linq;

namespace DlcvModules
{
    internal static class TemplateAssignment
    {
        internal static string Normalize(string text, IReadOnlyList<KeyValuePair<string, string>> charMappings = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string s = text.Replace("\t", "").Replace("\r", "").Replace("\n", "");
            // 去空白
            s = s.Replace(" ", "");
            // 按顺序执行自定义字符映射（大小写不敏感纯字面替换）
            if (charMappings != null && charMappings.Count > 0)
            {
                for (int i = 0; i < charMappings.Count; i++)
                {
                    s = ReplaceOrdinalIgnoreCase(s, charMappings[i].Key, charMappings[i].Value);
                }
            }
            // PrintMatch 对易混字符与符号的归一
            s = s.ToUpperInvariant()
                .Replace('L', 'I')
                .Replace('O', '0')
                .Replace('1', 'I')
                .Replace('S', '5')
                .Replace('Z', '2')
                .Replace('G', '6')
                .Replace('B', '8')
                .Replace("°C", "℃")
                .Replace("°", "")
                .Replace('。', '.')
                .Replace('！', '!')
                .Replace('，', ',')
                .Replace('(', '（')
                .Replace(')', '）')
                .Replace(':', '：')
                .Replace('[', '【')
                .Replace(']', '】')
                .Replace('“', '"')
                .Replace('”', '"')
                .Replace('\'', '"')
                .Replace("—", "-")
                .Replace("--", "-");
            return s;
        }

        private static string ReplaceOrdinalIgnoreCase(string input, string oldValue, string newValue)
        {
            if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(oldValue)) return input ?? string.Empty;
            int index = input.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return input;
            var sb = new System.Text.StringBuilder(input.Length);
            int previous = 0;
            string replacement = newValue ?? string.Empty;
            while (index >= 0)
            {
                sb.Append(input, previous, index - previous);
                sb.Append(replacement);
                previous = index + oldValue.Length;
                index = input.IndexOf(oldValue, previous, StringComparison.OrdinalIgnoreCase);
            }
            sb.Append(input, previous, input.Length - previous);
            return sb.ToString();
        }

        internal sealed class Box
        {
            internal int Index;
            internal string Key, Text;
            internal double X, Y, Width, Height, Confidence;
            internal DateTime Time;

            internal double Distance(Box b)
            {
                double dx = (X + Width / 2) - (b.X + b.Width / 2);
                double dy = (Y + Height / 2) - (b.Y + b.Height / 2);
                return Math.Sqrt(dx * dx + dy * dy);
            }

            internal double OverlapCost(Box b)
            {
                double w = Math.Min(X + Width, b.X + b.Width) - Math.Max(X, b.X);
                double h = Math.Min(Y + Height, b.Y + b.Height) - Math.Max(Y, b.Y);
                if (w <= 0 || h <= 0) return -1;
                return 1 - w * h / (Width * Height + b.Width * b.Height - w * h);
            }
        }

        internal sealed class Pair
        {
            internal Box Template, Detection;
        }

        internal sealed class Result
        {
            internal readonly List<Pair> Correct = new List<Pair>();
            internal readonly List<Pair> Deviations = new List<Pair>();
            internal readonly List<Pair> Misjudgments = new List<Pair>();
            internal readonly List<Box> Missing = new List<Box>();
            internal readonly List<Box> Extra = new List<Box>();
        }

        internal static double Radius(double x, double y)
        {
            if (!(x >= 0 && y >= 0) || double.IsInfinity(x) || double.IsInfinity(y))
                throw new ArgumentOutOfRangeException("position_tolerance", "Position tolerances must be finite and non-negative.");
            return Math.Sqrt(x * x + y * y);
        }

        // Input indices are only used to write back results, never to rank edges.
        private static IEnumerable<Box> Ordered(IEnumerable<Box> boxes)
        {
            return boxes.OrderBy(b => b.X).ThenBy(b => b.Y).ThenBy(b => b.Width).ThenBy(b => b.Height)
                .ThenBy(b => b.Text, StringComparer.Ordinal).ThenBy(b => b.Confidence).ThenBy(b => b.Time);
        }

        internal static Result Match(IEnumerable<Box> templates, IEnumerable<Box> detections,
            double radius, bool checkPosition)
        {
            var result = new Result();
            var left = Ordered(templates).ToLookup(b => b.Key, StringComparer.OrdinalIgnoreCase);
            var right = Ordered(detections).ToLookup(b => b.Key, StringComparer.OrdinalIgnoreCase);
            var keys = left.Select(g => g.Key).Union(right.Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
            foreach (var key in keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                var t = left[key].ToList();
                var d = right[key].ToList();
                if (checkPosition)
                {
                    Assign(t, d, result.Correct, (a, b) =>
                    {
                        double distance = a.Distance(b);
                        return distance <= radius ? distance : -1;
                    });
                    Assign(t, d, result.Deviations, (a, b) => a.OverlapCost(b));
                }
                else
                {
                    int count = Math.Min(t.Count, d.Count);
                    for (int i = 0; i < count; i++)
                        result.Correct.Add(new Pair { Template = t[i], Detection = d[i] });
                    t.RemoveRange(0, count);
                    d.RemoveRange(0, count);
                }
                result.Missing.AddRange(t);
                result.Extra.AddRange(d);
            }
            var orderedMissing = Ordered(result.Missing).ToList();
            result.Missing.Clear();
            result.Missing.AddRange(orderedMissing);
            var orderedExtra = Ordered(result.Extra).ToList();
            result.Extra.Clear();
            result.Extra.AddRange(orderedExtra);
            // No same-key overlap can remain after maximum-cardinality deviation matching.
            if (checkPosition)
                Assign(result.Missing, result.Extra, result.Misjudgments, (a, b) => a.OverlapCost(b));
            return result;
        }

        // Lexicographic cost: no distance or IoU improvement can pay for a lost pair.
        private struct Cost
        {
            internal int Unmatched;
            internal double Error;
            internal bool Less(Cost b) => Unmatched != b.Unmatched ? Unmatched < b.Unmatched : Error < b.Error;
            public static Cost operator +(Cost a, Cost b) =>
                new Cost { Unmatched = a.Unmatched + b.Unmatched, Error = a.Error + b.Error };
            public static Cost operator -(Cost a, Cost b) =>
                new Cost { Unmatched = a.Unmatched - b.Unmatched, Error = a.Error - b.Error };
        }

        // Rectangular Hungarian algorithm. Each row may use a dummy column.
        // Skip forbidden edges, keeping slack from earlier rows of the same tree.
        private static void Assign(List<Box> templates, List<Box> detections, List<Pair> pairs,
            Func<Box, Box, double> cost)
        {
            if (templates.Count == 0 || detections.Count == 0) return;
            bool transpose = templates.Count > detections.Count;
            var rows = transpose ? detections : templates;
            var cols = transpose ? templates : detections;
            int n = rows.Count, m = cols.Count + n;
            var u = new Cost[n + 1];
            var v = new Cost[m + 1];
            var owner = new int[m + 1];
            var previous = new int[m + 1];
            var infinity = new Cost { Unmatched = int.MaxValue };
            for (int i = 1; i <= n; i++)
            {
                owner[0] = i;
                int j = 0;
                var slack = Enumerable.Repeat(infinity, m + 1).ToArray();
                var used = new bool[m + 1];
                do
                {
                    used[j] = true;
                    int row = owner[j], next = 0;
                    var delta = infinity;
                    for (int k = 1; k <= m; k++)
                    {
                        if (used[k]) continue;
                        bool dummy = k > cols.Count;
                        double error = dummy ? 0 : cost(rows[row - 1], cols[k - 1]);
                        if (error >= 0)
                        {
                            var reduced = new Cost { Unmatched = dummy ? 1 : 0, Error = error } - u[row] - v[k];
                            if (reduced.Less(slack[k])) { slack[k] = reduced; previous[k] = j; }
                        }
                        if (slack[k].Less(delta)) { delta = slack[k]; next = k; }
                    }
                    for (int k = 0; k <= m; k++)
                    {
                        if (used[k]) { u[owner[k]] += delta; v[k] -= delta; }
                        else if (slack[k].Unmatched != int.MaxValue) slack[k] -= delta;
                    }
                    j = next;
                } while (owner[j] != 0);
                do
                {
                    owner[j] = owner[previous[j]];
                    j = previous[j];
                } while (j != 0);
            }

            var matched = new HashSet<Box>();
            for (int k = 1; k <= cols.Count; k++)
            {
                if (owner[k] == 0) continue;
                var a = rows[owner[k] - 1];
                var b = cols[k - 1];
                pairs.Add(new Pair { Template = transpose ? b : a, Detection = transpose ? a : b });
                matched.Add(a);
                matched.Add(b);
            }
            templates.RemoveAll(matched.Contains);
            detections.RemoveAll(matched.Contains);
        }
    }
}
