using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ALADIN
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
                // 0. TaskDialog báo bước pick group
                TaskDialog.Show("ALADIN – Dim Thép Đai",
                    "Bước 1: Pick Group chứa thép đai cần dim.");

                Reference grpRef;
                try
                {
                    grpRef = uidoc.Selection.PickObject(ObjectType.Element,
                        new GroupSelectionFilter(),
                        "Pick Group chứa thép đai cần dim");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }

                Group group = doc.GetElement(grpRef.ElementId) as Group;
                if (group == null) return Result.Failed;

                var groupMemberIds = new HashSet<ElementId>(group.GetMemberIds());

                // 1. Single stirrup trong group
                var singleRebars = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(Rebar))
                    .Cast<Rebar>()
                    .Where(r =>
                    {
                        if (!groupMemberIds.Contains(r.Id)) return false;
                        if (r.LayoutRule != RebarLayoutRule.Single) return false;
                        RebarShape shape = doc.GetElement(r.GetShapeId()) as RebarShape;
                        return shape?.RebarStyle == RebarStyle.StirrupTie;
                    })
                    .ToList();

                if (singleRebars.Count < 2)
                {
                    TaskDialog.Show("Lỗi", $"Group chỉ có {singleRebars.Count} single stirrup, cần ít nhất 2.");
                    return Result.Failed;
                }

                // Multi stirrup trong group (để lấy spacing)
                var multiRebars = new FilteredElementCollector(doc)
                    .OfClass(typeof(Rebar))
                    .Cast<Rebar>()
                    .Where(r =>
                    {
                        if (!groupMemberIds.Contains(r.Id)) return false;
                        if (r.LayoutRule == RebarLayoutRule.Single) return false;
                        RebarShape shape = doc.GetElement(r.GetShapeId()) as RebarShape;
                        return shape?.RebarStyle == RebarStyle.StirrupTie;
                    })
                    .ToList();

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
                    int diamMm = (int)Math.Round(GetBarDiameter(barType) * 304.8);

                    infos.Add(new StirrupInfo
                    {
                        AxisPos = center.DotProduct(beamDir),
                        DiamMm = diamMm,
                        CenterRef = rf
                    });
                }

                infos.Sort((a, b) => a.AxisPos.CompareTo(b.AxisPos));

                // Gom các đai cùng vị trí (đai 2-4 nhánh) → chỉ giữ 1 đại diện
                // Tránh trường hợp 2 nhánh đai gần nhau bị dim thành 2 điểm riêng
                const double posTolFt = 5.0 / 304.8; // 5mm
                var grouped = new List<StirrupInfo>();
                foreach (var info in infos)
                {
                    if (grouped.Count > 0 &&
                        Math.Abs(info.AxisPos - grouped.Last().AxisPos) < posTolFt)
                        continue; // bỏ qua nhánh kế, giữ đại diện đầu tiên
                    grouped.Add(info);
                }
                infos = grouped;

                if (infos.Count < 2)
                {
                    TaskDialog.Show("Lỗi", $"Chỉ lấy được {infos.Count} ref hợp lệ.");
                    return Result.Failed;
                }

                // 3. TaskDialog báo bước pick cột
                TaskDialog.Show("ALADIN – Dim Thép Đai",
                    "Bước 2: Pick các CỘT liên quan (Esc để xong).");

                var pickedCols = new List<FamilyInstance>();
                while (true)
                {
                    try
                    {
                        var r = uidoc.Selection.PickObject(ObjectType.Element,
                            new StructuralColumnSelectionFilter(),
                            $"Pick cột ({pickedCols.Count} đã chọn) – Esc để xong");
                        var col = doc.GetElement(r.ElementId) as FamilyInstance;
                        if (col != null) pickedCols.Add(col);
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { break; }
                }

                // 3b. TaskDialog báo bước pick dầm
                TaskDialog.Show("ALADIN – Dim Thép Đai",
                    "Bước 3: Pick các DẦM vuông góc liên quan (Esc để xong, hoặc Esc ngay nếu không có).");

                var pickedBeams = new List<FamilyInstance>();
                while (true)
                {
                    try
                    {
                        var r = uidoc.Selection.PickObject(ObjectType.Element,
                            new StructuralFramingSelectionFilter(),
                            $"Pick dầm ({pickedBeams.Count} đã chọn) – Esc để xong");
                        var beam = doc.GetElement(r.ElementId) as FamilyInstance;
                        if (beam != null) pickedBeams.Add(beam);
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { break; }
                }

                // 4. Gộp ref cột + dầm vuông góc + stirrup
                double firstPos = infos.First().AxisPos;
                double lastPos = infos.Last().AxisPos;

                var allRefItems = new List<(double pos, Reference rf)>();

                // Cột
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

                // Dầm vuông góc – lấy ref Front + Back
                foreach (var beam in pickedBeams)
                {
                    BoundingBoxXYZ bb = beam.get_BoundingBox(null);
                    if (bb == null) continue;

                    foreach (var refType in new[]
                    {
                        FamilyInstanceReferenceType.Front,
                        FamilyInstanceReferenceType.Back
                    })
                    {
                        IList<Reference> refList;
                        try { refList = beam.GetReferences(refType); }
                        catch { continue; }
                        if (refList == null) continue;

                        foreach (var rf in refList)
                        {
                            Transform tf = beam.GetTransform();
                            XYZ yDir = tf.BasisY.Normalize();
                            double minPos = Math.Min(bb.Min.DotProduct(beamDir), bb.Max.DotProduct(beamDir));
                            double maxPos = Math.Max(bb.Min.DotProduct(beamDir), bb.Max.DotProduct(beamDir));

                            double pos = refType == FamilyInstanceReferenceType.Front
                                ? (yDir.DotProduct(beamDir) < 0 ? maxPos : minPos)
                                : (yDir.DotProduct(beamDir) < 0 ? minPos : maxPos);

                            allRefItems.Add((pos, rf));
                        }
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

                    ApplyBelow(dim, deduped, infos, multiRebars, doc, beamDir);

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

        // ── Gán Below ─────────────────────────────────────────────────────────────
        private void ApplyBelow(Dimension dim,
                                 List<(double pos, Reference rf)> dedupedRefs,
                                 List<StirrupInfo> infos,
                                 List<Rebar> multiRebars,
                                 Document doc, XYZ beamDir)
        {
            if (dim.Segments == null || dim.Segments.Size == 0) return;

            const double tol = 2.0 / 304.8;

            int segIdx = 0;
            foreach (DimensionSegment seg in dim.Segments)
            {
                if (segIdx >= dedupedRefs.Count - 1) break;

                double posLeft = dedupedRefs[segIdx].pos;
                double posRight = dedupedRefs[segIdx + 1].pos;

                var stirrupLeft = infos.FirstOrDefault(s => Math.Abs(s.AxisPos - posLeft) < tol);
                var stirrupRight = infos.FirstOrDefault(s => Math.Abs(s.AxisPos - posRight) < tol);

                if (stirrupLeft != null && stirrupRight != null)
                {
                    int spacingMm = GetMultiRebarSpacing(multiRebars, posLeft, posRight, beamDir, doc, out int diamMm);

                    if (diamMm > 0 && spacingMm > 0)
                        try { seg.Below = $"D{diamMm}@{spacingMm}"; } catch { }
                }

                segIdx++;
            }
        }

        // ── Tìm multi rebar gần nhất trong vùng → đọc MaxSpacing ─────────────────
        private int GetMultiRebarSpacing(List<Rebar> multiRebars,
                                          double posLeft, double posRight,
                                          XYZ beamDir, Document doc,
                                          out int diamMm)
        {
            double midPos = (posLeft + posRight) * 0.5;
            double buffer = 10.0 / 304.8;

            Rebar best = null;
            double bestDist = double.MaxValue;

            foreach (var r in multiRebars)
            {
                BoundingBoxXYZ bb = r.get_BoundingBox(null);
                if (bb == null) continue;

                double axisPos = ((bb.Min + bb.Max) * 0.5).DotProduct(beamDir);
                if (axisPos < posLeft - buffer || axisPos > posRight + buffer) continue;

                double dist = Math.Abs(axisPos - midPos);
                if (dist < bestDist) { bestDist = dist; best = r; }
            }

            if (best == null) { diamMm = 0; return 0; }

            RebarBarType bt = doc.GetElement(best.GetTypeId()) as RebarBarType;
            diamMm = (int)Math.Round(GetBarDiameter(bt) * 304.8);
            return (int)Math.Round(best.MaxSpacing * 304.8);
        }

        private double GetBarDiameter(RebarBarType barType)
        {
            if (barType == null) return 0;

            string[] parameterNames =
            {
                "Bar Diameter",
                "Model Bar Diameter",
                "Nominal Diameter",
                "Diameter"
            };

            foreach (string name in parameterNames)
            {
                Parameter parameter = barType.LookupParameter(name);
                if (parameter != null && parameter.StorageType == StorageType.Double)
                    return parameter.AsDouble();
            }

            return 0;
        }

        // ── Lấy ref face cột / dầm ───────────────────────────────────────────────
        private (double pos, Reference rf) GetFaceRef(FamilyInstance elem, XYZ beamDir, bool lookForMax)
        {
            if (elem == null) return (0, null);

            var refTypeInfo = new[]
            {
                (FamilyInstanceReferenceType.Left,  -1, true),
                (FamilyInstanceReferenceType.Right,  1, true),
                (FamilyInstanceReferenceType.Front, -1, false),
                (FamilyInstanceReferenceType.Back,   1, false),
            };

            Transform tf = elem.GetTransform();
            BoundingBoxXYZ bb = elem.get_BoundingBox(null);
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
                try { refList = elem.GetReferences(refType); }
                catch { continue; }

                var rf = refList?.FirstOrDefault();
                if (rf == null) continue;

                double pos = normal.DotProduct(beamDir) > 0 ? maxPos : minPos;
                if (lookForMax && pos > bestPos) { bestPos = pos; bestRef = rf; }
                if (!lookForMax && pos < bestPos) { bestPos = pos; bestRef = rf; }
            }

            return (bestPos, bestRef);
        }

        // ── Tìm ref trung tâm stirrup ─────────────────────────────────────────────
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

    public class GroupSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is Group;
        public bool AllowReference(Reference r, XYZ p) => false;
    }

    public class StructuralColumnSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
            => elem.Category?.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralColumns;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    public class StructuralFramingSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
            => elem.Category?.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralFraming;
        public bool AllowReference(Reference r, XYZ p) => false;
    }

    public class StirrupInfo
    {
        public double AxisPos { get; set; }
        public int DiamMm { get; set; }
        public Reference CenterRef { get; set; }
    }
}