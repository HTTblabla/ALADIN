using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    // Lưu ý: dùng lại FloorSelectionFilter và NoAbortFailureHandler
    // đã định nghĩa trong SyncFloorSlopeCommand.cs (cùng namespace ALADIN).
    // Không định nghĩa lại 2 class đó ở đây để tránh lỗi trùng tên khi build chung project.

    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class MergeFloorsCommand : IExternalCommand
    {
        // Chiều cao solid tạm dùng để test union/chạm biên — không liên quan chiều dày sàn thật.
        private const double TempSolidHeight = 1.0;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;

            TaskDialog.Show("Gộp Sàn — Bước 1/2",
                "Click chọn SÀN GIỮ ID.\n(Sàn này sẽ được mở rộng biên và giữ nguyên ElementId, Type, Level, Slope hiện có.)");

            Reference baseRef;
            try { baseRef = uiDoc.Selection.PickObject(ObjectType.Element, new FloorSelectionFilter(), "Chọn SÀN GIỮ ID"); }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }

            Floor baseFloor = doc.GetElement(baseRef) as Floor;
            if (baseFloor == null) { message = "Không phải Floor."; return Result.Failed; }

            TaskDialog.Show("Gộp Sàn — Bước 2/2",
                "Giữ Ctrl và click chọn các SÀN CẦN GỘP vào sàn trên.\n" +
                "⚠ Các sàn này sẽ bị XÓA sau khi gộp.\nNhấn Finish khi xong.");

            IList<Reference> otherRefs;
            try { otherRefs = uiDoc.Selection.PickObjects(ObjectType.Element, new FloorSelectionFilter(), "Chọn SÀN CẦN GỘP → Finish"); }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }

            if (otherRefs == null || otherRefs.Count == 0)
            { TaskDialog.Show("Thông báo", "Không có sàn nào được chọn để gộp."); return Result.Cancelled; }

            List<Floor> otherFloors = otherRefs
                .Select(r => doc.GetElement(r) as Floor)
                .Where(f => f != null && f.Id != baseFloor.Id)
                .GroupBy(f => f.Id.IntegerValue).Select(g => g.First()) // loại trùng nếu click 2 lần cùng 1 sàn
                .ToList();

            if (otherFloors.Count == 0)
            { TaskDialog.Show("Thông báo", "Không có sàn hợp lệ nào để gộp (khác sàn giữ ID)."); return Result.Cancelled; }

            // ---------- Kiểm tra chạm biên + tính biên gộp (KHÔNG đụng document, chỉ tính geometry) ----------
            // Sàn nào không chạm biên sẽ bị BỎ QUA (giữ nguyên, không xóa), không abort toàn bộ lệnh.
            //
            // QUAN TRỌNG: BooleanOperationsUtils.ExecuteBooleanOperation(Union) KHÔNG throw exception
            // khi 2 solid không chạm nhau — nó vẫn "thành công" và trả về 1 solid gồm nhiều khối rời rạc.
            // Vì vậy KHÔNG thể dùng try/catch quanh Union để xác định có chạm biên hay không (đây là bug
            // ở bản trước). Phải kiểm tra chạm biên độc lập bằng Curve.Intersect ở tầng 2D trước, chỉ
            // Union khi đã xác nhận chạm.
            List<Floor> mergedFloors = new List<Floor>();
            List<Floor> skippedFloors = new List<Floor>();
            IList<CurveLoop> mergedLoopsFlat;
            Solid accum;
            try
            {
                IList<CurveLoop> accumLoopsFlat = FlattenToZero(GetFloorProfile(doc, baseFloor));
                accum = BuildFlatSolid(accumLoopsFlat);

                List<Floor> pending = new List<Floor>(otherFloors);
                bool progress = true;
                while (progress && pending.Count > 0)
                {
                    progress = false;
                    foreach (Floor f in pending.ToList())
                    {
                        IList<CurveLoop> fLoopsFlat = FlattenToZero(GetFloorProfile(doc, f));

                        // Gatekeeper: chỉ coi là "chạm" khi có 1 đoạn biên trùng nhau kéo dài
                        // (Overlap/Equal/Subset/Superset), KHÔNG tính chạm góc-với-góc (chỉ 1 điểm).
                        if (!LoopsTouch(accumLoopsFlat, fLoopsFlat)) continue;

                        try
                        {
                            Solid next = BuildFlatSolid(fLoopsFlat);
                            Solid unioned = BooleanOperationsUtils.ExecuteBooleanOperation(
                                accum, next, BooleanOperationsType.Union);
                            accum = unioned;
                            accumLoopsFlat = GetTopFaceLoopsAtZeroZ(accum);
                            mergedFloors.Add(f);
                            pending.Remove(f);
                            progress = true;
                        }
                        catch (Exception)
                        {
                            // Curve check báo chạm nhưng Union solid vẫn fail (trường hợp hiếm, hình học biên).
                            // Để lại thử lượt sau; nếu không bao giờ thành công sẽ rơi vào skippedFloors.
                        }
                    }
                }
                skippedFloors = pending;

                if (mergedFloors.Count == 0)
                {
                    TaskDialog.Show("Thông báo",
                        "Không có sàn nào chạm biên với sàn giữ ID (hoặc với nhau). Không có gì để gộp.");
                    return Result.Cancelled;
                }

                mergedLoopsFlat = accumLoopsFlat;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Lỗi", $"Không tính được biên gộp.\n[{ex.GetType().Name}] {ex.Message}");
                return Result.Failed;
            }

            // ---------- Áp biên mới lên sàn giữ ID, rồi xóa các sàn đã gộp được — bọc atomic bằng TransactionGroup ----------
            var tg = new TransactionGroup(doc, "Gộp Sàn");
            try
            {
                tg.Start();

                ApplyMergedBoundary(doc, baseFloor, mergedLoopsFlat);

                using (var tx = new Transaction(doc, "Xóa các sàn đã gộp"))
                {
                    tx.Start();
                    foreach (Floor f in mergedFloors) doc.Delete(f.Id);
                    tx.Commit();
                }

                tg.Assimilate();
            }
            catch (Exception ex)
            {
                try { tg.RollBack(); } catch { }
                TaskDialog.Show("Lỗi", $"Gộp sàn thất bại, đã hoàn tác toàn bộ thao tác.\n[{ex.GetType().Name}] {ex.Message}");
                return Result.Failed;
            }

            string resultMsg = $"✅ Đã gộp {mergedFloors.Count} sàn vào Floor {baseFloor.Id.IntegerValue} (giữ nguyên Id, Type, Level).";
            if (skippedFloors.Count > 0)
                resultMsg += "\n\n⚠ Bỏ qua (không chạm biên, vẫn giữ nguyên):\n" +
                    string.Join(", ", skippedFloors.Select(f => f.Id.IntegerValue));
            TaskDialog.Show("Gộp Sàn — Hoàn tất", resultMsg);
            return Result.Succeeded;
        }

        /// <summary>
        /// Xóa toàn bộ đường biên (boundary) hiện tại của sàn giữ ID và vẽ lại theo mergedLoopsFlat
        /// (đang phẳng ở Z=0). Slope arrow của sàn giữ ID được giữ nguyên, không đụng tới.
        /// </summary>
        private void ApplyMergedBoundary(Document doc, Floor baseFloor, IList<CurveLoop> mergedLoopsFlat)
        {
            Sketch sketch = GetFloorSketch(doc, baseFloor);
            if (sketch == null)
                throw new InvalidOperationException("Không lấy được Sketch của sàn giữ ID.");

            SketchPlane sp = sketch.SketchPlane;
            double sketchZ = sp.GetPlane().Origin.Z;

            // Đưa loop gộp (đang ở Z=0) lên đúng cao độ mặt phẳng sketch của sàn giữ ID.
            IList<CurveLoop> mergedLoops = TranslateLoops(mergedLoopsFlat, new XYZ(0, 0, sketchZ));

            // Lưu ý: ModelCurve chỉ tồn tại ở tầng API, không phải type filter được ở tầng native.
            // Phải filter bằng CurveElement (lớp cha) rồi cast/loại xuống ModelCurve sau,
            // nếu không sẽ bị ArgumentException "exists in the API, but not in Revit's native object model".
            List<ModelCurve> allCurves = baseFloor.GetDependentElements(new ElementClassFilter(typeof(CurveElement)))
                .Select(id => doc.GetElement(id) as ModelCurve)
                .Where(mc => mc != null)
                .ToList();

            // Chỉ xóa các đường biên, KHÔNG đụng tới slope arrow (nếu có).
            List<ModelCurve> boundaryCurves = allCurves.Where(mc => !IsSlopeArrowCurve(mc)).ToList();

            var ses = new SketchEditScope(doc, "Mở rộng biên sàn (Merge)");
            bool started = false;
            bool committed = false;
            try
            {
                ses.Start(sketch.Id);
                started = true;

                using (var tx = new Transaction(doc, "Merge Floor Boundary"))
                {
                    tx.Start();
                    try
                    {
                        foreach (ModelCurve mc in boundaryCurves)
                            doc.Delete(mc.Id);
                        doc.Regenerate();

                        foreach (CurveLoop loop in mergedLoops)
                            foreach (Curve c in loop)
                                doc.Create.NewModelCurve(c, sp);
                        doc.Regenerate();

                        tx.Commit();
                    }
                    catch
                    {
                        if (tx.GetStatus() == TransactionStatus.Started)
                        {
                            try { tx.RollBack(); } catch { }
                        }
                        throw;
                    }
                }

                ses.Commit(new NoAbortFailureHandler());
                committed = true;
            }
            finally
            {
                if (started && !committed)
                {
                    try { ses.Cancel(); } catch { /* best-effort */ }
                }
            }
        }

        // ---------------- Geometry helpers ----------------

        /// <summary>
        /// Đưa CurveLoop về Z=0 (giả định profile 1 sàn nằm trên 1 mặt phẳng ngang duy nhất).
        /// </summary>
        private IList<CurveLoop> FlattenToZero(IList<CurveLoop> loops)
        {
            double z = loops[0].First().GetEndPoint(0).Z;
            return TranslateLoops(loops, new XYZ(0, 0, -z));
        }

        /// <summary>
        /// Dựng solid tạm (extrude profile 2D đã flatten sẵn lên TempSolidHeight) từ Z=0,
        /// dùng để Union thật (tính hình học gộp) sau khi đã xác nhận chạm biên bằng LoopsTouch.
        /// </summary>
        private Solid BuildFlatSolid(IList<CurveLoop> flatLoops)
        {
            return GeometryCreationUtilities.CreateExtrusionGeometry(flatLoops, XYZ.BasisZ, TempSolidHeight);
        }

        /// <summary>
        /// Kiểm tra 2 tập biên (đã flatten cùng Z) có chạm nhau dọc theo 1 đoạn (không chỉ 1 điểm góc)
        /// hay không, bằng Curve.Intersect ở tầng 2D. Đây là cách kiểm tra "chạm biên" đáng tin cậy —
        /// KHÔNG dựa vào việc Boolean Union solid có throw hay không (Union không throw cho solid rời rạc).
        /// </summary>
        private bool LoopsTouch(IList<CurveLoop> loopsA, IList<CurveLoop> loopsB)
        {
            foreach (CurveLoop la in loopsA)
                foreach (Curve ca in la)
                    foreach (CurveLoop lb in loopsB)
                        foreach (Curve cb in lb)
                            if (CurvesOverlap(ca, cb)) return true;
            return false;
        }

        private bool CurvesOverlap(Curve a, Curve b)
        {
            try
            {
                IntersectionResultArray results;
                SetComparisonResult cmp = a.Intersect(b, out results);
                // Chỉ tính là chạm nếu 2 đoạn biên trùng nhau kéo dài (1 đoạn),
                // không tính trường hợp chỉ giao nhau tại 1 điểm (chạm góc).
                return cmp == SetComparisonResult.Overlap
                    || cmp == SetComparisonResult.Equal
                    || cmp == SetComparisonResult.Subset
                    || cmp == SetComparisonResult.Superset;
            }
            catch
            {
                return false;
            }
        }

        private IList<CurveLoop> TranslateLoops(IList<CurveLoop> loops, XYZ offset)
        {
            Transform t = Transform.CreateTranslation(offset);
            var result = new List<CurveLoop>();
            foreach (CurveLoop loop in loops)
            {
                var newLoop = new CurveLoop();
                foreach (Curve c in loop) newLoop.Append(c.CreateTransformed(t));
                result.Add(newLoop);
            }
            return result;
        }

        /// <summary>
        /// Lấy các CurveLoop của mặt trên (normal +Z) của solid gộp, quy về Z=0 để đồng nhất
        /// với hệ tọa độ dùng trong BuildFlatSolid.
        /// </summary>
        private IList<CurveLoop> GetTopFaceLoopsAtZeroZ(Solid solid)
        {
            Face best = null;
            double bestZ = double.MinValue;

            foreach (Face f in solid.Faces)
            {
                XYZ n = f.ComputeNormal(new UV(0.5, 0.5));
                if (n.Z <= 0.9) continue;

                BoundingBoxUV bb = f.GetBoundingBox();
                XYZ p = f.Evaluate(new UV((bb.Min.U + bb.Max.U) / 2.0, (bb.Min.V + bb.Max.V) / 2.0));
                if (p.Z > bestZ) { bestZ = p.Z; best = f; }
            }

            if (best == null)
                throw new InvalidOperationException("Không tìm được mặt trên của solid gộp.");

            IList<CurveLoop> loops = best.GetEdgesAsCurveLoops().ToList();
            return TranslateLoops(loops, new XYZ(0, 0, -bestZ));
        }

        private IList<CurveLoop> GetFloorProfile(Document doc, Floor floor)
        {
            Sketch sketch = GetFloorSketch(doc, floor);
            if (sketch != null)
            {
                var loops = new List<CurveLoop>();
                foreach (CurveArray ca in sketch.Profile)
                {
                    var loop = new CurveLoop();
                    foreach (Curve c in ca) loop.Append(c);
                    if (loop.Count() > 0) loops.Add(loop);
                }
                if (loops.Count > 0) return loops;
            }

            var geomOpts = new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine };
            foreach (GeometryObject obj in floor.get_Geometry(geomOpts))
            {
                if (obj is Solid solid)
                    foreach (Face face in solid.Faces)
                        if (face.ComputeNormal(new UV(0.5, 0.5)).Z > 0.9)
                        {
                            var loops = face.GetEdgesAsCurveLoops().ToList();
                            if (loops.Count > 0) return loops;
                        }
            }
            throw new InvalidOperationException($"Không lấy được profile của sàn {floor.Id.IntegerValue}.");
        }

        private Sketch GetFloorSketch(Document doc, Floor floor)
        {
            try
            {
                var depIds = floor.GetDependentElements(new ElementClassFilter(typeof(Sketch)));
                if (depIds?.Count > 0) return doc.GetElement(depIds[0]) as Sketch;
            }
            catch { }
            try
            {
                var prop = typeof(Floor).GetProperty("SketchId",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                    ?? typeof(Floor).BaseType?.GetProperty("SketchId",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (prop != null)
                {
                    var skId = prop.GetValue(floor) as ElementId;
                    if (skId != null && skId != ElementId.InvalidElementId)
                        return doc.GetElement(skId) as Sketch;
                }
            }
            catch { }
            return null;
        }

        private bool IsSlopeArrowCurve(ModelCurve mc)
        {
            if (mc == null) return false;
            if (mc.get_Parameter(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET) != null) return true;
            if (mc.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT) != null) return true;
            return false;
        }
    }
}