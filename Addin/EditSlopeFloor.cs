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
        public int SpecifyValue { get; set; }  // 0 = Slope, 1 = Height at Tail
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

            SlopeArrowSnapshot snap = ReadSnapshotTTT(doc, srcFloor);
            if (snap == null)
            {
                TaskDialog.Show("Lỗi",
                    "Sàn chuẩn KHÔNG có Slope Arrow.\n" +
                    "Hãy vào Edit Floor → vẽ slope arrow thủ công trước.");
                return Result.Failed;
            }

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

            int edited = 0, recreated = 0, failed = 0;
            var errs = new List<string>();

            foreach (var r in tgtRefs)
            {
                Floor tgt = doc.GetElement(r) as Floor;
                if (tgt == null || tgt.Id == srcFloor.Id) continue;

                bool hasArrow = HasSlopeArrow(doc, tgt);

                try
                {
                    if (hasArrow)
                    {
                        EditExistingArrow(doc, tgt, snap);
                        edited++;
                    }
                    else
                    {
                        TaskDialogResult confirm = TaskDialog.Show(
                            "Cảnh báo",
                            $"Floor {tgt.Id.IntegerValue} chưa có Slope Arrow.\n\n" +
                            "⚠ Nếu tiếp tục, sàn này sẽ bị XÓA và TẠO MỚI " +
                            "(mất tag/dimension liên kết và ElementId thay đổi).\n\n" +
                            "Tiếp tục với sàn này?",
                            TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.Cancel);

                        if (confirm != TaskDialogResult.Yes)
                            continue;

                        using (var tx = new Transaction(doc, $"Recreate Floor With Slope {tgt.Id}"))
                        {
                            tx.Start();
                            tgt = RecreateFloorWithSlope(doc, tgt, snap);
                            tx.Commit();
                        }

                        EditExistingArrow(doc, tgt, snap);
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

            string resultMsg =
                $"✅ Edit trực tiếp:  {edited} sàn\n" +
                $"🔄 Tạo mới (recreate): {recreated} sàn";
            if (failed > 0)
                resultMsg += $"\n⚠ Lỗi: {failed} sàn\n" + string.Join("\n", errs);

            TaskDialog.Show("Sync Floor Slope — Hoàn tất", resultMsg);
            return Result.Succeeded;
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  EDIT ARROW ĐÃ CÓ
        //
        //  Vấn đề: nếu tail/head của arrow đang JOIN với boundary line của sketch,
        //  Revit tạo coincident constraint — SetGeometryCurve/LocationCurve không
        //  thể phá vỡ constraint đó.
        //
        //  Giải pháp: xóa arrow cũ và tạo arrow MỚI trong cùng SketchEditScope.
        //  Arrow mới không có constraint nào → đặt tự do ở bất kỳ đâu.
        // ═══════════════════════════════════════════════════════════════════════
        private void EditExistingArrow(Document doc, Floor floor, SlopeArrowSnapshot snap)
        {
            Line targetLine = BuildSlopeArrowLineForFloor(doc, floor, snap);

            Sketch floorSketch = GetFloorSketch(doc, floor);
            if (floorSketch == null)
                throw new InvalidOperationException("Không lấy được Sketch của sàn.");

            // Lấy ElementId của arrow cũ TRƯỚC khi vào SketchEditScope
            ModelCurve oldArrow = FindSlopeArrowTTT(doc, floor);
            if (oldArrow == null)
                throw new InvalidOperationException("Không tìm thấy slope arrow.");
            ElementId oldArrowId = oldArrow.Id;

            GraphicsStyle slopeStyle = GetSlopeArrowStyle(doc);

            var ses = new SketchEditScope(doc, "Replace Slope Arrow");
            try
            {
                ses.Start(floorSketch.Id);

                // Transaction 1: xóa arrow cũ
                using (var tx = new Transaction(doc, "Delete Old Arrow"))
                {
                    tx.Start();
                    doc.Delete(oldArrowId);
                    doc.Regenerate();
                    tx.Commit();
                }

                // Transaction 2: tạo arrow mới + set params
                using (var tx = new Transaction(doc, "Create New Arrow"))
                {
                    tx.Start();

                    ModelCurve newArrow = doc.Create.NewModelCurve(
                        targetLine, floorSketch.SketchPlane);

                    if (slopeStyle != null)
                        newArrow.LineStyle = slopeStyle;

                    doc.Regenerate();

                    SetArrowParams(doc, newArrow, snap);
                    doc.Regenerate();

                    tx.Commit();
                }

                ses.Commit(new NoAbortFailureHandler());
            }
            catch (Exception)
            {
                // Đảm bảo thoát khỏi SketchEditScope dù lỗi gì
                // để document không bị kẹt ở edit mode
                try { ses.Cancel(); } catch { }
                throw; // re-throw để caller biết lỗi
            }
        }

        /// <summary>
        /// Lấy GraphicsStyle "Slope Arrow" từ sub-category của Lines.
        /// </summary>
        private static GraphicsStyle GetSlopeArrowStyle(Document doc)
        {
            Category linesCat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
            if (linesCat == null) return null;
            foreach (Category sub in linesCat.SubCategories)
                if (sub.Name.IndexOf("Slope", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    sub.Name.IndexOf("Arrow", StringComparison.OrdinalIgnoreCase) >= 0)
                    return sub.GetGraphicsStyle(GraphicsStyleType.Projection);
            return null;
        }

        private Line BuildSlopeArrowLineForFloor(Document doc, Floor targetFloor, SlopeArrowSnapshot snap)
        {
            Level level = doc.GetElement(targetFloor.LevelId) as Level;
            double levelZ = level?.Elevation ?? 0.0;
            double heightOffset = targetFloor
                .get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)?.AsDouble() ?? 0.0;
            double z = levelZ + heightOffset;

            XYZ tail = new XYZ(snap.TailPoint.X, snap.TailPoint.Y, z);
            XYZ head = new XYZ(snap.HeadPoint.X, snap.HeadPoint.Y, z);

            if (tail.DistanceTo(head) < 1e-9)
                throw new InvalidOperationException("Slope arrow tail/head are too close.");

            return Line.CreateBound(tail, head);
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  RECREATE FLOOR
        // ═══════════════════════════════════════════════════════════════════════
        private Floor RecreateFloorWithSlope(Document doc, Floor oldFloor, SlopeArrowSnapshot snap)
        {
            IList<CurveLoop> profile = GetFloorProfile(doc, oldFloor);
            ElementId typeId = oldFloor.GetTypeId();
            ElementId levelId = oldFloor.LevelId;
            bool isStructural = oldFloor.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL)
                                     ?.AsInteger() == 1;

            var backup = BackupParams(oldFloor);
            Line slopeArrowLine = BuildSlopeArrowLineFromSnapshot(snap);
            double slope = snap.SlopeValue;

            doc.Delete(oldFloor.Id);

            Floor newFloor = Floor.Create(doc, profile, typeId, levelId,
                                          isStructural, slopeArrowLine, slope);
            RestoreParams(newFloor, backup);
            return newFloor;
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  SET ARROW PARAMS
        //  Specify: 0 = Slope, 1 = Height at Tail (theo Revit UI)
        //  Khi Specify = 1 (Height at Tail): chỉ set Height Offset at Tail + Level at Tail
        //                                    KHÔNG set Head vì Revit tính tự động từ Slope
        //  Khi Specify = 0 (Slope): set Slope value + Level at Tail + Height Offset at Tail
        // ═══════════════════════════════════════════════════════════════════════
        private void SetArrowParams(Document doc, ModelCurve arrow, SlopeArrowSnapshot snap)
        {
            // Set Specify trước để Revit unlock đúng các param phụ thuộc
            SetParam(arrow, "Specify", snap.SpecifyValue);
            doc.Regenerate();

            // Tail — luôn set dù Specify là gì
            SetParam(arrow, "Height Offset at Tail", snap.TailHeightOffset);
            var tailLvl = RemapLevel(doc, snap.TailLevelId, snap.TailLevelName);
            if (tailLvl != null) SetParam(arrow, "Level at Tail", tailLvl);

            if (snap.SpecifyValue == 0) // Slope
            {
                SetParam(arrow, "Slope", snap.SlopeValue);
            }
            else // Height at Tail (SpecifyValue == 1)
            {
                // Khi Specify = Height at Tail, Revit dùng Head để xác định hướng kết thúc
                // Head height offset điều chỉnh cao độ đầu kia
                SetParam(arrow, "Height Offset at Head", snap.HeadHeightOffset);
                var headLvl = RemapLevel(doc, snap.HeadLevelId, snap.HeadLevelName);
                if (headLvl != null) SetParam(arrow, "Level at Head", headLvl);
            }
        }

        // ═══════════════════════════════════════════════════════════════════════
        //  TTT
        // ═══════════════════════════════════════════════════════════════════════
        private SlopeArrowSnapshot ReadSnapshotTTT(Document doc, Floor floor)
        {
            ModelCurve arrow = FindSlopeArrowTTT(doc, floor);
            if (arrow == null) return null;

            Line line = arrow.GeometryCurve as Line;
            if (line == null) return null;

            XYZ tailPoint = line.GetEndPoint(0);
            XYZ headPoint = line.GetEndPoint(1);

            var snap = new SlopeArrowSnapshot
            {
                TailPoint = tailPoint,
                HeadPoint = headPoint,
                SpecifyValue = arrow.LookupParameter("Specify")?.AsInteger() ?? 0,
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

        private Line BuildSlopeArrowLineFromSnapshot(SlopeArrowSnapshot snap)
        {
            XYZ tail = snap.TailPoint;
            XYZ head = snap.HeadPoint;
            if (tail.DistanceTo(head) < 1e-9)
                throw new InvalidOperationException("Slope arrow tail/head are too close.");
            return Line.CreateBound(tail, head);
        }





        private ModelCurve FindSlopeArrowTTT(Document doc, Floor floor)
        {
            IList<ElementId> depIds = floor.GetDependentElements(null);
            ModelCurve result = null;
            double bestScore = double.MinValue;
            var debugLines = new List<string>();

            foreach (var id in depIds)
            {
                Element el = doc.GetElement(id);
                if (el == null) continue;
                string catName = el.Category?.Name ?? "no-cat";
                string elType = el.GetType().Name;
                ModelCurve mc = el as ModelCurve;
                bool isSlope = mc != null && IsSlopeArrowShaft(mc);
                double length = GetModelCurveLength(mc);
                double score = isSlope ? length : double.MinValue;
                if (mc != null && mc.LookupParameter("Height Offset at Tail") != null)
                    score += 1000000.0;

                debugLines.Add($"  Id={id.IntegerValue} | {elType} | cat={catName} | len={length:0.###} | IsSlopeArrow={isSlope}");

                if (isSlope && score > bestScore) { bestScore = score; result = mc; }
            }

            if (result == null)
            {
                string msg = $"Floor {floor.Id.IntegerValue}: {depIds.Count} dependent elements\n" +
                             string.Join("\n", debugLines.Take(30));
                TaskDialog.Show("DEBUG — Dependent Elements", msg);
            }

            return result;
        }

        private bool HasSlopeArrow(Document doc, Floor floor) =>
            FindSlopeArrowTTT(doc, floor) != null;

        private bool IsSlopeArrowShaft(ModelCurve mc)
        {
            if (mc == null) return false;
            if (mc.LookupParameter("Specify") != null) return true;
            if (mc.LookupParameter("Height Offset at Tail") != null) return true;
            return false;
        }

        private double GetModelCurveLength(ModelCurve mc)
        {
            try { return mc?.GeometryCurve?.Length ?? 0.0; }
            catch { return 0.0; }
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

    }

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