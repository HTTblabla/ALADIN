using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Autodesk.Revit.DB;

namespace ALADIN
{
    /// <summary>
    /// Một trục tham chiếu (Grid) đã được phẳng hoá về mặt bằng XY:
    /// gồm 1 điểm gốc trên trục, hướng chạy và pháp tuyến.
    /// </summary>
    public class AxisRef
    {
        public const double MmPerFoot = 304.8;

        public XYZ Origin { get; }   // 1 điểm nằm trên đường trục (Z = 0)
        public XYZ Dir { get; }      // hướng chạy của trục, đã chuẩn hoá, trong mặt phẳng XY
        public XYZ Normal { get; }   // pháp tuyến trong mặt phẳng XY
        public string Name { get; }

        private AxisRef(XYZ origin, XYZ dir, string name)
        {
            Origin = origin;
            Dir = dir;
            Normal = new XYZ(-dir.Y, dir.X, 0).Normalize();
            Name = name;
        }

        /// <summary>
        /// Dựng AxisRef từ 1 Grid thẳng. Trả về null nếu grid cong (Arc) hoặc không hợp lệ.
        /// </summary>
        public static AxisRef? FromGrid(Grid grid)
        {
            if (grid == null)
                return null;

            Curve curve = grid.Curve;
            if (curve is not Line line)
                return null;

            XYZ p0 = line.GetEndPoint(0);
            XYZ d = line.Direction;

            XYZ dirFlat = new XYZ(d.X, d.Y, 0);
            if (dirFlat.GetLength() < 1e-9)
                return null; // trục thẳng đứng theo Z — không dùng trong mặt bằng

            return new AxisRef(
                new XYZ(p0.X, p0.Y, 0),
                dirFlat.Normalize(),
                grid.Name);
        }

        /// <summary>Khoảng cách có dấu (mm) từ điểm P tới đường trục (đo theo pháp tuyến).</summary>
        public double SignedDistanceMm(XYZ p)
        {
            XYZ pp = new XYZ(p.X, p.Y, 0);
            double dFeet = (pp - Origin).DotProduct(Normal);
            return dFeet * MmPerFoot;
        }

        /// <summary>
        /// Khoảng cách có dấu (feet, chưa đổi đơn vị) từ điểm P tới đường trục.
        /// Dùng khi tính vector move để tránh vòng đổi mm→feet dư thừa (mỗi lần đổi đơn vị
        /// là 1 lần làm tròn double, nên càng ít vòng đổi thì residual càng nhỏ).
        /// </summary>
        public double SignedDistanceFeet(XYZ p)
        {
            XYZ pp = new XYZ(p.X, p.Y, 0);
            return (pp - Origin).DotProduct(Normal);
        }

        /// <summary>Hướng eDir có song song với trục này không (trong ngưỡng góc).</summary>
        public bool IsParallel(XYZ eDir, double cosTol)
        {
            return Math.Abs(eDir.DotProduct(Dir)) >= cosTol;
        }
    }

    /// <summary>Một dòng kết quả: 1 cấu kiện bị lệch trục.</summary>
    public class AlignmentRow : INotifyPropertyChanged
    {
        private bool _fix = true;

