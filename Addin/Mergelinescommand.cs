using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class MergeLinesCommand : IExternalCommand
    {
        // Tolerance 1mm
        private const double TOL = 1.0 / 304.8;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;

            // 1. Chọn các line
            IList<Reference> picked;
            try
            {
                picked = uidoc.Selection.PickObjects(
                    ObjectType.Element,
                    new CurveElementFilter(),
                    "Chọn các line cần nối – Enter xác nhận");
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }

            if (picked == null || picked.Count < 2)
            {
                TaskDialog.Show("Thông báo", "Cần chọn ít nhất 2 line.");
                return Result.Cancelled;
            }

            var lines = picked
                .Select(r => doc.GetElement(r) as CurveElement)
                .Where(e => e != null && e.GeometryCurve is Line)
                .ToList();

            if (lines.Count < 2)
            {
                TaskDialog.Show("Thông báo", "Cần ít nhất 2 line thẳng.");
                return Result.Cancelled;
            }

            // 2. Nhóm các line theo: cùng type + cùng trục (collinear)
            var groups = GroupCollinearLines(lines);

            int mergedCount = 0;
            int deletedCount = 0;

            using (var tx = new Transaction(doc, "ALADIN – Merge Lines"))
            {
                tx.Start();

                foreach (var group in groups)
                {
                    if (group.Count < 2) continue;

                    // Merge các line trong nhóm
                    var merged = MergeIntervals(group);

                    // Tạo line mới cho từng đoạn đã merge
                    foreach (var seg in merged)
                    {
                        CurveElement original = group.First().Element;

                        if (original is DetailCurve)
                            doc.Create.NewDetailCurve(doc.ActiveView, seg);
                        else if (original is ModelCurve mc)
                            doc.Create.NewModelCurve(seg, mc.SketchPlane);

                        mergedCount++;
                    }

                    // Xóa các line gốc
                    foreach (var item in group)
                    {
                        doc.Delete(item.Element.Id);
                        deletedCount++;
                    }
                }

                tx.Commit();
            }

            TaskDialog.Show("ALADIN – Merge Lines",
                $"Đã nối {deletedCount} line → {mergedCount} line.");

            return Result.Succeeded;
        }

        // ── Nhóm line cùng trục (collinear) và cùng type ─────────────────────────
        private List<List<LineItem>> GroupCollinearLines(List<CurveElement> elements)
        {
            var items = elements.Select(e => new LineItem(e)).ToList();
            var groups = new List<List<LineItem>>();

            foreach (var item in items)
            {
                bool added = false;
                foreach (var group in groups)
                {
                    if (IsCollinear(group.First(), item))
                    {
                        group.Add(item);
                        added = true;
                        break;
                    }
                }
                if (!added) groups.Add(new List<LineItem> { item });
            }

            return groups;
        }

        // 2 line collinear nếu: cùng type + cùng hướng + cùng nằm trên 1 đường thẳng
        private bool IsCollinear(LineItem a, LineItem b)
        {
            // Cùng line style
            if (a.Element.LineStyle?.Id != b.Element.LineStyle?.Id) return false;

            // Cùng hướng (hoặc ngược hướng)
            double dot = Math.Abs(a.Dir.DotProduct(b.Dir));
            if (dot < 1.0 - TOL) return false;

            // Điểm đầu b cách đường thẳng của a phải < TOL
            XYZ v = b.Start - a.Start;
            XYZ proj = a.Dir * v.DotProduct(a.Dir);
            double dist = (v - proj).GetLength();

            return dist < TOL;
        }

        // ── Merge các interval chồng nhau / chạm nhau ────────────────────────────
        private List<Line> MergeIntervals(List<LineItem> items)
        {
            // Project tất cả lên trục của line đầu tiên
            LineItem ref0 = items.First();

            // Tính [t_start, t_end] cho từng line
            var intervals = items.Select(item =>
            {
                double t0 = (item.Start - ref0.Start).DotProduct(ref0.Dir);
                double t1 = (item.End - ref0.Start).DotProduct(ref0.Dir);
                if (t0 > t1) { double tmp = t0; t0 = t1; t1 = tmp; }
                return (t0, t1);
            }).ToList();

            // Sort theo t_start
            intervals.Sort((a, b) => a.Item1.CompareTo(b.Item1));

            // Merge chồng nhau / chạm nhau (trong TOL)
            var merged = new List<(double t0, double t1)>();
            var cur = intervals[0];

            for (int i = 1; i < intervals.Count; i++)
            {
                var next = intervals[i];
                if (next.Item1 <= cur.Item2 + TOL)
                    cur = (cur.Item1, Math.Max(cur.Item2, next.Item2));
                else
                {
                    merged.Add(cur);
                    cur = next;
                }
            }
            merged.Add(cur);

            // Tạo Line từ intervals đã merge
            return merged.Select(seg =>
            {
                XYZ p0 = ref0.Start + ref0.Dir * seg.t0;
                XYZ p1 = ref0.Start + ref0.Dir * seg.t1;
                return Line.CreateBound(p0, p1);
            }).ToList();
        }
    }

    // ── Data class ────────────────────────────────────────────────────────────────
    public class LineItem
    {
        public CurveElement Element { get; }
        public XYZ Start { get; }
        public XYZ End { get; }
        public XYZ Dir { get; }  // normalized, canonical direction

        public LineItem(CurveElement elem)
        {
            Element = elem;
            Line line = (Line)elem.GeometryCurve;

            Start = line.GetEndPoint(0);
            End = line.GetEndPoint(1);

            // Canonical direction: luôn có X > 0, hoặc nếu X~0 thì Y > 0
            XYZ raw = (End - Start).Normalize();
            Dir = ShouldFlip(raw) ? raw.Negate() : raw;
        }

        private static bool ShouldFlip(XYZ d)
        {
            if (Math.Abs(d.X) > 1e-6) return d.X < 0;
            if (Math.Abs(d.Y) > 1e-6) return d.Y < 0;
            return d.Z < 0;
        }
    }

    // ── Selection filter ──────────────────────────────────────────────────────────
    public class CurveElementFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
            => (elem is DetailCurve || elem is ModelCurve)
               && (elem as CurveElement)?.GeometryCurve is Line;
        public bool AllowReference(Reference r, XYZ p) => false;
    }
}