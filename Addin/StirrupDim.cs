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
                // 1. Tự động lấy tất cả Single stirrup trong view
                var singleRebars = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(Rebar))
                    .Cast<Rebar>()
                    .Where(r =>
                    {
                        if (r.LayoutRule != RebarLayoutRule.Single) return false;
                        RebarShape shape = doc.GetElement(r.GetShapeId()) as RebarShape;
                        return shape?.RebarStyle == RebarStyle.StirrupTie;
                    })
                    .ToList();

                if (singleRebars.Count < 2)
                {
                    TaskDialog.Show("Lỗi", $"View chỉ có {singleRebars.Count} single stirrup, cần ít nhất 2.");
                    return Result.Failed;
                }

                // 2. Đọc info + ref, gom vào StirrupInfo, sort theo vị trí dọc dầm
                var infos = new List<StirrupInfo>();

                foreach (var rebar in singleRebars)
                {
                    BoundingBoxXYZ bb = rebar.get_BoundingBox(null);
                    if (bb == null) continue;

                    Reference rf = GetCenterRef(rebar, view);
                    if (rf == null) continue;

                    XYZ center = (bb.Min + bb.Max) * 0.5;

                    RebarBarType barType = doc.GetElement(rebar.GetTypeId()) as RebarBarType;
                    int diamMm = (int)Math.Round((barType?.BarDiameter ?? 0) * 304.8);

                    infos.Add(new StirrupInfo
                    {
                        AxisPos = center.DotProduct(beamDir),
                        DiamMm = diamMm,
                        CenterRef = rf
                    });
                }

                infos.Sort((a, b) => a.AxisPos.CompareTo(b.AxisPos));

                if (infos.Count < 2)
                {
                    TaskDialog.Show("Lỗi", $"Chỉ lấy được {infos.Count} ref hợp lệ.");
                    return Result.Failed;
                }

                // Build ReferenceArray đai
                var refsStirrup = new ReferenceArray();
                foreach (var info in infos)
                    refsStirrup.Append(info.CenterRef);

                // 3. Lấy ref plane cột — lọc những ref có normal song song beamDir
                var colRefs = GetColumnFaceRefs(doc, view, beamDir);

                double firstPos = infos.First().AxisPos;
                double lastPos = infos.Last().AxisPos;

                var refsLeft = colRefs
                    .Where(x => x.Pos < firstPos)
                    .OrderByDescending(x => x.Pos)
                    .Select(x => x.Ref)
                    .ToList();

                var refsRight = colRefs
                    .Where(x => x.Pos > lastPos)
                    .OrderBy(x => x.Pos)
                    .Select(x => x.Ref)
                    .ToList();

                var refs = new ReferenceArray();
                foreach (var r in refsLeft) refs.Append(r);
                foreach (Reference r in refsStirrup) refs.Append(r);
                foreach (var r in refsRight) refs.Append(r);

                if (refs.Size < 2) refs = refsStirrup;

                // 4. Click điểm đặt dim
                XYZ pt;
                try { pt = uidoc.Selection.PickPoint("Click đặt đường dim – Esc huỷ"); }
                catch { return Result.Cancelled; }

                XYZ p0 = pt - beamDir * 1000;
                XYZ p1 = pt + beamDir * 1000;

                // 5. Tạo dim + gán Below
                using (var tx = new Transaction(doc, "Dim Thép Đai"))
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

        // ── Lấy ref plane cột có normal song song với beamDir ────────────────────
        // Lấy cả 4 loại Left/Right/Front/Back, rồi dùng transform cột để tính
        // normal thực của từng ref plane trong world space.
        // Chỉ giữ những ref có |normal · beamDir| ≈ 1 (song song → dim được).
        private List<(Reference Ref, double Pos)> GetColumnFaceRefs(
            Document doc, View view, XYZ beamDir)
        {
            var result = new List<(Reference, double)>();

            var columns = new FilteredElementCollector(doc, view.Id)
                .OfCategory(BuiltInCategory.OST_StructuralColumns)
                .WhereElementIsNotElementType()
                .Cast<FamilyInstance>()
                .ToList();

            if (!columns.Any()) return result;

            // Left/Right: normal theo BasisX cột; Front/Back: normal theo BasisY cột
            var refTypeInfo = new[]
            {
                (FamilyInstanceReferenceType.Left,  -1, true),   // -BasisX
                (FamilyInstanceReferenceType.Right,  1, true),   // +BasisX
                (FamilyInstanceReferenceType.Front, -1, false),  // -BasisY
                (FamilyInstanceReferenceType.Back,   1, false),  // +BasisY
            };

            const double parallelTol = 0.9; // |cos θ| > 0.9 → θ < ~26°

            foreach (var col in columns)
            {
                Transform tf = col.GetTransform();
                BoundingBoxXYZ bb = col.get_BoundingBox(null);
                if (bb == null) continue;

                // BasisX/Y trong world space
                XYZ xDir = tf.BasisX.Normalize();
                XYZ yDir = tf.BasisY.Normalize();

                foreach (var (refType, sign, isX) in refTypeInfo)
                {
                    // Normal thực của ref plane trong world space
                    XYZ normal = (isX ? xDir : yDir) * sign;

                    // Chỉ lấy ref có normal song song với beamDir
                    double dot = Math.Abs(normal.DotProduct(beamDir));
                    if (dot < parallelTol) continue;

                    IList<Reference> refs;
                    try { refs = col.GetReferences(refType); }
                    catch { continue; }
                    if (refs == null) continue;

                    var rf = refs.FirstOrDefault();
                    if (rf == null) continue;

                    // Vị trí chiếu của ref plane lên beamDir:
                    // dùng BBox min/max tương ứng với hướng normal
                    double minPos = Math.Min(bb.Min.DotProduct(beamDir), bb.Max.DotProduct(beamDir));
                    double maxPos = Math.Max(bb.Min.DotProduct(beamDir), bb.Max.DotProduct(beamDir));
                    // Nếu normal cùng chiều beamDir → mặt max; ngược chiều → mặt min
                    double pos = normal.DotProduct(beamDir) > 0 ? maxPos : minPos;

                    result.Add((rf, pos));
                }
            }

            return result;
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

        // ── Tìm D@spacing từ multi rebar nằm trong vùng giữa 2 đai ──────────────
        private string MakeLabel(StirrupInfo left, StirrupInfo right, Document doc, XYZ beamDir)
        {
            double posMin = Math.Min(left.AxisPos, right.AxisPos);
            double posMax = Math.Max(left.AxisPos, right.AxisPos);
            double midPos = (posMin + posMax) * 0.5;
            double buffer = 10.0 / 304.8;

            Rebar best = null;
            double bestDist = double.MaxValue;

            foreach (Rebar r in new FilteredElementCollector(doc)
                .OfClass(typeof(Rebar)).Cast<Rebar>()
                .Where(r => r.LayoutRule != RebarLayoutRule.Single))
            {
                BoundingBoxXYZ bb = r.get_BoundingBox(null);
                if (bb == null) continue;

                double axisPos = ((bb.Min + bb.Max) * 0.5).DotProduct(beamDir);
                if (axisPos < posMin - buffer || axisPos > posMax + buffer) continue;

                double dist = Math.Abs(axisPos - midPos);
                if (dist < bestDist) { bestDist = dist; best = r; }
            }

            if (best != null)
            {
                RebarBarType bt = doc.GetElement(best.GetTypeId()) as RebarBarType;
                int diamMm = (int)Math.Round((bt?.BarDiameter ?? 0) * 304.8);
                int spacingMm = (int)Math.Round(best.MaxSpacing * 304.8);
                if (diamMm > 0 && spacingMm > 0)
                    return $"D{diamMm}@{spacingMm}";
            }

            return null;
        }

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
        public Reference CenterRef { get; set; }
    }
}