        public bool Fix
        {
            get => _fix;
            set
            {
                if (_fix == value)
                    return;
                _fix = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Fix)));
            }
        }

        public ElementId Id { get; set; } = ElementId.InvalidElementId;
        public string IdText { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string AxisLabel { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        public double DeltaMm { get; set; }          // độ lớn dịch chuyển (mm)

        // Vector tịnh tiến (feet) để nắn cấu kiện về vị trí chuẩn.
        public XYZ MoveVecFeet { get; set; } = XYZ.Zero;

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>Thuật toán quét & nắn vị trí cấu kiện theo trục tham chiếu.</summary>
    public static class AxisAlignmentChecker
    {
        private const double MmPerFoot = 304.8;

        // Ngưỡng góc coi là song song trục (~1 độ).
        private const double CosParallelTol = 0.9998477;

        /// <summary>
        /// Làm tròn giá trị (mm):
        /// - Nếu step > 0: làm tròn về BỘI SỐ gần nhất của step (vd 10.614, step 0.5 → 10.5).
        /// - Nếu step = 0: làm tròn tới N chữ số thập phân.
        /// </summary>
        public static double RoundValue(double v, int decimals, double step)
        {

            if (step > 1e-9)
                return Math.Round(v / step, MidpointRounding.AwayFromZero) * step;

            return Math.Round(v, decimals, MidpointRounding.AwayFromZero);
        }

        private static string Fmt(double v, int decimals)
        {
            return v.ToString("F" + decimals);
        }

        /// <summary>
        /// Quét các cấu kiện trong view theo các category, trả về danh sách cấu kiện lệch.
        /// </summary>
        public static List<AlignmentRow> Scan(
            Document doc,
            View view,
            IList<BuiltInCategory> categories,
            AxisRef axisX,
            AxisRef axisY,
            int decimals,
            double step)
        {
            List<AlignmentRow> rows = new List<AlignmentRow>();

            if (categories == null || categories.Count == 0)
                return rows;

            decimals = Math.Max(0, Math.Min(15, decimals));

            ElementMulticategoryFilter catFilter =
                new ElementMulticategoryFilter(categories);

            IList<Element> elements =
                new FilteredElementCollector(doc, view.Id)
                    .WherePasses(catFilter)
                    .WhereElementIsNotElementType()
                    .ToElements();

            foreach (Element elem in elements)
            {
                AlignmentRow? row = Evaluate(elem, axisX, axisY, decimals, step);
                if (row != null)
                    rows.Add(row);
            }

            return rows.OrderByDescending(r => r.DeltaMm).ToList();
        }

        private static AlignmentRow? Evaluate(
            Element elem,
            AxisRef axisX,
            AxisRef axisY,
            int decimals,
            double step)
        {
            Location loc = elem.Location;
            string catName = elem.Category != null ? elem.Category.Name : "?";

            if (loc is LocationCurve lc)
                return EvaluateCurve(elem, lc, axisX, axisY, decimals, step, catName);

            if (loc is LocationPoint lp)
                return EvaluatePoint(elem, lp, axisX, axisY, decimals, step, catName);

            return null;
        }

        /// <summary>
        /// Epsilon (mm) dưới mức này coi là nhiễu số thực (double residual từ đổi đơn vị
        /// feet↔mm), không phải sai lệch thật — bỏ qua để tránh báo lệch vặt / lặp vô hạn.
        /// </summary>
        private static double CleanEps(int decimals, double step)
        {
            return step > 1e-9
                ? step / 1000.0
                : Math.Pow(10, -decimals) / 1000.0;
        }

        private static AlignmentRow? EvaluateCurve(
            Element elem,
            LocationCurve lc,
            AxisRef axisX,
            AxisRef axisY,
            int decimals,
            double step,
            string catName)
        {
            Curve curve = lc.Curve;
            if (curve is not Line)
                return null; // chỉ xử lý cấu kiện thẳng

            XYZ p0 = curve.GetEndPoint(0);
            XYZ p1 = curve.GetEndPoint(1);
            XYZ mid = (p0 + p1) * 0.5;

            XYZ eDirFlat = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0);
            if (eDirFlat.GetLength() < 1e-9)
                return null;
            eDirFlat = eDirFlat.Normalize();

            AxisRef? axis = null;
            if (axisX.IsParallel(eDirFlat, CosParallelTol))
                axis = axisX;
            else if (axisY.IsParallel(eDirFlat, CosParallelTol))
                axis = axisY;

            if (axis == null)
                return null; // cấu kiện xiên — bỏ qua

            double curFeetExact = axis.SignedDistanceFeet(mid);
            double curMm = curFeetExact * MmPerFoot;
            double tgtMm = RoundValue(curMm, decimals, step);
            double deltaMm = tgtMm - curMm;

            double cleanEps = CleanEps(decimals, step);
            if (Math.Abs(deltaMm) <= cleanEps)
                return null;

            // Trừ thẳng trong feet (1 lần đổi đơn vị duy nhất cho target), thay vì
            // đổi riêng deltaMm sang feet — bớt 1 vòng làm tròn, residual thấp nhất có thể.
            double tgtFeetExact = tgtMm / MmPerFoot;
            double deltaFeet = tgtFeetExact - curFeetExact;
            XYZ moveVec = axis.Normal * deltaFeet;

            return new AlignmentRow
            {
                Id = elem.Id,
                IdText = elem.Id.ToString(),
                Category = catName,
                AxisLabel = axis.Name,
                Detail = $"{curMm.ToString($"F{decimals}")} → {Fmt(tgtMm, decimals)} mm",
                DeltaMm = Math.Abs(deltaMm),
                MoveVecFeet = moveVec
            };
        }

        private static AlignmentRow? EvaluatePoint(
            Element elem,
            LocationPoint lp,
            AxisRef axisX,
            AxisRef axisY,
            int decimals,
            double step,
            string catName)
        {
            XYZ p = lp.Point;

            double curXFeetExact = axisX.SignedDistanceFeet(p);
            double curX = curXFeetExact * MmPerFoot;
            double tgtX = RoundValue(curX, decimals, step);
            double deltaX = tgtX - curX;

            double curYFeetExact = axisY.SignedDistanceFeet(p);
            double curY = curYFeetExact * MmPerFoot;
            double tgtY = RoundValue(curY, decimals, step);
            double deltaY = tgtY - curY;

            double cleanEps = CleanEps(decimals, step);

            bool offX = Math.Abs(deltaX) > cleanEps;
            bool offY = Math.Abs(deltaY) > cleanEps;

            if (!offX && !offY)
                return null;

            double tgtXFeetExact = tgtX / MmPerFoot;
            double tgtYFeetExact = tgtY / MmPerFoot;
            XYZ moveVec =
                axisX.Normal * (tgtXFeetExact - curXFeetExact) +
                axisY.Normal * (tgtYFeetExact - curYFeetExact);

            List<string> parts = new List<string>();
            if (offX)
                parts.Add($"{axisX.Name}: {curX.ToString($"F{decimals}")}→{Fmt(tgtX, decimals)}");
            if (offY)
                parts.Add($"{axisY.Name}: {curY.ToString($"F{decimals}")}→{Fmt(tgtY, decimals)}");

            return new AlignmentRow
            {
                Id = elem.Id,
                IdText = elem.Id.ToString(),
                Category = catName,
                AxisLabel = (offX ? axisX.Name : "") + (offX && offY ? " + " : "") + (offY ? axisY.Name : ""),
                Detail = string.Join(" | ", parts) + " mm",
                DeltaMm = moveVec.GetLength() * MmPerFoot,
                MoveVecFeet = moveVec
            };
        }

        /// <summary>Nắn các cấu kiện được chọn về vị trí chuẩn (trong 1 Transaction).</summary>
        public static int Fix(Document doc, IEnumerable<AlignmentRow> rows)
        {
            int fixedCount = 0;

            using (Transaction t = new Transaction(doc, "ALADIN - Fix axis alignment"))
            {
                t.Start();

                foreach (AlignmentRow row in rows)
                {
                    if (row.MoveVecFeet.GetLength() < 1e-12)
                        continue;

                    try
                    {
                        ElementTransformUtils.MoveElement(doc, row.Id, row.MoveVecFeet);
                        fixedCount++;
                    }
                    catch
                    {
                        // Cấu kiện bị khoá / lỗi join — bỏ qua, tiếp tục.
                    }
                }

                t.Commit();
            }

            return fixedCount;
        }
    }
}