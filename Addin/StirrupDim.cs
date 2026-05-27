using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;

namespace StirrupDim
{
    [Transaction(TransactionMode.Manual)]
    public class StirrupDimCommand : IExternalCommand
    {
        private const double TOLERANCE_MM = 5.0 / 304.8;
        private const double SHORT_ZONE_MM = 120.0 / 304.8;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document   doc   = uidoc.Document;
            View       view  = doc.ActiveView;
            XYZ        beamDir = view.RightDirection.Normalize();

            try
            {
                // 1. Pick stirrups
                IList<Reference> picked = uidoc.Selection.PickObjects(
                    ObjectType.Element,
                    new RebarFilter(),
                    "Chọn thép đai – Enter xác nhận");

                if (picked == null || picked.Count < 2) return Result.Cancelled;

                // 2. Đọc info + lấy center ref
                var infos = new List<StirrupInfo>();
                foreach (var pr in picked)
                {
                    Rebar rebar = doc.GetElement(pr) as Rebar;
                    if (rebar == null) continue;

                    BoundingBoxXYZ bb = rebar.get_BoundingBox(null);
                    if (bb == null) continue;

                    XYZ    center  = (bb.Min + bb.Max) * 0.5;
                    double axisPos = center.DotProduct(beamDir);

                    Reference rf = GetCenterRef(rebar, view);
                    if (rf == null) continue;

                    RebarBarType barType = doc.GetElement(rebar.GetTypeId()) as RebarBarType;
                    int diamMm    = (int)Math.Round((barType?.BarDiameter ?? 0) * 304.8);
                    int spacingMm = rebar.LayoutRule != RebarLayoutRule.Single
                        ? (int)Math.Round(rebar.MaxSpacing * 304.8) : 0;

                    infos.Add(new StirrupInfo
                    {
                        Rebar      = rebar,
                        Center     = center,
                        AxisPos    = axisPos,
                        DiamMm     = diamMm,
                        SpacingMm  = spacingMm,
                        CenterRef  = rf
                    });
                }

                if (infos.Count < 2)
                {
                    TaskDialog.Show("Lỗi", $"Chỉ đọc được {infos.Count} rebar hợp lệ.");
                    return Result.Failed;
                }

                // 3. Gom nhóm đai cùng vị trí (đai 2-4 nhánh)
                var groups = GroupByPosition(infos, beamDir);
                groups.Sort((a, b) => a.AxisPos.CompareTo(b.AxisPos));

                if (groups.Count < 2)
                {
                    TaskDialog.Show("Lỗi", $"Chỉ có {groups.Count} vị trí, cần ít nhất 2.");
                    return Result.Failed;
                }

                // 4. Click điểm đặt dim
                XYZ pt;
                try   { pt = uidoc.Selection.PickPoint("Click đặt đường dim – Esc huỷ"); }
                catch { return Result.Cancelled; }

                // 5. Tạo dim + gán label
                using (var tx = new Transaction(doc, "Dim Thép Đai"))
                {
                    tx.Start();

                    // Build ReferenceArray theo thứ tự groups
                    var refs = new ReferenceArray();
                    foreach (var g in groups)
                        refs.Append(g.Representative.CenterRef);

                    // Dim line song song beamDir, qua điểm user click
                    XYZ p0 = pt - beamDir * 1000;
                    XYZ p1 = pt + beamDir * 1000;
                    Dimension dim = doc.Create.NewDimension(view, Line.CreateBound(p0, p1), refs);

                    if (dim == null)
                    {
                        TaskDialog.Show("Lỗi", "NewDimension trả về null.");
                        tx.RollBack();
                        return Result.Failed;
                    }

                    // Gán D@spacing vào seg.Below
                    ApplyLabels(dim, groups);

                    tx.Commit();
                }

                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog.Show("Exception", ex.ToString());
                return Result.Failed;
            }
        }

