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

                // Sort theo vị trí dọc dầm TRƯỚC khi build ReferenceArray
                infos.Sort((a, b) => a.AxisPos.CompareTo(b.AxisPos));

                if (infos.Count < 2)
                {
                    TaskDialog.Show("Lỗi", $"Chỉ lấy được {infos.Count} ref hợp lệ.");
                    return Result.Failed;
                }

                // Build ReferenceArray theo đúng thứ tự đã sort
                var refs = new ReferenceArray();
                foreach (var info in infos)
                    refs.Append(info.CenterRef);

                // 3. Tự động tìm face cột gần đai đầu và đai cuối
                Reference faceLeft = GetColumnFace(doc, view, infos.First(), beamDir, lookLeft: true);
                Reference faceRight = GetColumnFace(doc, view, infos.Last(), beamDir, lookLeft: false);

                var refsWithCol = new ReferenceArray();
                if (faceLeft != null) refsWithCol.Append(faceLeft);
                foreach (Reference r in refs) refsWithCol.Append(r);
                if (faceRight != null) refsWithCol.Append(faceRight);
                if (refsWithCol.Size >= 2) refs = refsWithCol;

                // 3. Click điểm đặt dim
                XYZ pt;
                try { pt = uidoc.Selection.PickPoint("Click đặt đường dim – Esc huỷ"); }
                catch { return Result.Cancelled; }

                XYZ p0 = pt - beamDir * 1000;
                XYZ p1 = pt + beamDir * 1000;

                // 4. Tạo dim + gán Below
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

        // ── Gán D@spacing vào seg.Below ──────────────────────────────────────────
        private void ApplyBelow(Dimension dim, List<StirrupInfo> infos, Document doc, XYZ beamDir)
        {
            bool hasSegments = dim.Segments != null && dim.Segments.Size > 0;

            if (!hasSegments)
            {
                // Chỉ 2 điểm → 1 khoảng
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
                if (segMm >= 120) // bỏ qua đoạn ngắn < 120mm (cover/đầu dầm)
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

        // ── Tự động tìm ref plane kết cấu của cột ────────────────────────────────
        // Lấy TẤT CẢ ref (Left/Right/Front/Back/Strong) từ mọi cột trong doc
        // → tìm ref gần stirrup biên nhất về đúng phía (trái hoặc phải)
        private Reference GetColumnFace(Document doc, View view,
                                         StirrupInfo edgeStirrup, XYZ beamDir,
                                         bool lookLeft)
        {
            var columns = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralColumns)
                .WhereElementIsNotElementType()
                .Cast<FamilyInstance>()
                .ToList();

            if (!columns.Any()) return null;

            var allRefTypes = new[]
            {
                FamilyInstanceReferenceType.Left,
                FamilyInstanceReferenceType.Right,
                FamilyInstanceReferenceType.Front,
                FamilyInstanceReferenceType.Back,
                FamilyInstanceReferenceType.StrongReference,
            };

            Reference bestRef = null;
            double bestDist = double.MaxValue;

            foreach (var col in columns)
            {
                // Lấy transform để tính vị trí thực của từng ref plane
                Transform tf = col.GetTransform();

                foreach (var refType in allRefTypes)
                {
                    IList<Reference> refs;
                    try { refs = col.GetReferences(refType); }
                    catch { continue; }
                    if (refs == null) continue;

                    foreach (var rf in refs)
                    {
                        // Lấy vị trí ref plane từ stable representation
                        // → parse index rồi map sang transform offset
                        // Cách đơn giản hơn: dùng BBox của cột + biết ref plane
                        // nằm ở đâu dựa trên loại ref và transform
                        double refPos = GetRefPlanePosition(col, refType, tf, beamDir);
                        if (double.IsNaN(refPos)) continue;

                        double diff = refPos - edgeStirrup.AxisPos;

                        // Chỉ lấy ref nằm đúng phía so với stirrup biên
                        if (lookLeft && diff > 5.0 / 304.8) continue;
                        if (!lookLeft && diff < -5.0 / 304.8) continue;

                        double dist = Math.Abs(diff);
                        if (dist < bestDist) { bestDist = dist; bestRef = rf; }
                    }
                }
            }

            return bestRef;
        }

        // Ước lượng vị trí của ref plane theo beamDir dựa vào BBox cột + loại ref
        private double GetRefPlanePosition(FamilyInstance col,
                                            FamilyInstanceReferenceType refType,
                                            Transform tf, XYZ beamDir)
        {
            try
            {
                BoundingBoxXYZ bb = col.get_BoundingBox(null);
                if (bb == null) return double.NaN;

                // Chiếu Min/Max của BBox lên beamDir
                double minProj = bb.Min.DotProduct(beamDir);
                double maxProj = bb.Max.DotProduct(beamDir);
                if (minProj > maxProj) { double tmp = minProj; minProj = maxProj; maxProj = tmp; }

                double mid = (minProj + maxProj) * 0.5;

                // Left/Front/Back thường gần min hoặc max tùy hướng cột
                // Dùng hướng transform của cột để phân biệt
                XYZ colXDir = tf.BasisX.Normalize();
                double colDot = colXDir.DotProduct(beamDir);

                switch (refType)
                {
                    case FamilyInstanceReferenceType.Left:
                        return colDot >= 0 ? minProj : maxProj;
                    case FamilyInstanceReferenceType.Right:
                        return colDot >= 0 ? maxProj : minProj;
                    case FamilyInstanceReferenceType.Front:
                    case FamilyInstanceReferenceType.Back:
                        return mid; // front/back thường vuông góc beamDir
                    default:
                        return mid;
                }
            }
            catch { return double.NaN; }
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