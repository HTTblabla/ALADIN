using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    public class FloorSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is Floor;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    internal class SlopeArrowSnapshot
    {
        public XYZ TailPoint { get; set; }
        public XYZ HeadPoint { get; set; }
        public int SpecifyValue { get; set; }  // 0 = Height at Tail (and Head), != 0 = Slope
        public double TailHeightOffset { get; set; }
        public double HeadHeightOffset { get; set; }
        public double SlopeValue { get; set; }
        public ElementId TailLevelId { get; set; }
        public ElementId HeadLevelId { get; set; }
        public string TailLevelName { get; set; }
        public string HeadLevelName { get; set; }
    }

    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class SyncFloorSlopeCommand : IExternalCommand
    {
        private const double ShiftDistanceFeet = 100.0 / 304.8;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;

            TaskDialog.Show("Sync Floor Slope — Bước 1/2",
                "Click chọn SÀN CHUẨN (đã có slope arrow đúng).");

            Reference srcRef;
            try { srcRef = uiDoc.Selection.PickObject(ObjectType.Element, new FloorSelectionFilter(), "Chọn SÀN CHUẨN"); }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }

            Floor srcFloor = doc.GetElement(srcRef) as Floor;
            if (srcFloor == null) { message = "Không phải Floor."; return Result.Failed; }

            SlopeArrowSnapshot snap = ReadSnapshotTTT(doc, srcFloor);
            if (snap == null)
            {
                TaskDialog.Show("Lỗi", "Sàn chuẩn KHÔNG có Slope Arrow.\nHãy vào Edit Floor → vẽ slope arrow thủ công trước.");
                return Result.Failed;
            }

            TaskDialog.Show("Sync Floor Slope — Bước 2/2",
                "Giữ Ctrl và click chọn các SÀN ĐÍCH cần đồng bộ.\nNhấn Finish khi xong.");

            IList<Reference> tgtRefs;
            try { tgtRefs = uiDoc.Selection.PickObjects(ObjectType.Element, new FloorSelectionFilter(), "Chọn SÀN ĐÍCH → Finish"); }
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
                        EditExistingArrow(doc, tgt, snap);
                        edited++;
                    }
                    else
                    {
                        TaskDialogResult confirm = TaskDialog.Show("Cảnh báo",
                            $"Floor {tgt.Id.IntegerValue} chưa có Slope Arrow.\n\n" +
                            "⚠ Nếu tiếp tục, sàn này sẽ bị XÓA và TẠO MỚI " +
                            "(mất tag/dimension liên kết và ElementId thay đổi).\n\nTiếp tục?",
                            TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.Cancel);
                        if (confirm != TaskDialogResult.Yes) continue;

                        using (var tx = new Transaction(doc, $"Recreate Floor With Slope {tgt.Id}"))
                        {
                            tx.Start();

                            FailureHandlingOptions failureOptions = tx.GetFailureHandlingOptions();
                            failureOptions.SetForcedModalHandling(true);
                            failureOptions.SetDelayedMiniWarnings(false);
                            tx.SetFailureHandlingOptions(failureOptions);

                            tgt = RecreateFloorWithSlope(doc, tgt, snap);
                            TransactionStatus status = tx.Commit();
                            if (status != TransactionStatus.Committed)
                            {
                                throw new InvalidOperationException(
                                    $"Recreate Floor transaction ended with status {status}.");
                            }
                        }
                        EditExistingArrow(doc, tgt, snap);
                        EditExistingArrow(doc, tgt, snap);
                        recreated++;
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    errs.Add($"Floor {tgt?.Id?.IntegerValue}\nHasArrow: {hasArrow}\n" +
                        $"[{ex.GetType().Name}] {ex.Message}\n" +
                        $"@ {(ex.StackTrace ?? "").Split('\n').FirstOrDefault()?.Trim()}");

                    // Do not start another SketchEditScope if the previous one could
                    // not be closed. Every following floor would fail for the same reason.
                    if (ex is SketchScopeCleanupException)
                    {
                        errs.Add("Batch stopped because the previous SketchEditScope could not be closed.");
                        break;
                    }
                }
            }

            string resultMsg = $"✅ Edit trực tiếp:  {edited} sàn\n🔄 Tạo mới (recreate): {recreated} sàn";
            if (failed > 0) resultMsg += $"\n⚠ Lỗi: {failed} sàn\n" + string.Join("\n", errs);
            TaskDialog.Show("Sync Floor Slope — Hoàn tất", resultMsg);
            return Result.Succeeded;
        }

        private void EditExistingArrow(Document doc, Floor floor, SlopeArrowSnapshot snap)
        {
            Line targetLine = BuildSlopeArrowLineForFloor(doc, floor, snap);

            Sketch floorSketch = GetFloorSketch(doc, floor);
            if (floorSketch == null)
                throw new InvalidOperationException("Không lấy được Sketch của sàn.");

            ModelCurve arrow = FindSlopeArrowTTT(doc, floor);
            if (arrow == null)
                throw new InvalidOperationException("Không tìm thấy slope arrow.");

            IList<CurveLoop> boundaryLoops = GetFloorProfile(doc, floor);
            XYZ center = GetFloorCenter(floor);

            var ses = new SketchEditScope(doc, "Edit Slope Arrow");
            bool started = false;
            bool committed = false;

            try
            {
                ses.Start(floorSketch.Id);
                started = true;

                using (var tx = new Transaction(doc, "Move Slope Arrow"))
                {
                    tx.Start();

                    // Keep Revit's failure dialog modal so the batch does not move on
                    // until the user has resolved or cancelled the current floor.
                    FailureHandlingOptions failureOptions = tx.GetFailureHandlingOptions();
                    failureOptions.SetForcedModalHandling(true);
                    failureOptions.SetDelayedMiniWarnings(false);
                    tx.SetFailureHandlingOptions(failureOptions);

                    try
                    {
                        Line curLine = arrow.GeometryCurve as Line;
                        if (curLine != null)
                        {
                            XYZ curTail = curLine.GetEndPoint(0);
                            XYZ curHead = curLine.GetEndPoint(1);

                            bool tailOnBoundary = IsPointOnBoundary(curTail, boundaryLoops);
                            bool headOnBoundary = IsPointOnBoundary(curHead, boundaryLoops);

                            if (tailOnBoundary || headOnBoundary)
                            {
                                XYZ shiftedTail = curTail;
                                XYZ shiftedHead = curHead;

                                const int maxIter = 20;

                                if (tailOnBoundary)
                                {
                                    int guard = 0;
                                    while (IsPointOnBoundary(shiftedTail, boundaryLoops) && guard++ < maxIter)
                                        shiftedTail = ShiftTowardCenter(shiftedTail, center, ShiftDistanceFeet);
                                }

                                if (headOnBoundary)
                                {
                                    int guard = 0;
                                    while (IsPointOnBoundary(shiftedHead, boundaryLoops) && guard++ < maxIter)
                                        shiftedHead = ShiftTowardCenter(shiftedHead, center, ShiftDistanceFeet);
                                }

                                if (shiftedTail.DistanceTo(shiftedHead) > 1e-6)
                                {
                                    Line tempLine = Line.CreateBound(shiftedTail, shiftedHead);
                                    SetArrowGeometry(arrow, tempLine);
                                    doc.Regenerate();
                                }
                            }
                        }

                        SetArrowGeometry(arrow, targetLine);
                        doc.Regenerate();

                        SetArrowParams(doc, arrow, snap);
                        doc.Regenerate();

                        TransactionStatus status = tx.Commit();
                        if (status != TransactionStatus.Committed)
                        {
                            throw new InvalidOperationException(
                                $"Move Slope Arrow transaction ended with status {status}.");
                        }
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

                // Let Revit show its native warning/error dialog. For non-ignorable
                // Spot Dimension failures, the user can delete the invalid annotation
                // or cancel before this command proceeds to the next floor.
                ses.Commit(new ShowRevitFailureHandler());

                if (ses.IsActive)
                    throw new InvalidOperationException("SketchEditScope remained active after Commit.");

                committed = true;
            }
            finally
            {
                if (started && !committed && ses.IsActive)
                {
                    try
                    {
                        ses.Cancel();
                    }
                    catch (Exception cleanupEx)
                    {
                        throw new SketchScopeCleanupException(
                            "Could not cancel the active SketchEditScope.", cleanupEx);
                    }

                    if (ses.IsActive)
                    {
                        throw new SketchScopeCleanupException(
                            "SketchEditScope is still active after Cancel.");
                    }
                }
            }
        }

        private static void SetArrowGeometry(ModelCurve arrow, Line line)
        {
            LocationCurve loc = arrow.Location as LocationCurve;
            if (loc != null)
            {
                try { loc.Curve = line; return; } catch { }
            }
            arrow.SetGeometryCurve(line, false);
        }

        private static bool IsPointOnBoundary(XYZ point, IList<CurveLoop> loops)
        {
            const double tol = 1.0 / 304.8;
            XYZ pointFlat = new XYZ(point.X, point.Y, 0);

            foreach (CurveLoop loop in loops)
            {
                foreach (Curve curve in loop)
                {
                    try
                    {
                        IntersectionResult result = curve.Project(pointFlat);
                        if (result != null && result.Distance < tol)
                            return true;
                    }
                    catch { }

                    XYZ p0 = new XYZ(curve.GetEndPoint(0).X, curve.GetEndPoint(0).Y, 0);
                    XYZ p1 = new XYZ(curve.GetEndPoint(1).X, curve.GetEndPoint(1).Y, 0);
                    if (pointFlat.DistanceTo(p0) < tol || pointFlat.DistanceTo(p1) < tol)
                        return true;
                }
            }
            return false;
        }

        private static XYZ ShiftTowardCenter(XYZ point, XYZ center, double distance)
        {
            XYZ dir = new XYZ(center.X - point.X, center.Y - point.Y, 0);
            double len = dir.GetLength();
            if (len < 1e-9) return point;
            dir = dir.Normalize();
            return new XYZ(point.X + dir.X * distance,
                           point.Y + dir.Y * distance,
                           point.Z);
        }

        private static XYZ GetFloorCenter(Floor floor)
        {
            BoundingBoxXYZ bbox = floor.get_BoundingBox(null);
            if (bbox != null)
                return new XYZ(
                    (bbox.Min.X + bbox.Max.X) / 2.0,
                    (bbox.Min.Y + bbox.Max.Y) / 2.0,
                    bbox.Min.Z);
            return XYZ.Zero;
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

        private Floor RecreateFloorWithSlope(Document doc, Floor oldFloor, SlopeArrowSnapshot snap)
        {
            IList<CurveLoop> profile = GetFloorProfile(doc, oldFloor);
            ElementId typeId = oldFloor.GetTypeId();
            ElementId levelId = oldFloor.LevelId;
            bool isStructural = oldFloor.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL)
                                     ?.AsInteger() == 1;
            var backup = BackupParams(oldFloor);

            XYZ tail = new XYZ(snap.TailPoint.X, snap.TailPoint.Y, 0);
            XYZ head = new XYZ(snap.HeadPoint.X, snap.HeadPoint.Y, 0);
            Line slopeArrowLine = Line.CreateBound(tail, head);

            doc.Delete(oldFloor.Id);
            Floor newFloor = Floor.Create(doc, profile, typeId, levelId,
                                          isStructural, slopeArrowLine, snap.SlopeValue);
            RestoreParams(newFloor, backup);
            return newFloor;
        }

        // Specify (SPECIFY_SLOPE_OR_OFFSET): 0 = Slope, 1 = Height at Tail
        private void SetArrowParams(Document doc, ModelCurve arrow, SlopeArrowSnapshot snap)
        {
            // Toggle Specify qua giá trị khác rồi đặt lại giá trị đích thật.
            // Việc "đổi qua đổi lại" thực sự (không phải set cùng giá trị cũ)
            // buộc Revit rebuild bộ tham số tương ứng với mode mới
            // (Level at Head / Height Offset at Head khi chuyển Slope -> Height at Tail,
            // hoặc Slope khi chuyển Height at Tail -> Slope).
            SetParam(arrow, BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET, snap.SpecifyValue);
            doc.Regenerate();

            var tailLvl = RemapLevel(doc, snap.TailLevelId, snap.TailLevelName);
            if (tailLvl != null) SetParam(arrow, BuiltInParameter.SLOPE_ARROW_LEVEL_START, tailLvl);
            doc.Regenerate();

            SetParam(arrow, BuiltInParameter.SLOPE_START_HEIGHT, snap.TailHeightOffset);
            doc.Regenerate();

            // Specify (SPECIFY_SLOPE_OR_OFFSET): 0 = Height at Tail (and Head), != 0 = Slope
            if (snap.SpecifyValue != 0) // Slope
            {
                SetParam(arrow, BuiltInParameter.ROOF_SLOPE, snap.SlopeValue);
                doc.Regenerate();
            }
            else // Height at Tail (and Head)
            {
                var headLvl = RemapLevel(doc, snap.HeadLevelId, snap.HeadLevelName);
                if (headLvl != null) SetParam(arrow, BuiltInParameter.SLOPE_ARROW_LEVEL_END, headLvl);
                SetParam(arrow, BuiltInParameter.SLOPE_END_HEIGHT, snap.HeadHeightOffset);
                doc.Regenerate();

                // Một số version Revit reset Height Offset at Head sau Regenerate
                // đầu tiên (do Level at Head thay đổi); set lại lần 2.
                SetParam(arrow, BuiltInParameter.SLOPE_END_HEIGHT, snap.HeadHeightOffset);
                doc.Regenerate();
            }
        }

        /// <summary>
        /// Dump toàn bộ parameter của element ra TaskDialog: tên hiển thị,
        /// tên BuiltInParameter enum (nếu có), StorageType, và giá trị. TEMP DEBUG.
        /// </summary>
        private static void DumpParams(Element el)
        {
            var lines = new List<string>();
            lines.Add($"Element Id: {el.Id.IntegerValue}");
            lines.Add($"Category: {el.Category?.Name}");
            lines.Add("----------------------------------------");

            foreach (Parameter p in el.Parameters)
            {
                string bip = "—";
                if (p.Definition is InternalDefinition idef)
                {
                    try { bip = idef.BuiltInParameter.ToString(); }
                    catch { bip = "—"; }
                }

                string val;
                try
                {
                    switch (p.StorageType)
                    {
                        case StorageType.Double: val = p.AsDouble().ToString("F4"); break;
                        case StorageType.Integer: val = p.AsInteger().ToString(); break;
                        case StorageType.String: val = p.AsString(); break;
                        case StorageType.ElementId: val = p.AsElementId()?.IntegerValue.ToString(); break;
                        default: val = "?"; break;
                    }
                }
                catch { val = "<err>"; }

                lines.Add($"{p.Definition.Name} | BIP={bip} | {p.StorageType} | = {val}");
            }

            const int chunkSize = 1800;
            string full = string.Join("\n", lines);
            for (int i = 0; i < full.Length; i += chunkSize)
            {
                string chunk = full.Substring(i, Math.Min(chunkSize, full.Length - i));
                TaskDialog.Show("PARAM DUMP (after SetArrowParams)", chunk);
            }
        }

        private SlopeArrowSnapshot ReadSnapshotTTT(Document doc, Floor floor)
        {
            ModelCurve arrow = FindSlopeArrowTTT(doc, floor);
            if (arrow == null) return null;

            Line line = arrow.GeometryCurve as Line;
            if (line == null) return null;

            var snap = new SlopeArrowSnapshot
            {
                TailPoint = line.GetEndPoint(0),
                HeadPoint = line.GetEndPoint(1),
                SpecifyValue = arrow.get_Parameter(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET)?.AsInteger() ?? 0,
                TailHeightOffset = arrow.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT)?.AsDouble() ?? 0,
                HeadHeightOffset = arrow.get_Parameter(BuiltInParameter.SLOPE_END_HEIGHT)?.AsDouble() ?? 0,
                SlopeValue = arrow.get_Parameter(BuiltInParameter.ROOF_SLOPE)?.AsDouble() ?? 0,
            };

            var pTail = arrow.get_Parameter(BuiltInParameter.SLOPE_ARROW_LEVEL_START);
            if (pTail?.AsElementId() is ElementId tid && tid != ElementId.InvalidElementId)
            { snap.TailLevelId = tid; snap.TailLevelName = (doc.GetElement(tid) as Level)?.Name; }

            var pHead = arrow.get_Parameter(BuiltInParameter.SLOPE_ARROW_LEVEL_END);
            if (pHead?.AsElementId() is ElementId hid && hid != ElementId.InvalidElementId)
            { snap.HeadLevelId = hid; snap.HeadLevelName = (doc.GetElement(hid) as Level)?.Name; }

            return snap;
        }

        private ModelCurve FindSlopeArrowTTT(Document doc, Floor floor)
        {
            IList<ElementId> depIds = floor.GetDependentElements(null);
            ModelCurve result = null;
            double bestScore = double.MinValue;

            foreach (var id in depIds)
            {
                Element el = doc.GetElement(id);
                if (el == null) continue;
                ModelCurve mc = el as ModelCurve;
                if (mc == null) continue;

                bool isSlope = IsSlopeArrowShaft(mc);
                if (!isSlope) continue;

                double score = GetModelCurveLength(mc);
                if (mc.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT) != null) score += 1000000.0;

                if (score > bestScore) { bestScore = score; result = mc; }
            }

            return result;
        }

        private bool HasSlopeArrow(Document doc, Floor floor) =>
            FindSlopeArrowTTT(doc, floor) != null;

        private bool IsSlopeArrowShaft(ModelCurve mc)
        {
            if (mc == null) return false;
            if (mc.get_Parameter(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET) != null) return true;
            if (mc.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT) != null) return true;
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

        private static void SetParam(Element el, BuiltInParameter bip, double value)
        {
            var p = el.get_Parameter(bip);
            if (p != null && !p.IsReadOnly) p.Set(value);
        }

        private static void SetParam(Element el, BuiltInParameter bip, int value)
        {
            var p = el.get_Parameter(bip);
            if (p != null && !p.IsReadOnly) p.Set(value);
        }

        private static void SetParam(Element el, BuiltInParameter bip, ElementId value)
        {
            if (value == null || value == ElementId.InvalidElementId) return;
            var p = el.get_Parameter(bip);
            if (p != null && !p.IsReadOnly) p.Set(value);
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

    internal class ShowRevitFailureHandler : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            return FailureProcessingResult.Continue;
        }
    }

    internal class SketchScopeCleanupException : InvalidOperationException
    {
        public SketchScopeCleanupException(string message)
            : base(message)
        {
        }

        public SketchScopeCleanupException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }
}
