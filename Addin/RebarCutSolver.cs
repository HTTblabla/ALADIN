using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ALADIN
{
    public class RebarCutSolver
    {
        private const double Tolerance = 1e-6;

        /// <summary>
        /// Tính danh sách vùng cho phép cắt/nối dựa trên loại thép và danh sách nhịp
        /// </summary>
        public List<AllowedZone> ComputeAllowedZones(RebarCutInput input)
        {
            var zones = new List<AllowedZone>();
            double cursor = 0;

            foreach (double span in input.SpanLengths)
            {
                double quarter = span / 4.0;

                if (input.Position == RebarPosition.Top)
                {
                    // Thép trên: 1/4 đầu và 1/4 cuối mỗi nhịp
                    zones.Add(new AllowedZone { Start = cursor, End = cursor + quarter });
                    zones.Add(new AllowedZone { Start = cursor + 3 * quarter, End = cursor + span });
                }
                else
                {
                    // Thép dưới: 1/2 giữa nhịp
                    zones.Add(new AllowedZone { Start = cursor + quarter, End = cursor + 3 * quarter });
                }

                cursor += span;
            }

            // Merge các zone liền kề (gối dầm: 1/4 cuối nhịp i tiếp giáp 1/4 đầu nhịp i+1)
            return MergeZones(zones);
        }

        private List<AllowedZone> MergeZones(List<AllowedZone> zones)
        {
            if (zones.Count == 0) return zones;

            var sorted = zones.OrderBy(z => z.Start).ToList();
            var merged = new List<AllowedZone>();
            var current = sorted[0];

            for (int i = 1; i < sorted.Count; i++)
            {
                if (sorted[i].Start <= current.End + Tolerance)
                    current = new AllowedZone { Start = current.Start, End = Math.Max(current.End, sorted[i].End) };
                else
                {
                    merged.Add(current);
                    current = sorted[i];
                }
            }
            merged.Add(current);
            return merged;
        }

        /// <summary>
        /// Tìm zone chứa điểm x
        /// </summary>
        private AllowedZone FindZoneContaining(List<AllowedZone> zones, double x)
        {
            return zones.FirstOrDefault(z => z.Contains(x));
        }

        /// <summary>
        /// Tìm zone chứa toàn bộ đoạn [a, b]
        /// </summary>
        private AllowedZone FindZoneContainingSegment(List<AllowedZone> zones, double a, double b)
        {
            return zones.FirstOrDefault(z => z.ContainsSegment(a, b));
        }

        /// <summary>
        /// Tìm zone tiếp theo có thể chứa đoạn lap sau vị trí x
        /// </summary>
        private AllowedZone FindNextZoneForLap(List<AllowedZone> zones, double idealCenter, double lapLength)
        {
            // Tìm zone có thể chứa đoạn lap, ưu tiên zone gần idealCenter nhất
            double halfLap = lapLength / 2.0;

            // Thử đặt đoạn lap căn giữa vào idealCenter
            foreach (AllowedZone zone in zones.OrderBy(z => Math.Abs((z.Start + z.End) / 2.0 - idealCenter)))
            {
                // Kiểm tra đoạn lap có vừa vào zone này không
                if (zone.Length >= lapLength - Tolerance)
                    return zone;
            }
            return null;
        }

        /// <summary>
        /// Tính điểm cắt tối ưu trong zone cho đoạn lap,
        /// cố gắng căn sao cho điểm nối (cuối cây trước) ≈ idealCut
        /// </summary>
        private double ComputeCutPointInZone(AllowedZone zone, double idealCut, double lapLength)
        {
            // Điểm cắt = cuối cây trước = đầu đoạn lap
            // Đoạn lap = [cutPoint - lapLength, cutPoint] phải nằm trong zone
            // => cutPoint >= zone.Start + lapLength
            // => cutPoint <= zone.End

            double minCut = zone.Start + lapLength;
            double maxCut = zone.End;

            if (minCut > maxCut + Tolerance)
                return double.NaN; // Zone quá nhỏ

            // Clamp idealCut vào [minCut, maxCut]
            return Math.Max(minCut, Math.Min(maxCut, idealCut));
        }

        /// <summary>
        /// Thuật toán chính: tìm danh sách điểm cắt tối ưu
        /// </summary>
        public RebarCutResult Solve(RebarCutInput input)
        {
            var result = new RebarCutResult();
            var sb = new StringBuilder();

            List<AllowedZone> zones = ComputeAllowedZones(input);
            sb.AppendLine($"Allowed zones ({zones.Count}):");
            foreach (var z in zones) sb.AppendLine($"  {z}");

            double total = input.TotalLength;
            double maxBar = input.MaxBarLength;
            double lap = input.LapLength;
            double hook = input.HookLength;

            // Chiều dài hiệu dụng cây đầu và cuối (có hook 2 đầu → trừ 2 hook)
            // Cây đầu: hook ở đầu trái → chiều dài thực = barLen - hook
            // Cây cuối: hook ở đầu phải → chiều dài thực = barLen - hook
            // Cây giữa: không hook → chiều dài thực = maxBar

            // Thử các vị trí đặt đoạn lap đầu tiên
            // Điểm cắt đầu tiên x1: cuối cây 1, đầu đoạn lap → cây 2 bắt đầu tại x1 - lap
            // Cây 1 dài = x1 (từ 0 đến x1, bao gồm hook trái)
            // => x1 <= maxBar (cây 1 không vượt max)
            // => đoạn [x1 - lap, x1] phải nằm trong allowed zone

            var solutions = new List<(List<double> cuts, int fullBars)>();

            // Quét tất cả zone để thử đặt điểm cắt đầu tiên
            foreach (AllowedZone zone in zones)
            {
                if (zone.Length < lap - Tolerance) continue;

                // Thử điểm cắt x1: idealCut = đặt gần maxBar nhất có thể
                double idealX1 = maxBar; // cây đầu dài tối đa
                double x1 = ComputeCutPointInZone(zone, idealX1, lap);

                if (double.IsNaN(x1)) continue;
                if (x1 > maxBar + Tolerance) continue; // cây đầu quá dài
                if (x1 - lap < -Tolerance) continue;   // đoạn lap ra ngoài đầu thanh

                // Từ x1, đặt các cây giữa
                List<double> cuts = new List<double> { x1 };
                double pos = x1; // vị trí bắt đầu cây hiện tại (sau khi trừ lap)
                bool valid = true;
                int fullBars = 0;

                while (true)
                {
                    // Cây tiếp theo bắt đầu tại pos - lap (overlap với cây trước)
                    double barStart = pos - lap;
                    double idealEnd = barStart + maxBar; // cuối cây nếu dài tối đa

                    if (idealEnd >= total - Tolerance)
                    {
                        // Cây này là cây cuối
                        // Kiểm tra điểm bắt đầu cây cuối (= pos - lap) hợp lệ chưa
                        // Cây cuối kết thúc tại total
                        break;
                    }

                    // Tìm zone cho điểm cắt tiếp theo
                    // Đoạn lap = [nextCut - lap, nextCut] phải nằm trong zone
                    AllowedZone nextZone = null;
                    double nextCut = double.NaN;

                    // Tìm zone chứa idealEnd (ưu tiên zone gần idealEnd)
                    foreach (AllowedZone z in zones.OrderBy(z => Math.Abs((z.Start + z.End) / 2.0 - idealEnd)))
                    {
                        if (z.Length < lap - Tolerance) continue;
                        double cut = ComputeCutPointInZone(z, idealEnd, lap);
                        if (double.IsNaN(cut)) continue;

                        // Kiểm tra cây này không dài hơn maxBar
                        double barLen = cut - (pos - lap);
                        if (barLen > maxBar + Tolerance) continue;
                        if (barLen < lap + Tolerance) continue; // cây quá ngắn

                        // Kiểm tra cây cuối sau điểm cắt này có hợp lệ không
                        double remaining = total - (cut - lap);
                        if (remaining > maxBar + Tolerance) 
                        {
                            // Vẫn còn cây giữa tiếp theo, zone này ổn
                            nextZone = z;
                            nextCut = cut;
                            fullBars++;
                            break;
                        }
                        else
                        {
                            // Đây sẽ là điểm cắt cuối cùng
                            // Kiểm tra cây cuối có hợp lệ không
                            double lastBarStart = cut - lap;
                            double lastBarLen = total - lastBarStart;
                            if (lastBarLen <= maxBar + Tolerance)
                            {
                                nextZone = z;
                                nextCut = cut;
                                fullBars++;
                                break;
                            }
                        }
                    }

                    if (nextZone == null)
                    {
                        valid = false;
                        break;
                    }

                    cuts.Add(nextCut);
                    pos = nextCut;
                }

                if (!valid) continue;

                // Kiểm tra cây cuối: bắt đầu tại pos - lap, kết thúc tại total
                double finalBarStart = pos - lap;
                double finalBarLen = total - finalBarStart;

                if (finalBarLen > maxBar + Tolerance)
                {
                    sb.AppendLine($"x1={x1:F3}: cây cuối quá dài ({finalBarLen:F3}m)");
                    continue;
                }

                // Kiểm tra điểm kết thúc cây cuối cùng (= total) - không cần nằm trong zone
                // nhưng điểm bắt đầu đoạn lap cuối (= pos - lap) phải trong zone
                AllowedZone lastLapZone = FindZoneContainingSegment(zones, finalBarStart, pos);
                if (lastLapZone == null)
                {
                    sb.AppendLine($"x1={x1:F3}: đoạn lap cuối không nằm trong zone");
                    continue;
                }

                solutions.Add((cuts, fullBars));
                sb.AppendLine($"Phương án: x1={x1:F3}, cuts={cuts.Count}, fullBars={fullBars}");
            }

            if (solutions.Count == 0)
            {
                result.IsValid = false;
                result.DebugInfo = sb.ToString() + "\nKhông tìm được phương án hợp lệ.";
                return result;
            }

            // Chọn phương án có nhiều cây nguyên nhất
            var best = solutions.OrderByDescending(s => s.fullBars).First();
            result.IsValid = true;
            result.CutPoints = best.cuts;
            result.FullBarCount = best.fullBars;

            // Tính chiều dài từng đoạn
            var allPoints = new List<double> { 0 };
            allPoints.AddRange(best.cuts);
            allPoints.Add(total);

            for (int i = 0; i < allPoints.Count - 1; i++)
            {
                double segStart = i == 0 ? 0 : allPoints[i] - lap;
                double segEnd = allPoints[i + 1];
                result.SegmentLengths.Add(segEnd - segStart);
            }

            sb.AppendLine($"\n=== Phương án tốt nhất ===");
            sb.AppendLine($"Số điểm cắt: {result.CutPoints.Count}");
            sb.AppendLine($"Số cây nguyên: {result.FullBarCount}");
            sb.AppendLine($"Điểm cắt: {string.Join(", ", result.CutPoints.Select(c => $"{c:F3}"))}");
            sb.AppendLine($"Chiều dài đoạn: {string.Join(", ", result.SegmentLengths.Select(l => $"{l:F3}"))}");

            result.DebugInfo = sb.ToString();
            return result;
        }
    }
}