        // ── Gom nhóm các stirrup cùng vị trí ±5mm ────────────────────────────────
        private List<StirrupGroup> GroupByPosition(List<StirrupInfo> infos, XYZ beamDir)
        {
            var groups = new List<StirrupGroup>();
            foreach (var info in infos)
            {
                var g = groups.FirstOrDefault(
                    x => Math.Abs(x.AxisPos - info.AxisPos) < TOLERANCE_MM);
                if (g != null)
                    g.Members.Add(info);
                else
                    groups.Add(new StirrupGroup
                    {
                        AxisPos = info.AxisPos,
                        Members = new List<StirrupInfo> { info }
                    });
            }
            return groups;
        }

        // ── Gán nhãn D@spacing vào từng đoạn ─────────────────────────────────────
        private void ApplyLabels(Dimension dim, List<StirrupGroup> groups)
        {
            if (dim.Segments == null || dim.Segments.Size == 0) return;

            int i = 0;
            foreach (DimensionSegment seg in dim.Segments)
            {
                if (i >= groups.Count - 1) break;

                double segFt = seg.Value ?? 0;

                // Đoạn ngắn (cover/đầu dầm) → không ghi nhãn
                if (segFt < SHORT_ZONE_MM) { i++; continue; }

                StirrupInfo left  = groups[i].Representative;
                StirrupInfo right = groups[i + 1].Representative;

                // Ưu tiên bên nào có spacing
                StirrupInfo src = left.SpacingMm > 0 ? left : right;

                int spacingMm = src.SpacingMm;

                // Fallback: đo khoảng cách thực tế giữa 2 nhóm
                if (spacingMm <= 0)
                    spacingMm = (int)Math.Round(
                        Math.Abs(groups[i + 1].AxisPos - groups[i].AxisPos) * 304.8);

                if (src.DiamMm > 0 && spacingMm > 0)
                    seg.Below = $"D{src.DiamMm}@{spacingMm}";

                i++;
            }
        }

        // ── Tìm ref trung tâm: curve có midpoint gần tâm BBox nhất ───────────────
        private Reference GetCenterRef(Rebar rebar, View view)
        {
            BoundingBoxXYZ bb = rebar.get_BoundingBox(null);
            XYZ bboxCenter = (bb.Min + bb.Max) * 0.5;

            foreach (bool useView in new[] { true, false })
            {
                try
                {
                    Options opts = useView
                        ? new Options { View = view, ComputeReferences = true, IncludeNonVisibleObjects = true }
                        : new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = true, IncludeNonVisibleObjects = true };

                    var curves = CollectCurves(rebar.get_Geometry(opts));
                    var best = curves
                        .Where(c => c.Reference != null)
                        .OrderBy(c => c.Evaluate(0.5, true).DistanceTo(bboxCenter))
                        .FirstOrDefault();

                    if (best != null) return best.Reference;
                }
                catch { }
            }
            return null;
        }

        private List<Curve> CollectCurves(GeometryElement geom)
        {
            var list = new List<Curve>();
            if (geom == null) return list;
            foreach (GeometryObject obj in geom)
            {
                if (obj is Curve c) list.Add(c);
                else if (obj is GeometryInstance gi)
                    foreach (GeometryObject ch in gi.GetInstanceGeometry())
                        if (ch is Curve cc) list.Add(cc);
            }
            return list;
        }
    }

    // ── Data classes ──────────────────────────────────────────────────────────────
    public class StirrupInfo
    {
        public Rebar     Rebar     { get; set; }
        public XYZ       Center    { get; set; }
        public double    AxisPos   { get; set; }
        public int       DiamMm    { get; set; }
        public int       SpacingMm { get; set; }
        public Reference CenterRef { get; set; }
    }

    public class StirrupGroup
    {
        public double            AxisPos    { get; set; }
        public List<StirrupInfo> Members    { get; set; } = new List<StirrupInfo>();
        public StirrupInfo       Representative => Members.First();
    }

    // ── Selection filter ──────────────────────────────────────────────────────────
    public class RebarFilter : ISelectionFilter
    {
        public bool AllowElement(Element e)          => e is Rebar;
        public bool AllowReference(Reference r, XYZ p) => false;
    }
}