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
    //  SplitFloorByLinesCommand
    //
    //  Workflow:
    //    1. User pick 1 Floor
    //    2. User pick nhiều DetailLine/ModelLine (Finish để xác nhận)
    //    3. Gọi PolygonSplitter.Split() → danh sách (outerLoop, holes)
    //    4. Delete sàn gốc, tạo lại tất cả pieces với đầy đủ params
    //    5. Copy slope arrow sang tất cả pieces (nếu có)
    // ═══════════════════════════════════════════════════════════════════════════

    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class SplitFloorByLinesCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData,
                              ref string message,
                              ElementSet elements)
        {
            UIApplication uiApp = commandData.Application;
            UIDocument uiDoc = uiApp.ActiveUIDocument;
            Document doc = uiDoc.Document;
            Selection sel = uiDoc.Selection;

            try
            {
                // ── STEP 1: Pick floor ───────────────────────────────────────
                Reference floorRef;
                try
                {
                    floorRef = sel.PickObject(
                        ObjectType.Element,
                        new SplitFloorSelectionFilter(),
                        "Chọn sàn cần chia. ESC để hủy.");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }

                var floor = doc.GetElement(floorRef) as Floor;
                if (floor == null)
                {
                    message = "Phần tử được chọn không phải Floor.";
                    return Result.Failed;
                }

                // ── STEP 2: Pick cut lines ────────────────────────────────────
                var cutCurves = new List<Curve>();
                try
                {
                    var refs = sel.PickObjects(
                        ObjectType.Element,
                        new SplitLineSelectionFilter(),
                        "Chọn các DetailLine/ModelLine để cắt sàn. Finish để xác nhận.");

                    foreach (var r in refs)
                    {
                        var elem = doc.GetElement(r);
                        Curve c = GetCurveFromElement(elem);
                        if (c != null) cutCurves.Add(c);
                    }
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }

                if (cutCurves.Count == 0)
                {
                    TaskDialog.Show("SplitFloor", "Không có đường cắt hợp lệ được chọn.");
                    return Result.Cancelled;
                }

                // ── STEP 3: Lấy profile sàn gốc ─────────────────────────────
                IList<CurveLoop> floorLoops = GetFloorProfileFromSketch(floor, doc);
                if (floorLoops == null || floorLoops.Count == 0)
                {
                    message = "Không lấy được profile của sàn. Hãy đảm bảo sàn có Sketch hợp lệ.";
                    return Result.Failed;
                }

                // ── STEP 4: Flatten cut curves về Z của sàn ──────────────────
                double floorZ = GetFloorElevation(floor, doc);
                cutCurves = cutCurves.Select(c => FlattenCurveToZ(c, floorZ)).ToList();

                // ── STEP 5: Chạy PolygonSplitter ─────────────────────────────
                List<(CurveLoop outer, List<CurveLoop> holes)> pieces;
                try
                {
                    pieces = PolygonSplitter.Split(floorLoops, cutCurves);
                }
                catch (Exception ex)
                {
                    message = "Lỗi khi chia sàn: " + ex.Message;
                    return Result.Failed;
                }

                // ── STEP 5b: Lọc chỉ giữ pieces nằm bên trong boundary gốc ──
                // Loại bỏ các face "ma" tạo ra từ vùng khuyết của sàn (ví dụ:
                // sàn hình L, đường cắt đi qua góc khuyết tạo thêm tam giác bên ngoài).
                pieces = FilterPiecesInsideOriginal(pieces, floorLoops);

                if (pieces.Count <= 1)
                {
                    TaskDialog.Show("SplitFloor",
                        pieces.Count == 0
                            ? "Không tạo được piece nào. Kiểm tra lại đường cắt."
                            : "Chỉ tạo được 1 piece — đường cắt không chia sàn thành nhiều phần.");
                    return Result.Cancelled;
                }

                // ── STEP 6: Backup slope arrow & params trước khi xóa ────────
                // Dùng lại logic FindSlopeArrowTTT từ SyncFloorSlopeCommand
                SlopeArrowSnapshot slopeSnap = SnapshotSlopeArrow(floor, doc);
                FloorParamSnapshot paramSnap = BackupFloorParams(floor, doc);

                // ── STEP 7: Transaction: xóa gốc + tạo pieces ────────────────
                var newFloors = new List<Floor>();
                using (var tx = new Transaction(doc, "Split Floor By Lines"))
                {
                    tx.Start();

                    doc.Delete(floor.Id);

                    foreach (var (outer, holes) in pieces)
                    {
                        var allLoops = new List<CurveLoop> { outer };
                        allLoops.AddRange(holes);

                        Floor newFloor = CreateFloor(doc, allLoops, paramSnap);
                        if (newFloor != null)
                        {
                            newFloors.Add(newFloor);
                            RestoreFloorParams(newFloor, paramSnap);
                        }
                    }

                    tx.Commit();
                }

                // ── STEP 8: Restore slope arrow (transaction riêng) ───────────
                if (slopeSnap != null && newFloors.Count > 0)
                {
                    using (var tx2 = new Transaction(doc, "Restore Floor Slope Arrows"))
                    {
                        tx2.Start();
                        foreach (var f in newFloors)
                            RestoreSlopeArrow(f, slopeSnap, doc);
                        tx2.Commit();
                    }
                }

                TaskDialog.Show("SplitFloor",
                    string.Format("Đã chia sàn thành {0} phần thành công.", pieces.Count));
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return Result.Failed;
            }
        }

        // ════════════════════════════════════════════════════════════════════
        //  Lọc pieces — chỉ giữ những piece có centroid nằm bên trong
        //  outer boundary gốc của sàn (và ngoài các lỗ gốc).
        //
        //  Vấn đề: PolygonSplitter trả về toàn bộ face của planar arrangement,
        //  bao gồm cả face "ma" nằm trong vùng khuyết của sàn L/U/T-shape
        //  (vùng không phải sàn nhưng bị đường cắt tạo thành region kín).
        //
        //  Giải pháp: tính centroid của mỗi piece rồi kiểm tra:
        //    - Phải nằm INSIDE outer loop gốc (ray-casting 2D)
        //    - Phải nằm OUTSIDE mọi inner loop (lỗ) gốc
        // ════════════════════════════════════════════════════════════════════

        private static List<(CurveLoop outer, List<CurveLoop> holes)> FilterPiecesInsideOriginal(
            List<(CurveLoop outer, List<CurveLoop> holes)> pieces,
            IList<CurveLoop> originalLoops)
        {
            if (originalLoops == null || originalLoops.Count == 0) return pieces;

            // Loop đầu tiên = outer boundary gốc (diện tích lớn nhất / CCW khi nhìn từ trên)
            // Các loop còn lại = lỗ gốc
            CurveLoop originalOuter = originalLoops[0];
            var originalHoles = originalLoops.Skip(1).ToList();

            var result = new List<(CurveLoop outer, List<CurveLoop> holes)>();

            foreach (var piece in pieces)
            {
                XYZ centroid = GetLoopCentroid(piece.outer);
                if (centroid == null) continue;

                // Kiểm tra centroid nằm trong outer boundary gốc
                if (!IsPointInsideLoop(centroid, originalOuter)) continue;

                // Kiểm tra centroid không nằm trong lỗ nào của sàn gốc
                bool insideHole = originalHoles.Any(hole => IsPointInsideLoop(centroid, hole));
                if (insideHole) continue;

                result.Add(piece);
            }

            // Nếu lọc quá mạnh (không còn piece nào) → trả nguyên để tránh mất dữ liệu
            return result.Count > 0 ? result : pieces;
        }

        /// <summary>
        /// Tính centroid xấp xỉ của một CurveLoop bằng cách lấy trung bình
        /// các điểm cuối của tất cả curves trong loop.
        /// </summary>
        private static XYZ GetLoopCentroid(CurveLoop loop)
        {
            if (loop == null) return null;
            double x = 0, y = 0, z = 0;
            int count = 0;

            foreach (Curve c in loop)
            {
                XYZ p = c.GetEndPoint(0);
                x += p.X; y += p.Y; z += p.Z;
                count++;
            }

            if (count == 0) return null;
            return new XYZ(x / count, y / count, z / count);
        }

        /// <summary>
        /// Ray-casting 2D: kiểm tra điểm (X,Y) có nằm bên trong CurveLoop hay không.
        /// Hỗ trợ cả Line và Arc segment.
        /// Ray bắn theo hướng +X từ điểm test, đếm số lần cắt boundary.
        /// Số lần cắt lẻ → bên trong.
        /// </summary>
        private static bool IsPointInsideLoop(XYZ point, CurveLoop loop)
        {
            if (loop == null) return false;

            double px = point.X;
            double py = point.Y;
            int crossings = 0;

            foreach (Curve seg in loop)
            {
                // Lấy sample points dọc theo curve để xấp xỉ arc bằng nhiều đoạn thẳng nhỏ
                // Line → 2 điểm; Arc → chia nhỏ theo số tessellation
                var pts = TessellateSegment(seg);

                for (int i = 0; i < pts.Count - 1; i++)
                {
                    double x0 = pts[i].X, y0 = pts[i].Y;
                    double x1 = pts[i + 1].X, y1 = pts[i + 1].Y;

                    // Kiểm tra edge (x0,y0)→(x1,y1) cắt ray từ (px,py) theo hướng +X
                    // Edge phải bắc qua py (một đầu trên, một đầu dưới)
                    if ((y0 > py) == (y1 > py)) continue;

                    // X giao điểm của edge với đường ngang y = py
                    double xIntersect = x0 + (py - y0) * (x1 - x0) / (y1 - y0);

                    // Chỉ đếm nếu giao điểm nằm bên phải (hướng +X của ray)
                    if (px < xIntersect)
                        crossings++;
                }
            }

            return (crossings % 2) == 1;
        }

        /// <summary>
        /// Tessellate curve thành list điểm (đủ dày cho arc).
        /// Line → 2 điểm. Arc → tessellate theo Revit hoặc chia đều 16 đoạn.
        /// </summary>
        private static List<XYZ> TessellateSegment(Curve seg)
        {
            var pts = new List<XYZ>();

            if (seg is Line)
            {
                pts.Add(seg.GetEndPoint(0));
                pts.Add(seg.GetEndPoint(1));
                return pts;
            }

            // Arc hoặc curve khác: tessellate
            try
            {
                IList<XYZ> tessellated = seg.Tessellate();
                if (tessellated != null && tessellated.Count >= 2)
                    return tessellated.ToList();
            }
            catch { }

            // Fallback: chia đều 16 đoạn theo normalized parameter
            const int N = 16;
            for (int i = 0; i <= N; i++)
            {
                double t = i / (double)N;
                try { pts.Add(seg.Evaluate(t, true)); }
                catch { }
            }
            return pts;
        }

        // ════════════════════════════════════════════════════════════════════
        //  Lấy profile sàn từ Sketch
        // ════════════════════════════════════════════════════════════════════

        private static IList<CurveLoop> GetFloorProfileFromSketch(Floor floor, Document doc)
        {
            // Cách 1: Tìm Sketch con của floor qua GetDependentElements
            try
            {
                var depIds = floor.GetDependentElements(
                    new ElementClassFilter(typeof(Sketch)));
                foreach (ElementId id in depIds)
                {
                    var sketch = doc.GetElement(id) as Sketch;
                    if (sketch != null)
                    {
                        var loops = SketchToLoops(sketch);
                        if (loops != null && loops.Count > 0) return loops;
                    }
                }
            }
            catch { }

            // Cách 2: Dùng floor.SketchId (Revit 2022+) qua reflection để tránh lỗi compile trên Revit cũ
            try
            {
                var prop = typeof(Floor).GetProperty("SketchId",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (prop != null)
                {
                    var skId = prop.GetValue(floor) as ElementId;
                    if (skId != null && skId != ElementId.InvalidElementId)
                    {
                        var sketch = doc.GetElement(skId) as Sketch;
                        if (sketch != null)
                        {
                            var loops = SketchToLoops(sketch);
                            if (loops != null && loops.Count > 0) return loops;
                        }
                    }
                }
            }
            catch { }

            // Cách 3: Fallback từ solid geometry (top face)
            return GetProfileFromTopFace(floor);
        }

        private static IList<CurveLoop> SketchToLoops(Sketch sketch)
        {
            var result = new List<CurveLoop>();
            foreach (CurveArray ca in sketch.Profile)
            {
                var loop = new CurveLoop();
                foreach (Curve c in ca) loop.Append(c);
                if (loop.Count() > 0) result.Add(loop);
            }
            return result;
        }

        private static IList<CurveLoop> GetProfileFromTopFace(Floor floor)
        {
            var opts = new Options { ComputeReferences = false };
            var geom = floor.get_Geometry(opts);
            if (geom == null) return new List<CurveLoop>();

            PlanarFace topFace = null;
            double maxZ = double.MinValue;

            foreach (GeometryObject obj in geom)
            {
                var solid = obj as Solid;
                if (solid == null || solid.Volume <= 0) continue;

                foreach (Face f in solid.Faces)
                {
                    var pf = f as PlanarFace;
                    if (pf == null) continue;
                    if (!pf.FaceNormal.IsAlmostEqualTo(XYZ.BasisZ)) continue;

                    XYZ pt = pf.Evaluate(pf.GetBoundingBox().Min);
                    if (pt.Z > maxZ) { maxZ = pt.Z; topFace = pf; }
                }
            }

            return topFace != null
                ? topFace.GetEdgesAsCurveLoops().ToList()
                : new List<CurveLoop>();
        }

        // ════════════════════════════════════════════════════════════════════
        //  Tạo Floor mới
        // ════════════════════════════════════════════════════════════════════

        private static Floor CreateFloor(Document doc,
                                         List<CurveLoop> loops,
                                         FloorParamSnapshot p)
        {
            if (loops == null || loops.Count == 0) return null;

            // Revit 2022+ API: Floor.Create(doc, IList<CurveLoop>, typeId, levelId)
            try
            {
                return Floor.Create(doc, loops, p.FloorTypeId, p.LevelId,
                                    p.IsStructural, null, 0.0);
            }
            catch { }

            // Fallback Revit 2021-: NewFloor + NewOpening cho holes
            try
            {
                var outerArr = new CurveArray();
                foreach (var c in loops[0]) outerArr.Append(c);

                var floorType = doc.GetElement(p.FloorTypeId) as FloorType;
                var level = doc.GetElement(p.LevelId) as Level;

                var newFloor = doc.Create.NewFloor(outerArr, floorType, level, p.IsStructural);
                if (newFloor == null) return null;

                for (int i = 1; i < loops.Count; i++)
                {
                    var holeArr = new CurveArray();
                    foreach (var c in loops[i]) holeArr.Append(c);
                    doc.Create.NewOpening(newFloor, holeArr, true);
                }

                return newFloor;
            }
            catch { return null; }
        }

        // ════════════════════════════════════════════════════════════════════
        //  Backup / Restore Floor parameters
        // ════════════════════════════════════════════════════════════════════

        private class FloorParamSnapshot
        {
            public ElementId FloorTypeId;
            public ElementId LevelId;
            public bool IsStructural;
            public double HeightOffset;
            public List<ParamEntry> Params = new List<ParamEntry>();
        }

        private class ParamEntry
        {
            public BuiltInParameter BuiltIn = BuiltInParameter.INVALID;
            public Guid SharedGuid;
            public bool IsShared;
            public StorageType StorageType;
            public object Value;
        }

        private static FloorParamSnapshot BackupFloorParams(Floor floor, Document doc)
        {
            var snap = new FloorParamSnapshot
            {
                FloorTypeId = floor.FloorType.Id,
                LevelId = floor.LevelId,
                IsStructural = GetBipInt(floor, BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL) == 1,
                HeightOffset = GetBipDouble(floor, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM),
            };

            foreach (Parameter param in floor.Parameters)
            {
                if (param.IsReadOnly) continue;
                if (param.StorageType == StorageType.None) continue;

                var entry = new ParamEntry { StorageType = param.StorageType };
                try { entry.Value = GetParamValue(param); } catch { continue; }
                if (entry.Value == null) continue;

                if (param.Definition is InternalDefinition inDef &&
                    inDef.BuiltInParameter != BuiltInParameter.INVALID)
                {
                    entry.BuiltIn = inDef.BuiltInParameter;
                    entry.IsShared = false;
                }
                else
                {
                    try
                    {
                        entry.SharedGuid = param.GUID;
                        entry.IsShared = true;
                    }
                    catch { continue; }
                }
                snap.Params.Add(entry);
            }

            return snap;
        }

        private static void RestoreFloorParams(Floor floor, FloorParamSnapshot snap)
        {
            var offsetP = floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
            if (offsetP != null && !offsetP.IsReadOnly)
                offsetP.Set(snap.HeightOffset);

            foreach (var entry in snap.Params)
            {
                try
                {
                    Parameter p = entry.IsShared
                        ? floor.get_Parameter(entry.SharedGuid)
                        : floor.get_Parameter(entry.BuiltIn);

                    if (p == null || p.IsReadOnly) continue;
                    SetParamValue(p, entry.Value);
                }
                catch { }
            }
        }

        private static object GetParamValue(Parameter p)
        {
            switch (p.StorageType)
            {
                case StorageType.Double: return p.AsDouble();
                case StorageType.Integer: return p.AsInteger();
                case StorageType.String: return p.AsString();
                case StorageType.ElementId: return p.AsElementId();
                default: return null;
            }
        }

        private static void SetParamValue(Parameter p, object val)
        {
            if (val == null) return;
            switch (p.StorageType)
            {
                case StorageType.Double: p.Set((double)val); break;
                case StorageType.Integer: p.Set((int)val); break;
                case StorageType.String: p.Set((string)val); break;
                case StorageType.ElementId: p.Set((ElementId)val); break;
            }
        }

        private static double GetBipDouble(Element e, BuiltInParameter bip)
            => e.get_Parameter(bip)?.AsDouble() ?? 0.0;

        private static int GetBipInt(Element e, BuiltInParameter bip)
            => e.get_Parameter(bip)?.AsInteger() ?? 0;

        // ════════════════════════════════════════════════════════════════════
        //  Slope Arrow — dùng lại logic từ SyncFloorSlopeCommand
        //
        //  FindSlopeArrow: tìm qua GetDependentElements rồi kiểm tra
        //  SPECIFY_SLOPE_OR_OFFSET / SLOPE_START_HEIGHT (cùng pattern
        //  với FindSlopeArrowTTT đã hoạt động trong SyncFloorSlopeCommand).
        //
        //  KHÔNG dùng:
        //    - Category.BuiltInCategory  (property không tồn tại)
        //    - OST_RoofSlopeArrows / OST_FloorSlopeArrows (không tồn tại)
        //    - SLOPE_SPECIFY_TYPE  → đúng là SPECIFY_SLOPE_OR_OFFSET
        //    - SKETCH_ID BIP       → không tồn tại, dùng GetDependentElements
        // ════════════════════════════════════════════════════════════════════

        // Dùng lại SlopeArrowSnapshot đã khai báo trong SyncFloorSlopeCommand.cs
        // (cùng namespace ALADIN, nên không cần khai báo lại).

        private static SlopeArrowSnapshot SnapshotSlopeArrow(Floor floor, Document doc)
        {
            try
            {
                ModelCurve arrow = FindSlopeArrow(floor, doc);
                if (arrow == null) return null;

                Line line = arrow.GeometryCurve as Line;
                if (line == null) return null;

                var snap = new SlopeArrowSnapshot
                {
                    TailPoint = line.GetEndPoint(0),
                    HeadPoint = line.GetEndPoint(1),
                    // SPECIFY_SLOPE_OR_OFFSET: 0 = Height at Tail (and Head), != 0 = Slope
                    SpecifyValue = arrow.get_Parameter(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET)
                                           ?.AsInteger() ?? 0,
                    TailHeightOffset = arrow.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT)
                                            ?.AsDouble() ?? 0,
                    HeadHeightOffset = arrow.get_Parameter(BuiltInParameter.SLOPE_END_HEIGHT)
                                            ?.AsDouble() ?? 0,
                    SlopeValue = arrow.get_Parameter(BuiltInParameter.ROOF_SLOPE)
                                           ?.AsDouble() ?? 0,
                };

                var pTail = arrow.get_Parameter(BuiltInParameter.SLOPE_ARROW_LEVEL_START);
                if (pTail?.AsElementId() is ElementId tid
                    && tid != ElementId.InvalidElementId)
                {
                    snap.TailLevelId = tid;
                    snap.TailLevelName = (doc.GetElement(tid) as Level)?.Name;
                }

                var pHead = arrow.get_Parameter(BuiltInParameter.SLOPE_ARROW_LEVEL_END);
                if (pHead?.AsElementId() is ElementId hid
                    && hid != ElementId.InvalidElementId)
                {
                    snap.HeadLevelId = hid;
                    snap.HeadLevelName = (doc.GetElement(hid) as Level)?.Name;
                }

                return snap;
            }
            catch { return null; }
        }

        /// <summary>
        /// Tìm ModelCurve slope arrow của floor — giống FindSlopeArrowTTT
        /// trong SyncFloorSlopeCommand: duyệt GetDependentElements, lọc ModelCurve
        /// có SPECIFY_SLOPE_OR_OFFSET hoặc SLOPE_START_HEIGHT.
        /// </summary>
        private static ModelCurve FindSlopeArrow(Floor floor, Document doc)
        {
            IList<ElementId> depIds = floor.GetDependentElements(null);
            ModelCurve result = null;
            double bestScore = double.MinValue;

            foreach (var id in depIds)
            {
                var el = doc.GetElement(id) as ModelCurve;
                if (el == null) continue;

                // Nhận diện slope arrow qua parameters đặc trưng
                bool isArrow =
                    el.get_Parameter(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET) != null ||
                    el.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT) != null;

                if (!isArrow) continue;

                double score = 0;
                try { score = el.GeometryCurve?.Length ?? 0; } catch { }
                if (el.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT) != null)
                    score += 1_000_000.0;

                if (score > bestScore) { bestScore = score; result = el; }
            }

            return result;
        }

        private static void RestoreSlopeArrow(Floor floor,
                                              SlopeArrowSnapshot snap,
                                              Document doc)
        {
            if (snap?.TailPoint == null || snap.HeadPoint == null) return;

            try
            {
                // Lấy sketch của floor mới
                Sketch sketch = GetFloorSketch(floor, doc);
                if (sketch == null) return;

                double z = sketch.SketchPlane.GetPlane().Origin.Z;
                var tailPt = new XYZ(snap.TailPoint.X, snap.TailPoint.Y, z);
                var headPt = new XYZ(snap.HeadPoint.X, snap.HeadPoint.Y, z);

                if (tailPt.DistanceTo(headPt) < 1e-9) return;

                var arrowLine = Line.CreateBound(tailPt, headPt);

                // Tạo ModelCurve trong sketch plane của floor — Revit sẽ nhận
                // đây là slope arrow khi được assign vào đúng sketch của floor.
                var newArrow = doc.Create.NewModelCurve(arrowLine, sketch.SketchPlane);
                if (newArrow == null) return;

                // Set params theo đúng thứ tự như SyncFloorSlopeCommand.SetArrowParams
                SetBip(newArrow, BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET, snap.SpecifyValue);
                doc.Regenerate();

                if (snap.TailLevelId != null && snap.TailLevelId != ElementId.InvalidElementId)
                    SetBip(newArrow, BuiltInParameter.SLOPE_ARROW_LEVEL_START, snap.TailLevelId);
                doc.Regenerate();

                SetBip(newArrow, BuiltInParameter.SLOPE_START_HEIGHT, snap.TailHeightOffset);
                doc.Regenerate();

                if (snap.SpecifyValue != 0) // Slope mode
                {
                    SetBip(newArrow, BuiltInParameter.ROOF_SLOPE, snap.SlopeValue);
                }
                else // Height at Tail & Head mode
                {
                    if (snap.HeadLevelId != null && snap.HeadLevelId != ElementId.InvalidElementId)
                        SetBip(newArrow, BuiltInParameter.SLOPE_ARROW_LEVEL_END, snap.HeadLevelId);
                    SetBip(newArrow, BuiltInParameter.SLOPE_END_HEIGHT, snap.HeadHeightOffset);
                    doc.Regenerate();
                    // Set lại lần 2 vì Revit có thể reset sau Regenerate đầu tiên
                    SetBip(newArrow, BuiltInParameter.SLOPE_END_HEIGHT, snap.HeadHeightOffset);
                }
            }
            catch { /* Slope arrow restore thất bại — không crash toàn bộ command */ }
        }

        // ════════════════════════════════════════════════════════════════════
        //  Helper: lấy Sketch của Floor
        // ════════════════════════════════════════════════════════════════════

        private static Sketch GetFloorSketch(Floor floor, Document doc)
        {
            // Ưu tiên GetDependentElements (hoạt động mọi version)
            try
            {
                var depIds = floor.GetDependentElements(
                    new ElementClassFilter(typeof(Sketch)));
                if (depIds?.Count > 0)
                    return doc.GetElement(depIds[0]) as Sketch;
            }
            catch { }

            // Fallback: SketchId property qua reflection (Revit 2022+)
            try
            {
                var prop = typeof(Floor).GetProperty("SketchId",
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.Instance);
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

        // ════════════════════════════════════════════════════════════════════
        //  SetBip overloads (tránh ambiguous với SyncFloorSlopeCommand.SetParam)
        // ════════════════════════════════════════════════════════════════════

        private static void SetBip(Element el, BuiltInParameter bip, double value)
        {
            var p = el.get_Parameter(bip);
            if (p != null && !p.IsReadOnly) p.Set(value);
        }

        private static void SetBip(Element el, BuiltInParameter bip, int value)
        {
            var p = el.get_Parameter(bip);
            if (p != null && !p.IsReadOnly) p.Set(value);
        }

        private static void SetBip(Element el, BuiltInParameter bip, ElementId value)
        {
            if (value == null || value == ElementId.InvalidElementId) return;
            var p = el.get_Parameter(bip);
            if (p != null && !p.IsReadOnly) p.Set(value);
        }

        // ════════════════════════════════════════════════════════════════════
        //  Utilities
        // ════════════════════════════════════════════════════════════════════

        private static double GetFloorElevation(Floor floor, Document doc)
        {
            var level = doc.GetElement(floor.LevelId) as Level;
            double lvlZ = level?.Elevation ?? 0;
            double off = GetBipDouble(floor, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
            return lvlZ + off;
        }

        private static Curve FlattenCurveToZ(Curve c, double z)
        {
            XYZ p0 = c.GetEndPoint(0);
            XYZ p1 = c.GetEndPoint(1);
            XYZ f0 = new XYZ(p0.X, p0.Y, z);
            XYZ f1 = new XYZ(p1.X, p1.Y, z);

            if (c is Line)
                return Line.CreateBound(f0, f1);

            if (c is Arc arc)
            {
                XYZ mid = arc.Evaluate(0.5, true);
                XYZ fm = new XYZ(mid.X, mid.Y, z);
                try { return Arc.Create(f0, f1, fm); }
                catch { return Line.CreateBound(f0, f1); }
            }

            return Line.CreateBound(f0, f1);
        }

        private static Curve GetCurveFromElement(Element elem)
        {
            if (elem is CurveElement ce) return ce.GeometryCurve;
            return null;
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    //  Selection Filters
    // ════════════════════════════════════════════════════════════════════════

    public class SplitFloorSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is Floor;
        public bool AllowReference(Reference r, XYZ pt) => false;
    }

    public class SplitLineSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
            => elem is DetailCurve || elem is ModelCurve;

        public bool AllowReference(Reference r, XYZ pt) => false;
    }
}