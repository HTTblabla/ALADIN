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
                // 1. Lấy tất cả Single stirrup trong view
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

                // 2. Build StirrupInfo + sort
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

                // 3. Pick nhiều cột — Esc để kết thúc
                var colFilter = new StructuralColumnSelectionFilter();
                var pickedCols = new List<FamilyInstance>();

                while (true)
                {
                    try
                    {
                        var r = uidoc.Selection.PickObject(ObjectType.Element, colFilter,
                            $"Pick cột ({pickedCols.Count} đã chọn) – Esc để xong");
                        var col = doc.GetElement(r.ElementId) as FamilyInstance;
                        if (col != null) pickedCols.Add(col);
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { break; }
                }

                // 4. Gộp ref:
                //    - Cột biên trái  (center < firstStirrup): chỉ lấy mặt PHẢI (gần stirrup)
                //    - Cột giữa       (center nằm giữa dải stirrup): lấy cả 2 mặt trái + phải
                //    - Cột biên phải  (center > lastStirrup):  chỉ lấy mặt TRÁI (gần stirrup)
                //    Sau đó merge với stirrup refs rồi sort theo pos

                double firstPos = infos.First().AxisPos;
                double lastPos = infos.Last().AxisPos;

                var allRefItems = new List<(double pos, Reference rf)>();

                foreach (var col in pickedCols)
                {
                    BoundingBoxXYZ bb = col.get_BoundingBox(null);
                    if (bb == null) continue;
                    double colCenter = ((bb.Min + bb.Max) * 0.5).DotProduct(beamDir);

                    if (colCenter < firstPos)
                    {
                        // Cột biên trái: lấy mặt phải (inner face gần stirrup đầu)
                        var rf = GetFaceRef(col, beamDir, lookForMax: true);
                        if (rf.rf != null) allRefItems.Add(rf);
                    }
                    else if (colCenter > lastPos)
                    {
                        // Cột biên phải: lấy mặt trái (inner face gần stirrup cuối)
                        var rf = GetFaceRef(col, beamDir, lookForMax: false);
                        if (rf.rf != null) allRefItems.Add(rf);
                    }
                    else
                    {
                        // Cột giữa: lấy cả 2 mặt
                        var rfMin = GetFaceRef(col, beamDir, lookForMax: false);
                        var rfMax = GetFaceRef(col, beamDir, lookForMax: true);
                        if (rfMin.rf != null) allRefItems.Add(rfMin);
                        if (rfMax.rf != null) allRefItems.Add(rfMax);
                    }
                }

                // Thêm stirrup refs
                foreach (var info in infos)
                    allRefItems.Add((info.AxisPos, info.CenterRef));

                // Sort theo pos
                allRefItems.Sort((a, b) => a.pos.CompareTo(b.pos));

                // Dedup (tol = 2mm)
                const double dupTolFt = 2.0 / 304.8;
                var deduped = new List<(double pos, Reference rf)>();
                foreach (var item in allRefItems)
                {
                    if (deduped.Count == 0 || Math.Abs(item.pos - deduped.Last().pos) > dupTolFt)
                        deduped.Add(item);
                }

                if (deduped.Count < 2)
                {
                    TaskDialog.Show("Lỗi", "Không đủ ref để tạo dimension.");
                    return Result.Failed;
                }

                var refs = new ReferenceArray();
                foreach (var item in deduped) refs.Append(item.rf);

                // 5. Click điểm đặt dim
                XYZ pt;
                try { pt = uidoc.Selection.PickPoint("Click đặt đường dim – Esc huỷ"); }
                catch { return Result.Cancelled; }

                XYZ p0 = pt - beamDir * 1000;
                XYZ p1 = pt + beamDir * 1000;

                // 6. Tạo dim + gán Below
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

        // ── Lấy 1 ref plane cột: lookForMax=true → mặt phải (max pos), false → mặt trái (min pos)
        // Dùng đúng logic gốc: GetReferences(Left/Right/Front/Back), lọc song song beamDir
        private (double pos, Reference rf) GetFaceRef(FamilyInstance col, XYZ beamDir, bool lookForMax)
        {
            if (col == null) return (0, null);

            var refTypeInfo = new[]
            {
                (FamilyInstanceReferenceType.Left,  -1, true),
                (FamilyInstanceReferenceType.Right,  1, true),
                (FamilyInstanceReferenceType.Front, -1, false),
                (FamilyInstanceReferenceType.Back,   1, false),
            };

            Transform tf = col.GetTransform();
            BoundingBoxXYZ bb = col.get_BoundingBox(null);
            if (bb == null) return (0, null);

            XYZ xDir = tf.BasisX.Normalize();
            XYZ yDir = tf.BasisY.Normalize();

            double minPos = Math.Min(bb.Min.DotProduct(beamDir), bb.Max.DotProduct(beamDir));
            double maxPos = Math.Max(bb.Min.DotProduct(beamDir), bb.Max.DotProduct(beamDir));

            const double parallelTol = 0.9;

            Reference bestRef = null;
            double bestPos = lookForMax ? double.MinValue : double.MaxValue;

            foreach (var (refType, sign, isX) in refTypeInfo)
            {
                XYZ normal = (isX ? xDir : yDir) * sign;
                if (Math.Abs(normal.DotProduct(beamDir)) < parallelTol) continue;

                IList<Reference> refList;
                try { refList = col.GetReferences(refType); }
                catch { continue; }
                var rf = refList?.FirstOrDefault();
                if (rf == null) continue;

                double pos = normal.DotProduct(beamDir) > 0 ? maxPos : minPos;

                if (lookForMax && pos > bestPos) { bestPos = pos; bestRef = rf; }
                if (!lookForMax && pos < bestPos) { bestPos = pos; bestRef = rf; }
            }

            return (bestPos, bestRef);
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
                if (diamMm > 0 && spacingMm > 0) return $"D{diamMm}@{spacingMm}";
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

    public class StructuralColumnSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
            => elem.Category?.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralColumns;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    public class StirrupInfo
    {
        public double AxisPos { get; set; }
        public int DiamMm { get; set; }
        public Reference CenterRef { get; set; }
    }
}