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
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            View view = doc.ActiveView;
            XYZ beamDir = view.RightDirection.Normalize();

            try
            {
                // Pick các stirrup
                IList<Reference> picked = uidoc.Selection.PickObjects(
                    ObjectType.Element,
                    new RebarFilter(),
                    "Chọn thép đai – Enter xác nhận");

                if (picked == null || picked.Count < 2) return Result.Cancelled;

                // Với mỗi rebar: tìm center ref + đọc diameter/spacing/axisPos
                var refs = new ReferenceArray();
                var infos = new List<StirrupInfo>();

                foreach (var pr in picked)
                {
                    Rebar rebar = doc.GetElement(pr) as Rebar;
                    if (rebar == null) continue;

                    BoundingBoxXYZ bb = rebar.get_BoundingBox(null);
                    if (bb == null) continue;

                    Reference rf = GetCenterRef(rebar, view);
                    if (rf == null) continue;

                    XYZ center = (bb.Min + bb.Max) * 0.5;

                    RebarBarType barType = doc.GetElement(rebar.GetTypeId()) as RebarBarType;
                    int diamMm = (int)Math.Round((barType?.BarDiameter ?? 0) * 304.8);
                    int spacingMm = rebar.LayoutRule != RebarLayoutRule.Single
                        ? (int)Math.Round(rebar.MaxSpacing * 304.8) : 0;

                    refs.Append(rf);
                    infos.Add(new StirrupInfo
                    {
                        AxisPos = center.DotProduct(beamDir),
                        DiamMm = diamMm,
                        SpacingMm = spacingMm
                    });
                }

                if (refs.Size < 2)
                {
                    TaskDialog.Show("Lỗi", $"Chỉ lấy được {refs.Size} ref.");
                    return Result.Failed;
                }

                // Sắp xếp theo vị trí dọc dầm
                infos.Sort((a, b) => a.AxisPos.CompareTo(b.AxisPos));

                // Click điểm đặt dim
                XYZ pt;
                try { pt = uidoc.Selection.PickPoint("Click đặt đường dim – Esc huỷ"); }
                catch { return Result.Cancelled; }

                XYZ p0 = pt - beamDir * 1000;
                XYZ p1 = pt + beamDir * 1000;

                using (var tx = new Transaction(doc, "Dim Stirrup"))
                {
                    tx.Start();

                    Dimension dim = doc.Create.NewDimension(view, Line.CreateBound(p0, p1), refs);
                    if (dim == null)
                    {
                        TaskDialog.Show("Lỗi", "NewDimension trả về null.");
                        tx.RollBack();
                        return Result.Failed;
                    }

                    ApplyBelow(dim, infos, doc, beamDir);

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

        // ── Gán D@spacing vào seg.Below ──────────────────────────────────────────
        private void ApplyBelow(Dimension dim, List<StirrupInfo> infos, Document doc, XYZ beamDir)
        {
            bool hasSegments = dim.Segments != null && dim.Segments.Size > 0;

            if (!hasSegments)
            {
                if (infos.Count >= 2)
                {
                    string lbl = MakeLabel(infos[0], infos[1], doc, beamDir);
                    if (lbl != null) try { dim.Below = lbl; } catch { }
                }
                return;
            }

            int i = 0;
            foreach (DimensionSegment seg in dim.Segments)
            {
                if (i >= infos.Count - 1) break;

                double segMm = (seg.Value ?? 0) * 304.8;
                if (segMm >= 120)
                {
                    string lbl = MakeLabel(infos[i], infos[i + 1], doc, beamDir);
                    if (lbl != null) try { seg.Below = lbl; } catch { }
                }
                i++;
            }
        }

        private string MakeLabel(StirrupInfo left, StirrupInfo right, Document doc, XYZ beamDir)
        {
            // Tìm multi rebar nằm trong vùng giữa left và right
            double posMin = Math.Min(left.AxisPos, right.AxisPos);
            double posMax = Math.Max(left.AxisPos, right.AxisPos);
            double midPos = (posMin + posMax) * 0.5;

            // Lấy tất cả Rebar trong doc có LayoutRule != Single
            var multiRebars = new FilteredElementCollector(doc)
                .OfClass(typeof(Rebar))
                .Cast<Rebar>()
                .Where(r => r.LayoutRule != RebarLayoutRule.Single)
                .ToList();

            // Tìm multi rebar có tâm gần midpoint vùng nhất
            Rebar best = null;
            double bestDist = double.MaxValue;

            foreach (var r in multiRebars)
            {
                BoundingBoxXYZ bb = r.get_BoundingBox(null);
                if (bb == null) continue;

                XYZ center = (bb.Min + bb.Max) * 0.5;
                double axisPos = center.DotProduct(beamDir);

                // Phải nằm trong vùng giữa 2 đai (với chút buffer 10mm)
                double buffer = 10.0 / 304.8;
                if (axisPos < posMin - buffer || axisPos > posMax + buffer) continue;

                double dist = Math.Abs(axisPos - midPos);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = r;
                }
            }

            if (best != null)
            {
                RebarBarType barType = doc.GetElement(best.GetTypeId()) as RebarBarType;
                int diamMm = (int)Math.Round((barType?.BarDiameter ?? 0) * 304.8);
                int spacingMm = (int)Math.Round(best.MaxSpacing * 304.8);
                if (diamMm > 0 && spacingMm > 0)
                    return $"D{diamMm}@{spacingMm}";
            }

            // Fallback: dùng thông tin từ chính đai đã pick
            StirrupInfo src = left.SpacingMm > 0 ? left : right;
            if (src.DiamMm > 0 && src.SpacingMm > 0)
                return $"D{src.DiamMm}@{src.SpacingMm}";

            return null;
        }

        // ── Tìm ref trung tâm: curve có midpoint gần tâm BBox nhất ──────────────
        private Reference GetCenterRef(Rebar rebar, View view)
        {
            BoundingBoxXYZ bb = rebar.get_BoundingBox(null);
            if (bb == null) return null;
            XYZ bboxCenter = (bb.Min + bb.Max) * 0.5;

            foreach (bool useView in new[] { true, false })
            {
                try
                {
                    Options opts = useView
                        ? new Options { View = view, ComputeReferences = true, IncludeNonVisibleObjects = true }
                        : new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = true, IncludeNonVisibleObjects = true };

                    var best = CollectCurves(rebar.get_Geometry(opts))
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
            var result = new List<Curve>();
            if (geom == null) return result;
            foreach (GeometryObject obj in geom)
            {
                if (obj is Curve c) result.Add(c);
                else if (obj is GeometryInstance gi)
                    foreach (GeometryObject child in gi.GetInstanceGeometry())
                        if (child is Curve cc) result.Add(cc);
            }
            return result;
        }
    }

    public class StirrupInfo
    {
        public double AxisPos { get; set; }
        public int DiamMm { get; set; }
        public int SpacingMm { get; set; }
    }

    public class RebarFilter : ISelectionFilter
    {
        public bool AllowElement(Element e) => e is Rebar;
        public bool AllowReference(Reference r, XYZ p) => false;
    }
}