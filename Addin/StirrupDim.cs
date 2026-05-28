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
                // Lưu thêm MaxSpacing từ chính stirrup Single để dùng cho label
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

                    // Lấy spacing từ rebar Single:
                    // Single stirrup không có MaxSpacing hữu ích,
                    // nên ta tính spacing = khoảng cách đến stirrup kế tiếp (gán sau khi sort)
                    infos.Add(new StirrupInfo
                    {
                        AxisPos = center.DotProduct(beamDir),
                        DiamMm = diamMm,
                        CenterRef = rf
                    });
                }

                infos.Sort((a, b) => a.AxisPos.CompareTo(b.AxisPos));

                // Tính spacing thực = khoảng cách giữa 2 stirrup liên tiếp (mm)
                for (int i = 0; i < infos.Count - 1; i++)
                {
                    double spacingFt = infos[i + 1].AxisPos - infos[i].AxisPos;
                    int spacingMm = (int)Math.Round(spacingFt * 304.8);
                    infos[i].SpacingToNextMm = spacingMm;
                }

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

                // 4. Gộp ref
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
                        var rf = GetFaceRef(col, beamDir, lookForMax: true);
                        if (rf.rf != null) allRefItems.Add(rf);
                    }
                    else if (colCenter > lastPos)
                    {
                        var rf = GetFaceRef(col, beamDir, lookForMax: false);
                        if (rf.rf != null) allRefItems.Add(rf);
                    }
                    else
                    {
                        var rfMin = GetFaceRef(col, beamDir, lookForMax: false);
                        var rfMax = GetFaceRef(col, beamDir, lookForMax: true);
                        if (rfMin.rf != null) allRefItems.Add(rfMin);
                        if (rfMax.rf != null) allRefItems.Add(rfMax);
                    }
                }

                foreach (var info in infos)
                    allRefItems.Add((info.AxisPos, info.CenterRef));

                allRefItems.Sort((a, b) => a.pos.CompareTo(b.pos));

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

                    ApplyBelow(dim, deduped, infos);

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

        // ── Gán Below chỉ cho segment nằm GIỮA 2 stirrup liên tiếp ──────────────
        // Label = D{diam}@{spacing} lấy từ chính stirrup bên trái segment
        private void ApplyBelow(Dimension dim,
                                 List<(double pos, Reference rf)> dedupedRefs,
                                 List<StirrupInfo> infos)
        {
            if (dim.Segments == null || dim.Segments.Size == 0) return;

            const double tol = 2.0 / 304.8;

            int segIdx = 0;
            foreach (DimensionSegment seg in dim.Segments)
            {
                if (segIdx >= dedupedRefs.Count - 1) break;

                double posLeft = dedupedRefs[segIdx].pos;
                double posRight = dedupedRefs[segIdx + 1].pos;

                // Tìm stirrup tương ứng với posLeft và posRight
                var stirrupLeft = infos.FirstOrDefault(s => Math.Abs(s.AxisPos - posLeft) < tol);
                var stirrupRight = infos.FirstOrDefault(s => Math.Abs(s.AxisPos - posRight) < tol);

                // Chỉ gán label khi cả 2 đầu đều là stirrup
                if (stirrupLeft != null && stirrupRight != null)
                {
                    // Diam lấy từ stirrup trái, spacing = khoảng cách thực giữa 2 stirrup
                    int diamMm = stirrupLeft.DiamMm;
                    int spacingMm = stirrupLeft.SpacingToNextMm;

                    if (diamMm > 0 && spacingMm > 0)
                    {
                        string lbl = $"D{diamMm}@{spacingMm}";
                        try { seg.Below = lbl; } catch { }
                    }
                }

                segIdx++;
            }
        }

        // ── Lấy 1 ref face cột: lookForMax=true → mặt phải, false → mặt trái ────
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
        public int SpacingToNextMm { get; set; } // khoảng cách đến stirrup kế tiếp
        public Reference CenterRef { get; set; }
    }
}