using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN

{
    // ═══════════════════════════════════════════════════════════════════════════
    //  SELECTION FILTER
    // ═══════════════════════════════════════════════════════════════════════════
    public class FloorSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is Floor;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  SLOPE ARROW SNAPSHOT
    // ═══════════════════════════════════════════════════════════════════════════
    internal class SlopeArrowSnapshot
    {
        public XYZ TailPoint { get; set; }
        public XYZ HeadPoint { get; set; }
        public XYZ TailOffsetFromFloorMin { get; set; }
        public XYZ HeadOffsetFromFloorMin { get; set; }
        public UV TailRatioInFloor { get; set; }
        public UV HeadRatioInFloor { get; set; }
        public int SpecifyValue { get; set; }  // 0 = Slope, 1 = Height at Head
        public double TailHeightOffset { get; set; }
        public double HeadHeightOffset { get; set; }
        public double SlopeValue { get; set; }  // rise/run
        public ElementId TailLevelId { get; set; }
        public ElementId HeadLevelId { get; set; }
        public string TailLevelName { get; set; }
        public string HeadLevelName { get; set; }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  MAIN COMMAND
    // ═══════════════════════════════════════════════════════════════════════════
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class SyncFloorSlopeCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;

            // ── Bước 1: Pick sàn chuẩn ───────────────────────────────────────
            TaskDialog.Show("Sync Floor Slope — Bước 1/2",
                "Click chọn SÀN CHUẨN (đã có slope arrow đúng).");

            Reference srcRef;
            try
            {
                srcRef = uiDoc.Selection.PickObject(ObjectType.Element,
                    new FloorSelectionFilter(), "Chọn SÀN CHUẨN");
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }

            Floor srcFloor = doc.GetElement(srcRef) as Floor;
            if (srcFloor == null) { message = "Không phải Floor."; return Result.Failed; }

            // Đọc slope arrow từ sàn chuẩn bằng TTT
            SlopeArrowSnapshot snap = ReadSnapshotTTT(doc, srcFloor);
            if (snap == null)
            {
                TaskDialog.Show("Lỗi",
                    "Sàn chuẩn KHÔNG có Slope Arrow.\n" +
                    "Hãy vào Edit Floor → vẽ slope arrow thủ công trước.");
                return Result.Failed;
            }

            // Debug: xác nhận snapshot đọc được từ sàn chuẩn
            TaskDialog.Show("DEBUG — Snapshot sàn chuẩn",
                $"TailPoint: {snap.TailPoint?.ToString() ?? "null"}\n" +
                $"HeadPoint: {snap.HeadPoint?.ToString() ?? "null"}\n" +
                $"TailOffset: {snap.TailOffsetFromFloorMin?.ToString() ?? "null"}\n" +
                $"HeadOffset: {snap.HeadOffsetFromFloorMin?.ToString() ?? "null"}\n" +
                $"TailRatio: {FormatUV(snap.TailRatioInFloor)}\n" +
                $"HeadRatio: {FormatUV(snap.HeadRatioInFloor)}\n" +
                $"Specify: {snap.SpecifyValue} (0=Slope, 1=HeightAtHead)\n" +
                $"SlopeValue: {snap.SlopeValue}\n" +
                $"TailHeightOffset: {snap.TailHeightOffset}\n" +
                $"HeadHeightOffset: {snap.HeadHeightOffset}\n" +
                $"TailLevel: {snap.TailLevelName ?? "null"}\n" +
                $"HeadLevel: {snap.HeadLevelName ?? "null"}");

            // ── Bước 2: Pick nhiều sàn đích ──────────────────────────────────
            TaskDialog.Show("Sync Floor Slope — Bước 2/2",
                "Giữ Ctrl và click chọn các SÀN ĐÍCH cần đồng bộ.\nNhấn Finish khi xong.");

            IList<Reference> tgtRefs;
            try
            {
                tgtRefs = uiDoc.Selection.PickObjects(ObjectType.Element,
                    new FloorSelectionFilter(), "Chọn SÀN ĐÍCH → Finish");
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }

            if (tgtRefs == null || tgtRefs.Count == 0)
            { TaskDialog.Show("Thông báo", "Không có sàn đích nào được chọn."); return Result.Cancelled; }

            // ── Bước 3: Xử lý từng sàn đích ──────────────────────────────────
            int edited = 0, recreated = 0, failed = 0;
            var errs = new List<string>();

            foreach (var r in tgtRefs)
            {
                Floor tgt = doc.GetElement(r) as Floor;
                if (tgt == null || tgt.Id == srcFloor.Id) continue;

                // Kiểm tra sàn đích đã có slope arrow chưa (dùng TTT)
                bool hasArrow = HasSlopeArrow(doc, tgt);

                // Debug từng sàn
                TaskDialog.Show($"DEBUG — Floor {tgt.Id.IntegerValue}",
                    $"FloorType: {doc.GetElement(tgt.GetTypeId())?.Name ?? "null"}\n" +
                    $"Level: {(doc.GetElement(tgt.LevelId) as Level)?.Name ?? "null"}\n" +
                    $"HasSlopeArrow: {hasArrow}\n" +
                    $"Action: {(hasArrow ? "Edit trực tiếp" : "Xóa & Recreate")}");

                try
                {
                    if (hasArrow)
                    {
                        // ── CÓ arrow: edit trực tiếp trong Transaction ────────
                        using (var tx = new Transaction(doc, $"Edit Slope Arrow Floor {tgt.Id}"))
                        {
                            tx.Start();
                            EditExistingArrow(doc, tgt, snap);
                            tx.Commit();
                        }
                        edited++;
                    }
                    else
                    {
                        // ── CHƯA có arrow: xóa & recreate với Floor.Create() ──
                        using (var tx = new Transaction(doc, $"Recreate Floor With Slope {tgt.Id}"))
                        {
                            tx.Start();
                            tgt = RecreateFloorWithSlope(doc, tgt, snap);
                            tx.Commit();
                        }

                        // Set thêm Height Offset / Level params sau recreate
                        // (Floor.Create chỉ nhận slope dạng rise/run,
                        //  Height Offset cần set riêng sau đó)
                        using (var tx2 = new Transaction(doc, $"Set Slope Params Floor {tgt.Id}"))
                        {
                            tx2.Start();
                            ApplyPostParams(doc, tgt, snap);
                            tx2.Commit();
                        }
                        recreated++;
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    string debugInfo = $"Floor {tgt?.Id?.IntegerValue}\n" +
                        $"HasArrow: {hasArrow}\n" +
                        $"[{ex.GetType().Name}] {ex.Message}\n" +
                        $"@ {(ex.StackTrace ?? "").Split('\n').FirstOrDefault()?.Trim()}";
                    errs.Add(debugInfo);
                }
            }

            // ── Kết quả ───────────────────────────────────────────────────────
            string resultMsg =
                $"✅ Edit trực tiếp:  {edited} sàn\n" +
                $"🔄 Tạo mới (recreate): {recreated} sàn";
            if (failed > 0)
                resultMsg += $"\n⚠ Lỗi: {failed} sàn\n" + string.Join("\n", errs);

            TaskDialog.Show("Sync Floor Slope — Hoàn tất", resultMsg);
            return Result.Succeeded;
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  EDIT ARROW ĐÃ CÓ — chỉ update geometry + params
        //  Revit cho phép edit ModelCurve của slope arrow trực tiếp
        //  ngoài SketchEditScope khi đã biết ElementId (qua TTT)
        // ═══════════════════════════════════════════════════════════════════════
        private void EditExistingArrow(Document doc, Floor floor, SlopeArrowSnapshot snap)
        {
            ModelCurve arrow = FindSlopeArrowTTT(doc, floor);
            if (arrow == null)
                throw new InvalidOperationException("Không tìm thấy slope arrow để edit.");

            // Giữ Z của sàn đích
            Line curLine = arrow.GeometryCurve as Line;
            double z = curLine?.GetEndPoint(0).Z ?? 0;

            Line targetLine = BuildSlopeArrowLineForFloor(doc, floor, snap, z);

            // Update geometry đường mũi tên
            arrow.SetGeometryCurve(targetLine, false);

            // Update tất cả parameters
            SetArrowParams(doc, arrow, snap);
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  RECREATE FLOOR — xóa sàn cũ, tạo lại với slope arrow
        //  Dùng Floor.Create(doc, profile, typeId, levelId, isStruct, slopeArrow, slope)
        //  API chính thức từ Revit 2022+
        // ═══════════════════════════════════════════════════════════════════════
        private Floor RecreateFloorWithSlope(Document doc, Floor oldFloor, SlopeArrowSnapshot snap)
        {
            // Đọc thông tin floor cũ
            IList<CurveLoop> profile = GetFloorProfile(doc, oldFloor);
            ElementId typeId = oldFloor.GetTypeId();
            ElementId levelId = oldFloor.LevelId;
            bool isStructural = oldFloor.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL)
                                     ?.AsInteger() == 1;

            // Backup params cần giữ lại
            var backup = BackupParams(oldFloor);

            // Floor.Create requires a horizontal slope arrow. XY is remapped
            // from the source floor footprint to this target floor footprint.
            Line slopeArrowLine = BuildSlopeArrowLineForFloor(doc, oldFloor, snap, 0);

            // slope = rise/run (dương = dốc từ tail lên head)
            double slope = snap.SlopeValue;

            // Xóa sàn cũ
            doc.Delete(oldFloor.Id);

            // Tạo sàn mới với slope arrow
            Floor newFloor = Floor.Create(doc, profile, typeId, levelId,
                                          isStructural, slopeArrowLine, slope);

            // Restore params
            RestoreParams(newFloor, backup);

            return newFloor;
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  SET PARAMS SAU KHI RECREATE
        //  Floor.Create chỉ nhận slope (rise/run).
        //  Height Offset at Tail/Head và Level at Tail/Head cần set riêng
        //  lên ModelCurve slope arrow của floor mới (tìm bằng TTT).
        // ═══════════════════════════════════════════════════════════════════════
        private void ApplyPostParams(Document doc, Floor newFloor, SlopeArrowSnapshot snap)
        {
            ModelCurve arrow = FindSlopeArrowTTT(doc, newFloor);
            if (arrow == null) return;
            SetArrowParams(doc, arrow, snap);
        }

        private void SetArrowParams(Document doc, ModelCurve arrow, SlopeArrowSnapshot snap)
        {
            SetParam(arrow, "Specify", snap.SpecifyValue);
            SetParam(arrow, "Height Offset at Tail", snap.TailHeightOffset);

            var tailLvl = RemapLevel(doc, snap.TailLevelId, snap.TailLevelName);
            if (tailLvl != null) SetParam(arrow, "Level at Tail", tailLvl);

            if (snap.SpecifyValue == 0) // Slope
            {
                SetParam(arrow, "Slope", snap.SlopeValue);
            }
            else // Height at Head
            {
                SetParam(arrow, "Height Offset at Head", snap.HeadHeightOffset);
                var headLvl = RemapLevel(doc, snap.HeadLevelId, snap.HeadLevelName);
                if (headLvl != null) SetParam(arrow, "Level at Head", headLvl);
            }
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  TTT — Temporary Transaction Trick
        //  doc.Delete(floor.Id) → trả về list element bị xóa kèm
        //  → tìm slope arrow trong đó → RollBack (không xóa thật)
        // ═══════════════════════════════════════════════════════════════════════
        private SlopeArrowSnapshot ReadSnapshotTTT(Document doc, Floor floor)
        {
            ModelCurve arrow = FindSlopeArrowTTT(doc, floor);
            if (arrow == null) return null;

            Line line = arrow.GeometryCurve as Line;
            if (line == null) return null;

            FloorPlanBounds bounds = GetFloorPlanBounds(doc, floor);
            var snap = new SlopeArrowSnapshot
            {
                TailPoint = line.GetEndPoint(0),
                HeadPoint = line.GetEndPoint(1),
                TailOffsetFromFloorMin = GetOffsetFromFloorMin(line.GetEndPoint(0), bounds),
                HeadOffsetFromFloorMin = GetOffsetFromFloorMin(line.GetEndPoint(1), bounds),
                TailRatioInFloor = GetRatioInFloor(line.GetEndPoint(0), bounds),
                HeadRatioInFloor = GetRatioInFloor(line.GetEndPoint(1), bounds),
                SpecifyValue = arrow.LookupParameter("Specify")?.AsInteger() ?? 1,
                TailHeightOffset = arrow.LookupParameter("Height Offset at Tail")?.AsDouble() ?? 0,
                HeadHeightOffset = arrow.LookupParameter("Height Offset at Head")?.AsDouble() ?? 0,
                SlopeValue = arrow.LookupParameter("Slope")?.AsDouble() ?? 0,
            };

            var pTail = arrow.LookupParameter("Level at Tail");
            if (pTail?.AsElementId() is ElementId tid && tid != ElementId.InvalidElementId)
            { snap.TailLevelId = tid; snap.TailLevelName = (doc.GetElement(tid) as Level)?.Name; }

            var pHead = arrow.LookupParameter("Level at Head");
            if (pHead?.AsElementId() is ElementId hid && hid != ElementId.InvalidElementId)
            { snap.HeadLevelId = hid; snap.HeadLevelName = (doc.GetElement(hid) as Level)?.Name; }

            return snap;
        }

        private Line BuildSlopeArrowLineForFloor(Document doc, Floor floor, SlopeArrowSnapshot snap, double z)
        {
            FloorPlanBounds bounds = GetFloorPlanBounds(doc, floor);
            XYZ tail = PointFromFloorRatio(bounds, snap.TailRatioInFloor, z);
            XYZ head = PointFromFloorRatio(bounds, snap.HeadRatioInFloor, z);

            if (tail.DistanceTo(head) < 1e-9)
                throw new InvalidOperationException("Slope arrow tail/head are too close after coordinate remap.");

            return Line.CreateBound(tail, head);
        }

        private static XYZ GetOffsetFromFloorMin(XYZ point, FloorPlanBounds bounds)
        {
            return new XYZ(point.X - bounds.MinX, point.Y - bounds.MinY, 0);
        }

        private static XYZ PointFromFloorMin(FloorPlanBounds bounds, XYZ offset, double z)
        {
            return new XYZ(bounds.MinX + offset.X, bounds.MinY + offset.Y, z);
        }

        private static UV GetRatioInFloor(XYZ point, FloorPlanBounds bounds)
        {
            double u = bounds.Width > 1e-9 ? (point.X - bounds.MinX) / bounds.Width : 0;
            double v = bounds.Height > 1e-9 ? (point.Y - bounds.MinY) / bounds.Height : 0;
            return new UV(u, v);
        }

        private static XYZ PointFromFloorRatio(FloorPlanBounds bounds, UV ratio, double z)
        {
            return new XYZ(
                bounds.MinX + ratio.U * bounds.Width,
                bounds.MinY + ratio.V * bounds.Height,
                z);
        }

        private FloorPlanBounds GetFloorPlanBounds(Document doc, Floor floor)
        {
            try
            {
                IList<CurveLoop> profile = GetFloorProfile(doc, floor);
                double minX = double.MaxValue;
                double minY = double.MaxValue;
                double maxX = double.MinValue;
                double maxY = double.MinValue;

                foreach (CurveLoop loop in profile)
                {
                    foreach (Curve curve in loop)
                    {
                        foreach (XYZ point in curve.Tessellate())
                        {
                            minX = Math.Min(minX, point.X);
                            minY = Math.Min(minY, point.Y);
                            maxX = Math.Max(maxX, point.X);
                            maxY = Math.Max(maxY, point.Y);
                        }
                    }
                }

                if (minX < double.MaxValue && minY < double.MaxValue &&
                    maxX > double.MinValue && maxY > double.MinValue)
                    return new FloorPlanBounds(minX, minY, maxX, maxY);
            }
            catch
            {
                // Fallback below uses the element bounding box when profile extraction is unavailable.
            }

            BoundingBoxXYZ bbox = floor.get_BoundingBox(null);
            if (bbox == null)
                throw new InvalidOperationException("Không lấy được bounds của sàn để remap slope arrow.");

            return new FloorPlanBounds(bbox.Min.X, bbox.Min.Y, bbox.Max.X, bbox.Max.Y);
        }

        private ModelCurve FindSlopeArrowTTT(Document doc, Floor floor)
        {
            // Lấy tất cả dependent elements TRƯỚC khi xóa
            // vì sau doc.Delete() thì doc.GetElement() trả về null
            var candidates = new List<(ElementId id, string elType, string catName, ModelCurve mc)>();

            IList<ElementId> depIds = floor.GetDependentElements(null);
            foreach (var id in depIds)
            {
                Element el = doc.GetElement(id);
                if (el == null) continue;
                string catName = el.Category?.Name ?? "no-cat";
                string elType = el.GetType().Name;
                ModelCurve mc = el as ModelCurve;
                candidates.Add((id, elType, catName, mc));
            }

            // Tìm slope arrow trong danh sách dependent elements
            ModelCurve result = null;
            var debugLines = new List<string>();

            foreach (var (id, elType, catName, mc) in candidates)
            {
                bool isSlope = mc != null && IsSlopeArrow(mc);
                debugLines.Add($"  Id={id.IntegerValue} | {elType} | cat={catName} | IsSlopeArrow={isSlope}");
                if (isSlope && result == null) result = mc;
            }

            // Hiển thị debug nếu không tìm thấy
            if (result == null)
            {
                string msg = $"Floor {floor.Id.IntegerValue}: {candidates.Count} dependent elements\n" +
                             string.Join("\n", debugLines.Take(30));
                TaskDialog.Show("DEBUG — Dependent Elements", msg);
            }

            return result;
        }

        private bool HasSlopeArrow(Document doc, Floor floor) =>
            FindSlopeArrowTTT(doc, floor) != null;

        private bool IsSlopeArrow(ModelCurve mc)
        {
            if (mc == null) return false;
            string cat = mc.Category?.Name?.ToLower() ?? "";
            if (cat.Contains("slope") || cat.Contains("arrow")) return true;
            if (mc.LookupParameter("Height Offset at Tail") != null) return true;
            if (mc.LookupParameter("Slope") != null && mc.LookupParameter("Specify") != null) return true;
            return false;
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  LẤY PROFILE (CurveLoop) CỦA FLOOR
        // ═══════════════════════════════════════════════════════════════════════
        private IList<CurveLoop> GetFloorProfile(Document doc, Floor floor)
        {
            // Cách 1: từ Sketch (chính xác nhất)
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

            // Cách 2: từ top face geometry (fallback)
            var geomOpts = new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine };
            foreach (GeometryObject obj in floor.get_Geometry(geomOpts))
            {
                if (obj is Solid solid)
                {
                    foreach (Face face in solid.Faces)
                    {
                        if (face.ComputeNormal(new UV(0.5, 0.5)).Z > 0.9)
                        {
                            var loops = face.GetEdgesAsCurveLoops().ToList();
                            if (loops.Count > 0) return loops;
                        }
                    }
                }
            }
            throw new InvalidOperationException("Không lấy được profile của sàn.");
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

        // ═══════════════════════════════════════════════════════════════════════
        //  BACKUP / RESTORE PARAMS
        // ═══════════════════════════════════════════════════════════════════════
        private static readonly BuiltInParameter[] BackupBIPs =
        {
            BuiltInParameter.ALL_MODEL_MARK,
            BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS,
        };

        private Dictionary<BuiltInParameter, object> BackupParams(Element el)
        {
            var dict = new Dictionary<BuiltInParameter, object>();
            foreach (var bip in BackupBIPs)
            {
                var p = el.get_Parameter(bip);
                if (p == null || p.IsReadOnly) continue;
                switch (p.StorageType)
                {
                    case StorageType.Double: dict[bip] = p.AsDouble(); break;
                    case StorageType.Integer: dict[bip] = p.AsInteger(); break;
                    case StorageType.String: dict[bip] = p.AsString(); break;
                    case StorageType.ElementId: dict[bip] = p.AsElementId(); break;
                }
            }
            return dict;
        }

        private void RestoreParams(Element el, Dictionary<BuiltInParameter, object> dict)
        {
            foreach (var kv in dict)
            {
                var p = el.get_Parameter(kv.Key);
                if (p == null || p.IsReadOnly) continue;
                switch (kv.Value)
                {
                    case double d: p.Set(d); break;
                    case int i: p.Set(i); break;
                    case string s: p.Set(s); break;
                    case ElementId id: p.Set(id); break;
                }
            }
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  HELPERS
        // ═══════════════════════════════════════════════════════════════════════
        private static void SetParam(Element el, string name, double value)
        { var p = el.LookupParameter(name); if (p != null && !p.IsReadOnly) p.Set(value); }

        private static void SetParam(Element el, string name, int value)
        { var p = el.LookupParameter(name); if (p != null && !p.IsReadOnly) p.Set(value); }

        private static void SetParam(Element el, string name, ElementId value)
        {
            if (value == null || value == ElementId.InvalidElementId) return;
            var p = el.LookupParameter(name); if (p != null && !p.IsReadOnly) p.Set(value);
        }

        private static ElementId RemapLevel(Document doc, ElementId id, string name)
        {
            if (id != null && id != ElementId.InvalidElementId && doc.GetElement(id) is Level) return id;
            if (!string.IsNullOrEmpty(name))
                return new FilteredElementCollector(doc).OfClass(typeof(Level))
                    .Cast<Level>().FirstOrDefault(l => l.Name == name)?.Id;
            return null;
        }

        private static string FormatUV(UV uv)
        {
            if (uv == null) return "null";
            return $"({uv.U:0.####}, {uv.V:0.####})";
        }

        private class FloorPlanBounds
        {
            public FloorPlanBounds(double minX, double minY, double maxX, double maxY)
            {
                MinX = minX;
                MinY = minY;
                MaxX = maxX;
                MaxY = maxY;
            }

            public double MinX { get; }

            public double MinY { get; }

            public double MaxX { get; }

            public double MaxY { get; }

            public double Width => MaxX - MinX;

            public double Height => MaxY - MinY;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  FAILURE HANDLER
    // ═══════════════════════════════════════════════════════════════════════════
    internal class NoAbortFailureHandler : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            foreach (var f in a.GetFailureMessages())
                if (f.GetSeverity() == FailureSeverity.Warning)
                    a.DeleteWarning(f);
            return FailureProcessingResult.Continue;
        }
    }
}
