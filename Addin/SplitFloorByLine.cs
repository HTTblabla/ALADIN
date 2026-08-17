using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    // ═══════════════════════════════════════════════════════════════════════════
    //  SplitFloorByLinesCommand  (v4 — multi-floor + click-2-point cut)
    //
    //  Workflow:
    //    1. Pick NHIỀU Floor (Ctrl+click, Finish để xác nhận)
    //    2. Chọn cách xác định đường cắt — dùng CHUNG cho mọi floor đã chọn:
    //         A. Pick DetailLine/ModelLine có sẵn (nhiều đường)
    //         B. Click 2 điểm trên màn hình → 1 line thẳng duy nhất
    //    3. Với MỖI floor: tính profile riêng, flatten cut curves theo Z
    //       riêng của floor đó, chạy PolygonSplitter → pieces.
    //       Floor nào không cắt được (0 hoặc 1 piece, lỗi splitter, sketch
    //       không hợp lệ...) → bị BỎ QUA, ghi vào danh sách lỗi, KHÔNG dừng
    //       toàn bộ batch — tiếp tục xử lý các floor còn lại.
    //
    //  Với mỗi floor cắt được:
    //    Nếu sàn gốc KHÔNG có slope arrow:
    //      → Xóa sàn gốc, tạo mới toàn bộ pieces (PATH A).
    //    Nếu sàn gốc CÓ slope arrow:
    //      A. Chọn 1 piece bất kỳ (piece[0]) để reshape sàn gốc qua SketchEditScope
    //         → sàn gốc giữ nguyên ElementId và slope arrow.
    //      B. Tạo mới các pieces còn lại (piece[1..N]) bằng Floor.Create().
    //      C. Copy slope arrow từ sàn gốc sang tất cả sàn mới (PATH B).
    //
    //  Lý do giữ nguyên ID sàn gốc:
    //    - Tags, dimensions, schedules tham chiếu đến ElementId của sàn gốc
    //      → không mất liên kết.
    //    - Slope arrow là dependent element của sketch, reshape sketch
    //      không xóa arrow → arrow sống sót nguyên vẹn.
    //
    //  Undo: toàn bộ batch (mọi floor) nằm trong 1 TransactionGroup duy nhất.
    //  PATH A luôn gộp 100% vào 1 bước Ctrl+Z. PATH B vẫn tách thành nhiều
    //  bước do SketchEditScope không thể gộp vào TransactionGroup — đây là
    //  giới hạn cứng của Revit API, không tránh được khi cần giữ ElementId.
    // ═══════════════════════════════════════════════════════════════════════════

    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class SplitFloorByLinesCommand : IExternalCommand
    {
        private const string ToolVersion = "v5.6-concave";

        // 5 mm — dịch arrow endpoint ra khỏi boundary để Revit không báo lỗi
        private const double ShiftDistanceFeet = 5.0 / 304.8;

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
                // ── STEP 1: Pick nhiều floor ──────────────────────────────────
                IList<Reference> floorRefs;
                try
                {
                    floorRefs = sel.PickObjects(
                        ObjectType.Element,
                        new SplitFloorSelectionFilter(),
                        "Chọn các sàn cần chia (giữ Ctrl để chọn nhiều). Finish để xác nhận.");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                { return Result.Cancelled; }

                var floors = floorRefs
                    .Select(r => doc.GetElement(r) as Floor)
                    .Where(f => f != null)
                    .ToList();

                if (floors.Count == 0)
                { message = "Không có sàn hợp lệ được chọn."; return Result.Failed; }

                // ── STEP 2: Pick cut lines — chọn cách nhập đường cắt ────────
                //
                //  Cách A: Pick DetailLine/ModelLine có sẵn (nhiều đường, Finish để xong)
                //  Cách B: Click 2 điểm trên màn hình → tạo 1 line thẳng duy nhất
                var cutCurves = new List<Curve>();

                var methodDialog = new TaskDialog("SplitFloor — Chọn cách cắt")
                {
                    MainInstruction = "Chọn phương pháp xác định đường cắt:",
                    CommonButtons = TaskDialogCommonButtons.Cancel,
                    DefaultButton = TaskDialogResult.Cancel,
                };
                methodDialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1,
                    "Pick đường có sẵn", "Chọn các DetailLine/ModelLine đã vẽ trong model.");
                methodDialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2,
                    "Click 2 điểm", "Click 2 điểm trên màn hình để tạo 1 đường cắt thẳng.");

                TaskDialogResult cutMethod = methodDialog.Show();

                if (cutMethod == TaskDialogResult.Cancel)
                    return Result.Cancelled;

                if (cutMethod == TaskDialogResult.CommandLink1)
                {
                    // ── Cách A: Pick DetailLine/ModelLine có sẵn ─────────────
                    try
                    {
                        var refs = sel.PickObjects(
                            ObjectType.Element,
                            new SplitLineSelectionFilter(),
                            "Chọn các DetailLine/ModelLine để cắt sàn. Finish để xác nhận.");

                        foreach (var r in refs)
                        {
                            Curve c = GetCurveFromElement(doc.GetElement(r));
                            if (c != null) cutCurves.Add(c);
                        }
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                    { return Result.Cancelled; }
                }
                else if (cutMethod == TaskDialogResult.CommandLink2)
                {
                    // ── Cách B: Click 2 điểm → 1 line thẳng duy nhất ─────────
                    try
                    {
                        XYZ p1 = sel.PickPoint(
                            ObjectSnapTypes.Endpoints | ObjectSnapTypes.Intersections |
                            ObjectSnapTypes.Midpoints | ObjectSnapTypes.Perpendicular |
                            ObjectSnapTypes.Nearest,
                            "Click điểm đầu của đường cắt. ESC để hủy.");

                        XYZ p2 = sel.PickPoint(
                            ObjectSnapTypes.Endpoints | ObjectSnapTypes.Intersections |
                            ObjectSnapTypes.Midpoints | ObjectSnapTypes.Perpendicular |
                            ObjectSnapTypes.Nearest,
                            "Click điểm cuối của đường cắt.");

                        if (p1.DistanceTo(p2) < 1e-9)
                        {
                            TaskDialog.Show("SplitFloor", "2 điểm quá gần nhau, không tạo được đường cắt.");
                            return Result.Cancelled;
                        }

                        cutCurves.Add(Line.CreateBound(p1, p2));
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                    { return Result.Cancelled; }
                }
                else
                {
                    return Result.Cancelled;
                }

                if (cutCurves.Count == 0)
                {
                    TaskDialog.Show("SplitFloor", "Không có đường cắt hợp lệ được chọn.");
                    return Result.Cancelled;
                }

                // ── STEP 3-6: Xử lý từng floor — bỏ qua floor lỗi, tiếp tục floor khác ──
                //
                //  Đường cắt (cutCurves) dùng CHUNG cho tất cả floor, nhưng phải
                //  flatten riêng theo Z của từng floor (floor có thể ở level/offset khác nhau).
                //  Toàn bộ các floor nằm trong 1 TransactionGroup duy nhất → Ctrl+Z
                //  gộp tối đa có thể (PATH A của mọi floor luôn gộp 100% vào 1 bước;
                //  PATH B vẫn tách theo từng SketchEditScope như giới hạn đã biết).
                var succeeded = new List<string>();   // "Floor 12345: 3 pieces"
                var skipped = new List<string>();   // "Floor 12345: <lý do>"

                using (var tgAll = new TransactionGroup(doc, "Split Floors By Lines"))
                {
                    tgAll.Start();

                    foreach (var floor in floors)
                    {
                        string floorTag = $"Floor {floor.Id.IntegerValue}";
                        try
                        {
                            // ── STEP 3: Lấy profile sàn ──────────────────────
                            IList<CurveLoop> floorLoops = GetFloorProfileFromSketch(floor, doc);
                            if (floorLoops == null || floorLoops.Count == 0)
                            {
                                skipped.Add($"{floorTag}: không lấy được profile (Sketch không hợp lệ).");
                                continue;
                            }

                            // ── STEP 4: Flatten cut curves về Z của floor này ──
                            // Sketch.Profile có thể trả curve trên sketch plane
                            // với Z khác Level + Height Offset (đặc biệt Revit 2025).
                            // Curve.Intersect làm việc trong 3D, nên cut curves phải
                            // được đưa về đúng Z thực tế của profile, không dùng Z
                            // suy ra từ parameter của Floor.
                            double floorZ = GetProfileElevation(
                                floorLoops,
                                GetFloorElevation(floor, doc));
                            var flatCutCurves = cutCurves
                                .Select(c => FlattenCurveToZ(c, floorZ))
                                .ToList();

                            // ── STEP 5: Chạy PolygonSplitter ─────────────────
                            List<(CurveLoop outer, List<CurveLoop> holes)> pieces;
                            try
                            {
                                pieces = PolygonSplitter.SplitBestEffort(
                                    floorLoops, flatCutCurves);
                            }
                            catch (Exception ex)
                            {
                                skipped.Add($"{floorTag}: lỗi PolygonSplitter — {ex.Message}");
                                continue;
                            }

                            pieces = FilterPiecesInsideOriginal(pieces, floorLoops);

                            if (pieces.Count <= 1)
                            {
                                string reason = pieces.Count == 0
                                    ? $"{floorTag}: không tạo được piece nào (đường cắt không cắt qua sàn này)."
                                    : $"{floorTag}: chỉ tạo được 1 piece (đường cắt không chia sàn này).";

                                string diagnostics = PolygonSplitter.BuildDiagnostics(
                                    floorLoops, flatCutCurves);
                                skipped.Add(reason + Environment.NewLine + diagnostics);
                                continue;
                            }

                            // ── STEP 6: Kiểm tra slope arrow + thực hiện split ─
                            bool hasSlopeArrow = FindSlopeArrow(floor, doc) != null;
                            FloorParamSnapshot paramSnap = BackupFloorParams(floor, doc);

                            if (!hasSlopeArrow)
                                ExecuteSimpleSplit(doc, floor, pieces, paramSnap);
                            else
                                ExecuteSplitWithSlopeArrow(doc, floor, pieces, paramSnap);

                            succeeded.Add($"{floorTag}: chia thành {pieces.Count} phần"
                                + (hasSlopeArrow ? " (giữ ID + slope arrow)" : ""));
                        }
                        catch (Exception ex)
                        {
                            skipped.Add($"{floorTag}: lỗi không xác định — {ex.Message}");
                        }
                    }

                    if (succeeded.Count > 0)
                        tgAll.Assimilate();
                    else
                        tgAll.RollBack();
                }

                // ── Báo cáo tổng kết ──────────────────────────────────────────
                var summary = new StringBuilder();
                summary.AppendLine($"Hoàn tất: {succeeded.Count}/{floors.Count} sàn chia thành công.");
                if (succeeded.Count > 0)
                {
                    summary.AppendLine();
                    summary.AppendLine("✅ Thành công:");
                    foreach (var s in succeeded) summary.AppendLine("  • " + s);
                }
                if (skipped.Count > 0)
                {
                    summary.AppendLine();
                    summary.AppendLine("⚠ Bỏ qua / lỗi:");
                    foreach (var s in skipped) summary.AppendLine("  • " + s);
                }

                TaskDialog.Show(
                    $"SplitFloor — Kết quả — {ToolVersion}",
                    summary.ToString());

                return succeeded.Count > 0 ? Result.Succeeded : Result.Failed;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return Result.Failed;
            }
        }

        // ════════════════════════════════════════════════════════════════════
        //  PATH A: Split đơn giản — không có slope arrow
        //  Xóa sàn gốc, tạo mới toàn bộ pieces.
        //  KHÔNG tự mở TransactionGroup — caller (Execute) đã bọc 1 TransactionGroup
        //  chung cho tất cả floor để Ctrl+Z gộp tối đa.
        // ════════════════════════════════════════════════════════════════════

        private void ExecuteSimpleSplit(
            Document doc,
            Floor floor,
            List<(CurveLoop outer, List<CurveLoop> holes)> pieces,
            FloorParamSnapshot paramSnap)
        {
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
                        RestoreFloorParams(newFloor, paramSnap);
                }

                tx.Commit();
            }
        }

        // ════════════════════════════════════════════════════════════════════
        //  PATH B: Split có slope arrow — giữ nguyên ID sàn gốc
        //
        //  Bước B1: Reshape sàn gốc (SketchEditScope) → piece[0]
        //           Sàn gốc giữ nguyên ElementId, slope arrow sống sót.
        //  Bước B2: Tạo mới piece[1..N] bằng Floor.Create() trong 1 tx.
        //  Bước B3: Copy slope arrow từ sàn gốc sang các sàn mới.
        //
        //  KHÔNG tự mở TransactionGroup — caller (Execute) đã bọc 1 TransactionGroup
        //  chung cho tất cả floor. Lỗi ở đây được throw ra ngoài để caller
        //  ghi vào danh sách "skipped" và tiếp tục floor khác (không rollback
        //  toàn bộ batch chỉ vì 1 floor lỗi).
        // ════════════════════════════════════════════════════════════════════

        private void ExecuteSplitWithSlopeArrow(
            Document doc,
            Floor originalFloor,
            List<(CurveLoop outer, List<CurveLoop> holes)> pieces,
            FloorParamSnapshot paramSnap)
        {
            var piece0 = pieces[0];
            var remainingPieces = pieces.Skip(1).ToList();

            // ── B1: Reshape sàn gốc → piece[0] qua SketchEditScope ──────────
            // Nếu lỗi ở đây, ném ra ngoài nguyên vẹn — sàn gốc coi như chưa
            // bị động tới (ReshapeFloorSketch tự rollback SketchEditScope nội bộ).
            ReshapeFloorSketch(doc, originalFloor, piece0);

            // ── B2: Tạo mới các pieces còn lại ──────────────────────────────
            var newFloors = new List<Floor>();
            using (var tx = new Transaction(doc, "Create Split Floor Pieces"))
            {
                tx.Start();
                foreach (var (outer, holes) in remainingPieces)
                {
                    var allLoops = new List<CurveLoop> { outer };
                    allLoops.AddRange(holes);
                    Floor newFloor = CreateFloor(doc, allLoops, paramSnap);
                    if (newFloor != null)
                    {
                        RestoreFloorParams(newFloor, paramSnap);
                        newFloors.Add(newFloor);
                    }
                }
                tx.Commit();
            }

            // ── B3: Copy slope arrow từ sàn gốc sang các sàn mới ────────────
            SlopeArrowSnapshot slopeSnap = SnapshotSlopeArrow(originalFloor, doc);

            if (slopeSnap != null && newFloors.Count > 0)
            {
                var arrowErrors = new List<string>();
                foreach (var f in newFloors)
                {
                    try
                    {
                        // Recreate floor với slopeArrowLine để Revit tạo arrow hợp lệ
                        Floor withArrow = RecreateFloorWithSlopeArrow(doc, f, paramSnap, slopeSnap);
                        // Gọi 1 lần — SetArrowParams() bên trong đã tự set lại
                        // SLOPE_END_HEIGHT lần 2 (chống Revit reset).
                        FixSlopeArrowParams(doc, withArrow, slopeSnap);
                    }
                    catch (Exception ex)
                    {
                        arrowErrors.Add($"Floor {f.Id.IntegerValue}: {ex.Message}");
                    }
                }

                if (arrowErrors.Count > 0)
                    throw new InvalidOperationException(
                        "Không copy được slope arrow sang một số piece: " +
                        string.Join("; ", arrowErrors));
            }
        }

        // ════════════════════════════════════════════════════════════════════
        //  ReshapeFloorSketch  — thay thế profile sàn gốc bằng piece[0]
        //
        //  Dùng SketchEditScope để edit sketch của sàn gốc:
        //    1. Xóa tất cả curves hiện tại trong sketch profile
        //    2. Vẽ lại curves của piece[0] (outer + holes)
        //  Slope arrow là dependent element riêng biệt trong sketch →
        //  KHÔNG bị xóa khi ta chỉ edit profile curves.
        // ════════════════════════════════════════════════════════════════════

        private static void ReshapeFloorSketch(
            Document doc,
            Floor floor,
            (CurveLoop outer, List<CurveLoop> holes) piece)
        {
            Sketch sketch = GetFloorSketch(floor, doc);
            if (sketch == null)
                throw new InvalidOperationException(
                    $"Không lấy được Sketch của Floor {floor.Id.IntegerValue}.");

            var ses = new SketchEditScope(doc, "Reshape Floor Sketch");
            try
            {
                ses.Start(sketch.Id);

                using (var tx = new Transaction(doc, "Reshape Floor Profile"))
                {
                    tx.Start();

                    // Xóa tất cả sketch curves hiện tại (chỉ profile, không phải arrow)
                    DeleteSketchProfileCurves(doc, sketch);
                    doc.Regenerate();

                    // Vẽ lại outer loop
                    DrawLoopInSketch(doc, sketch, piece.outer);

                    // Vẽ lại holes (nếu có)
                    foreach (var hole in piece.holes)
                        DrawLoopInSketch(doc, sketch, hole);

                    doc.Regenerate();
                    tx.Commit();
                }

                ses.Commit(new NoAbortFailureHandler());
            }
            catch
            {
                try { ses.Cancel(); } catch { }
                throw;
            }
        }

        /// <summary>
        /// Xóa các sketch curve thuộc profile (CurveArray trong sketch.Profile).
        /// KHÔNG xóa slope arrow (ModelCurve có SPECIFY_SLOPE_OR_OFFSET).
        /// </summary>
        private static void DeleteSketchProfileCurves(Document doc, Sketch sketch)
        {
            // Lấy tất cả ModelCurve trong sketch qua GetDependentElements
            var depIds = sketch.GetDependentElements(
                new ElementClassFilter(typeof(CurveElement)));

            var toDelete = new List<ElementId>();
            foreach (var id in depIds)
            {
                var el = doc.GetElement(id) as ModelCurve;
                if (el == null) continue;

                // Bỏ qua slope arrow
                bool isArrow =
                    el.get_Parameter(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET) != null ||
                    el.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT) != null;
                if (isArrow) continue;

                toDelete.Add(id);
            }

            foreach (var id in toDelete)
            {
                try { doc.Delete(id); } catch { }
            }
        }

        /// <summary>
        /// Vẽ một CurveLoop vào sketch bằng cách tạo ModelCurve trên sketch plane.
        /// </summary>
        private static void DrawLoopInSketch(Document doc, Sketch sketch, CurveLoop loop)
        {
            SketchPlane sp = sketch.SketchPlane;
            foreach (Curve c in loop)
            {
                try
                {
                    doc.Create.NewModelCurve(c, sp);
                }
                catch { /* bỏ qua curve lỗi, tiếp tục */ }
            }
        }

        // ════════════════════════════════════════════════════════════════════
        //  RecreateFloorWithSlopeArrow  — tạo lại floor với slope arrow line
        //
        //  Floor mới (từ CreateFloor) không có slope arrow.
        //  Cần xóa và tạo lại bằng Floor.Create() overload có slopeArrowLine.
        //  Thực hiện trong 1 transaction riêng.
        // ════════════════════════════════════════════════════════════════════

        private static Floor RecreateFloorWithSlopeArrow(
            Document doc,
            Floor flatFloor,
            FloorParamSnapshot paramSnap,
            SlopeArrowSnapshot slopeSnap)
        {
            // Lấy loops của flat floor (vừa tạo ở B2)
            IList<CurveLoop> loops = GetFloorProfileFromSketch(flatFloor, doc);
            if (loops == null || loops.Count == 0)
                throw new InvalidOperationException(
                    $"Không lấy được profile của Floor {flatFloor.Id.IntegerValue}.");

            // Chuẩn bị slope arrow line (flatten về Z=0 — relative to sketch plane)
            XYZ tail = new XYZ(slopeSnap.TailPoint.X, slopeSnap.TailPoint.Y, 0);
            XYZ head = new XYZ(slopeSnap.HeadPoint.X, slopeSnap.HeadPoint.Y, 0);
            if (tail.DistanceTo(head) < 1e-9)
                throw new InvalidOperationException("Slope arrow tail/head quá gần nhau.");

            Line slopeArrowLine = Line.CreateBound(tail, head);

            Floor newFloor;
            using (var tx = new Transaction(doc, "Recreate Floor With Slope Arrow"))
            {
                tx.Start();
                doc.Delete(flatFloor.Id);

                newFloor = Floor.Create(doc, loops, paramSnap.FloorTypeId, paramSnap.LevelId,
                                        paramSnap.IsStructural, slopeArrowLine, slopeSnap.SlopeValue);
                if (newFloor != null)
                    RestoreFloorParams(newFloor, paramSnap);

                tx.Commit();
            }

            if (newFloor == null)
                throw new InvalidOperationException("Floor.Create() trả về null.");

            return newFloor;
        }

        // ════════════════════════════════════════════════════════════════════
        //  FixSlopeArrowParams  — chỉnh params slope arrow qua SketchEditScope
        //
        //  Floor.Create() với slopeArrowLine tạo arrow đúng geometry + SlopeValue,
        //  nhưng Level / HeightOffset / SpecifyMode cần set lại qua SketchEditScope.
        // ════════════════════════════════════════════════════════════════════

        private void FixSlopeArrowParams(Document doc, Floor floor, SlopeArrowSnapshot snap)
        {
            if (snap == null) return;

            Sketch sketch = GetFloorSketch(floor, doc);
            if (sketch == null)
                throw new InvalidOperationException(
                    $"Không lấy được Sketch của Floor {floor.Id.IntegerValue}.");

            ModelCurve arrow = FindSlopeArrow(floor, doc);
            if (arrow == null)
                throw new InvalidOperationException(
                    $"Không tìm thấy slope arrow trong Floor {floor.Id.IntegerValue}.");

            IList<CurveLoop> boundaryLoops = GetFloorProfileFromSketch(floor, doc);
            XYZ center = GetFloorCenterXY(floor);

            var ses = new SketchEditScope(doc, "Fix Slope Arrow Params");
            try
            {
                ses.Start(sketch.Id);

                using (var tx = new Transaction(doc, "Set Slope Arrow Params"))
                {
                    tx.Start();

                    // Dịch endpoint ra khỏi boundary nếu cần
                    ShiftArrowEndpointsOffBoundary(doc, arrow, boundaryLoops, center);
                    doc.Regenerate();

                    // Set params theo đúng thứ tự
                    SetArrowParams(doc, arrow, snap);

                    tx.Commit();
                }

                ses.Commit(new NoAbortFailureHandler());
            }
            catch
            {
                try { ses.Cancel(); } catch { }
                throw;
            }
        }

        /// <summary>
        /// Dịch endpoint của slope arrow ra khỏi boundary nếu đang nằm trên đó.
        /// </summary>
        private void ShiftArrowEndpointsOffBoundary(Document doc,
                                                    ModelCurve arrow,
                                                    IList<CurveLoop> boundaryLoops,
                                                    XYZ center)
        {
            Line curLine = arrow.GeometryCurve as Line;
            if (curLine == null) return;

            XYZ tail = curLine.GetEndPoint(0);
            XYZ head = curLine.GetEndPoint(1);
            bool tailOnBnd = IsPointOnBoundary(tail, boundaryLoops);
            bool headOnBnd = IsPointOnBoundary(head, boundaryLoops);
            if (!tailOnBnd && !headOnBnd) return;

            XYZ newTail = tail, newHead = head;
            const int maxIter = 30;

            if (tailOnBnd)
            {
                int g = 0;
                while (IsPointOnBoundary(newTail, boundaryLoops) && g++ < maxIter)
                    newTail = ShiftTowardCenter(newTail, center, ShiftDistanceFeet);
            }
            if (headOnBnd)
            {
                int g = 0;
                while (IsPointOnBoundary(newHead, boundaryLoops) && g++ < maxIter)
                    newHead = ShiftTowardCenter(newHead, center, ShiftDistanceFeet);
            }

            if (newTail.DistanceTo(newHead) < 1e-9) return;
            SetArrowGeometry(arrow, Line.CreateBound(newTail, newHead));
            doc.Regenerate();
        }

        // ════════════════════════════════════════════════════════════════════
        //  SetArrowParams  — set Level / HeightOffset / SpecifyMode
        //  Cùng logic với SyncFloorSlopeCommand.SetArrowParams
        // ════════════════════════════════════════════════════════════════════

        private static void SetArrowParams(Document doc, ModelCurve arrow, SlopeArrowSnapshot snap)
        {
            // SPECIFY_SLOPE_OR_OFFSET: 0 = Height at Tail (and Head), != 0 = Slope
            SetBip(arrow, BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET, snap.SpecifyValue);
            doc.Regenerate();

            var tailLvl = RemapLevel(doc, snap.TailLevelId, snap.TailLevelName);
            if (tailLvl != null)
                SetBip(arrow, BuiltInParameter.SLOPE_ARROW_LEVEL_START, tailLvl);
            doc.Regenerate();

            SetBip(arrow, BuiltInParameter.SLOPE_START_HEIGHT, snap.TailHeightOffset);
            doc.Regenerate();

            if (snap.SpecifyValue != 0) // Slope mode
            {
                SetBip(arrow, BuiltInParameter.ROOF_SLOPE, snap.SlopeValue);
                doc.Regenerate();
            }
            else // Height at Tail (and Head) mode
            {
                var headLvl = RemapLevel(doc, snap.HeadLevelId, snap.HeadLevelName);
                if (headLvl != null)
                    SetBip(arrow, BuiltInParameter.SLOPE_ARROW_LEVEL_END, headLvl);
                SetBip(arrow, BuiltInParameter.SLOPE_END_HEIGHT, snap.HeadHeightOffset);
                doc.Regenerate();
                // Set lại lần 2 — Revit đôi khi reset sau Regenerate đầu
                SetBip(arrow, BuiltInParameter.SLOPE_END_HEIGHT, snap.HeadHeightOffset);
                doc.Regenerate();
            }
        }

        // ════════════════════════════════════════════════════════════════════
        //  SnapshotSlopeArrow  — đọc đầy đủ thông tin slope arrow
        // ════════════════════════════════════════════════════════════════════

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
            catch { return null; }
        }

        /// <summary>
        /// Tìm ModelCurve slope arrow — nhận diện qua SPECIFY_SLOPE_OR_OFFSET
        /// hoặc SLOPE_START_HEIGHT (cùng pattern với SyncFloorSlopeCommand).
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

                bool isArrow =
                    el.get_Parameter(BuiltInParameter.SPECIFY_SLOPE_OR_OFFSET) != null ||
                    el.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT) != null;
                if (!isArrow) continue;

                double score = 0;
                try { score = el.GeometryCurve?.Length ?? 0; } catch { }
                if (el.get_Parameter(BuiltInParameter.SLOPE_START_HEIGHT) != null) score += 1_000_000.0;

                if (score > bestScore) { bestScore = score; result = el; }
            }

            return result;
        }

        // ════════════════════════════════════════════════════════════════════
        //  Lọc pieces — chỉ giữ những piece có một điểm bên trong nằm trong boundary gốc
        // ════════════════════════════════════════════════════════════════════

        private static List<(CurveLoop outer, List<CurveLoop> holes)> FilterPiecesInsideOriginal(
            List<(CurveLoop outer, List<CurveLoop> holes)> pieces,
            IList<CurveLoop> originalLoops)
        {
            if (originalLoops == null || originalLoops.Count == 0) return pieces;

            CurveLoop originalOuter = originalLoops[0];
            var originalHoles = originalLoops.Skip(1).ToList();

            var result = new List<(CurveLoop outer, List<CurveLoop> holes)>();
            foreach (var piece in pieces)
            {
                // Không dùng trung bình các đỉnh ở đây. Với polygon lõm (L/U),
                // điểm trung bình có thể nằm ngoài chính piece và làm lọc nhầm
                // một kết quả cắt hợp lệ.
                XYZ interiorPoint = FindInteriorPoint(piece.outer, piece.holes);

                // Bộ lọc này chỉ là lớp bảo vệ cuối. Nếu không tìm được điểm
                // kiểm tra đáng tin cậy thì giữ piece, không xóa nhầm.
                if (interiorPoint == null)
                {
                    result.Add(piece);
                    continue;
                }

                if (!IsPointInsideLoop(interiorPoint, originalOuter)) continue;
                if (originalHoles.Any(h => IsPointInsideLoop(interiorPoint, h))) continue;
                result.Add(piece);
            }

            return result.Count > 0 ? result : pieces;
        }

        /// <summary>
        /// Tìm một điểm đã được kiểm tra thực sự nằm trong outer và ngoài holes.
        /// Với mỗi đoạn biên, thử dịch midpoint một khoảng nhỏ về cả hai phía.
        /// Một phía của biên polygon hợp lệ luôn là phía trong; kiểm tra bằng
        /// ray-casting giúp cách này hoạt động cả với polygon lõm chữ L/U.
        /// </summary>
        private static XYZ FindInteriorPoint(
            CurveLoop outer,
            IList<CurveLoop> holes)
        {
            if (outer == null) return null;

            var edges = new List<(XYZ start, XYZ end)>();
            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;

            foreach (Curve curve in outer)
            {
                List<XYZ> points = TessellateSegment(curve);
                for (int i = 0; i < points.Count - 1; i++)
                {
                    XYZ start = points[i];
                    XYZ end = points[i + 1];
                    double dx = end.X - start.X;
                    double dy = end.Y - start.Y;
                    if (dx * dx + dy * dy < 1e-16) continue;

                    edges.Add((start, end));
                    minX = Math.Min(minX, Math.Min(start.X, end.X));
                    minY = Math.Min(minY, Math.Min(start.Y, end.Y));
                    maxX = Math.Max(maxX, Math.Max(start.X, end.X));
                    maxY = Math.Max(maxY, Math.Max(start.Y, end.Y));
                }
            }

            if (edges.Count == 0) return null;

            double span = Math.Max(maxX - minX, maxY - minY);
            double baseOffset = Math.Max(span * 1e-7, 1e-7);
            double[] offsetFactors = { 1.0, 10.0, 100.0, 1000.0 };

            foreach (var edge in edges.OrderByDescending(
                e => e.start.DistanceTo(e.end)))
            {
                double dx = edge.end.X - edge.start.X;
                double dy = edge.end.Y - edge.start.Y;
                double length2D = Math.Sqrt(dx * dx + dy * dy);
                if (length2D < 1e-8) continue;

                XYZ midpoint = new XYZ(
                    (edge.start.X + edge.end.X) * 0.5,
                    (edge.start.Y + edge.end.Y) * 0.5,
                    (edge.start.Z + edge.end.Z) * 0.5);
                XYZ normal = new XYZ(-dy / length2D, dx / length2D, 0);

                foreach (double factor in offsetFactors)
                {
                    double offset = baseOffset * factor;
                    foreach (double sign in new[] { 1.0, -1.0 })
                    {
                        XYZ candidate = midpoint + normal.Multiply(offset * sign);
                        if (!IsPointInsideLoop(candidate, outer)) continue;
                        if (holes != null &&
                            holes.Any(h => IsPointInsideLoop(candidate, h)))
                            continue;

                        return candidate;
                    }
                }
            }

            // Fallback chỉ được dùng khi bản thân điểm trung bình đã vượt qua
            // kiểm tra inside; không còn giả định centroid luôn nằm trong hình.
            XYZ averagePoint = GetLoopCentroid(outer);
            if (averagePoint != null &&
                IsPointInsideLoop(averagePoint, outer) &&
                (holes == null ||
                 !holes.Any(h => IsPointInsideLoop(averagePoint, h))))
                return averagePoint;

            return null;
        }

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
            return count == 0 ? null : new XYZ(x / count, y / count, z / count);
        }

        private static bool IsPointInsideLoop(XYZ point, CurveLoop loop)
        {
            if (loop == null) return false;
            double px = point.X, py = point.Y;
            int crossings = 0;

            foreach (Curve seg in loop)
            {
                var pts = TessellateSegment(seg);
                for (int i = 0; i < pts.Count - 1; i++)
                {
                    double x0 = pts[i].X, y0 = pts[i].Y;
                    double x1 = pts[i + 1].X, y1 = pts[i + 1].Y;
                    if ((y0 > py) == (y1 > py)) continue;
                    double xIntersect = x0 + (py - y0) * (x1 - x0) / (y1 - y0);
                    if (px < xIntersect) crossings++;
                }
            }
            return (crossings % 2) == 1;
        }

        private static List<XYZ> TessellateSegment(Curve seg)
        {
            if (seg is Line)
                return new List<XYZ> { seg.GetEndPoint(0), seg.GetEndPoint(1) };

            try
            {
                var t = seg.Tessellate();
                if (t != null && t.Count >= 2) return t.ToList();
            }
            catch { }

            var pts = new List<XYZ>();
            const int N = 16;
            for (int i = 0; i <= N; i++)
            {
                try { pts.Add(seg.Evaluate(i / (double)N, true)); } catch { }
            }
            return pts;
        }

        // ════════════════════════════════════════════════════════════════════
        //  Lấy profile sàn từ Sketch (hoặc fallback geometry)
        // ════════════════════════════════════════════════════════════════════

        private static IList<CurveLoop> GetFloorProfileFromSketch(Floor floor, Document doc)
        {
            try
            {
                var depIds = floor.GetDependentElements(new ElementClassFilter(typeof(Sketch)));
                foreach (ElementId id in depIds)
                {
                    var sk = doc.GetElement(id) as Sketch;
                    if (sk != null)
                    {
                        var loops = SketchToLoops(sk);
                        if (loops?.Count > 0) return loops;
                    }
                }
            }
            catch { }

            try
            {
                var prop = typeof(Floor).GetProperty("SketchId",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (prop != null)
                {
                    var skId = prop.GetValue(floor) as ElementId;
                    if (skId != null && skId != ElementId.InvalidElementId)
                    {
                        var sk = doc.GetElement(skId) as Sketch;
                        if (sk != null)
                        {
                            var loops = SketchToLoops(sk);
                            if (loops?.Count > 0) return loops;
                        }
                    }
                }
            }
            catch { }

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
                    if (pf == null || !pf.FaceNormal.IsAlmostEqualTo(XYZ.BasisZ)) continue;
                    XYZ pt = pf.Evaluate(pf.GetBoundingBox().Min);
                    if (pt.Z > maxZ) { maxZ = pt.Z; topFace = pf; }
                }
            }

            return topFace != null
                ? topFace.GetEdgesAsCurveLoops().ToList()
                : new List<CurveLoop>();
        }

        // ════════════════════════════════════════════════════════════════════
        //  Tạo Floor mới (không có slope arrow)
        // ════════════════════════════════════════════════════════════════════

        private static Floor CreateFloor(Document doc, List<CurveLoop> loops, FloorParamSnapshot p)
        {
            if (loops == null || loops.Count == 0) return null;

            try
            {
                return Floor.Create(doc, loops, p.FloorTypeId, p.LevelId,
                                    p.IsStructural, null, 0.0);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Không thể tạo floor piece bằng Floor.Create().", ex);
            }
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
                if (param.IsReadOnly || param.StorageType == StorageType.None) continue;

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
                    try { entry.SharedGuid = param.GUID; entry.IsShared = true; }
                    catch { continue; }
                }
                snap.Params.Add(entry);
            }

            return snap;
        }

        private static void RestoreFloorParams(Floor floor, FloorParamSnapshot snap)
        {
            var offsetP = floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
            if (offsetP != null && !offsetP.IsReadOnly) offsetP.Set(snap.HeightOffset);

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

        // ════════════════════════════════════════════════════════════════════
        //  Helpers — Geometry
        // ════════════════════════════════════════════════════════════════════

        private static bool IsPointOnBoundary(XYZ point, IList<CurveLoop> loops)
        {
            const double tol = 1.0 / 304.8;
            XYZ pFlat = new XYZ(point.X, point.Y, 0);

            foreach (CurveLoop loop in loops)
                foreach (Curve curve in loop)
                {
                    try
                    {
                        var res = curve.Project(pFlat);
                        if (res != null && res.Distance < tol) return true;
                    }
                    catch { }
                    XYZ p0 = new XYZ(curve.GetEndPoint(0).X, curve.GetEndPoint(0).Y, 0);
                    XYZ p1 = new XYZ(curve.GetEndPoint(1).X, curve.GetEndPoint(1).Y, 0);
                    if (pFlat.DistanceTo(p0) < tol || pFlat.DistanceTo(p1) < tol) return true;
                }
            return false;
        }

        private static XYZ ShiftTowardCenter(XYZ point, XYZ center, double distance)
        {
            XYZ dir = new XYZ(center.X - point.X, center.Y - point.Y, 0);
            double len = dir.GetLength();
            if (len < 1e-9) return point;
            dir = dir.Normalize();
            return new XYZ(point.X + dir.X * distance, point.Y + dir.Y * distance, point.Z);
        }

        private static XYZ GetFloorCenterXY(Floor floor)
        {
            BoundingBoxXYZ bbox = floor.get_BoundingBox(null);
            return bbox != null
                ? new XYZ((bbox.Min.X + bbox.Max.X) / 2.0,
                           (bbox.Min.Y + bbox.Max.Y) / 2.0,
                           bbox.Min.Z)
                : XYZ.Zero;
        }

        private static void SetArrowGeometry(ModelCurve arrow, Line line)
        {
            LocationCurve loc = arrow.Location as LocationCurve;
            if (loc != null) { try { loc.Curve = line; return; } catch { } }
            arrow.SetGeometryCurve(line, false);
        }

        // ════════════════════════════════════════════════════════════════════
        //  Helpers — Sketch
        // ════════════════════════════════════════════════════════════════════

        private static Sketch GetFloorSketch(Floor floor, Document doc)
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

        // ════════════════════════════════════════════════════════════════════
        //  Helpers — Level / BIP
        // ════════════════════════════════════════════════════════════════════

        private static ElementId RemapLevel(Document doc, ElementId id, string name)
        {
            if (id != null && id != ElementId.InvalidElementId && doc.GetElement(id) is Level)
                return id;
            if (!string.IsNullOrEmpty(name))
                return new FilteredElementCollector(doc).OfClass(typeof(Level))
                    .Cast<Level>().FirstOrDefault(l => l.Name == name)?.Id;
            return null;
        }

        private static double GetBipDouble(Element e, BuiltInParameter bip)
            => e.get_Parameter(bip)?.AsDouble() ?? 0.0;

        private static int GetBipInt(Element e, BuiltInParameter bip)
            => e.get_Parameter(bip)?.AsInteger() ?? 0;

        private static void SetBip(Element el, BuiltInParameter bip, double value)
        { var p = el.get_Parameter(bip); if (p != null && !p.IsReadOnly) p.Set(value); }

        private static void SetBip(Element el, BuiltInParameter bip, int value)
        { var p = el.get_Parameter(bip); if (p != null && !p.IsReadOnly) p.Set(value); }

        private static void SetBip(Element el, BuiltInParameter bip, ElementId value)
        {
            if (value == null || value == ElementId.InvalidElementId) return;
            var p = el.get_Parameter(bip); if (p != null && !p.IsReadOnly) p.Set(value);
        }

        // ════════════════════════════════════════════════════════════════════
        //  Utilities
        // ════════════════════════════════════════════════════════════════════

        private static double GetFloorElevation(Floor floor, Document doc)
        {
            var level = doc.GetElement(floor.LevelId) as Level;
            return (level?.Elevation ?? 0) + GetBipDouble(floor, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
        }

        private static double GetProfileElevation(
            IList<CurveLoop> floorLoops,
            double fallback)
        {
            if (floorLoops == null) return fallback;

            foreach (CurveLoop loop in floorLoops)
            {
                if (loop == null) continue;
                foreach (Curve curve in loop)
                {
                    if (curve == null) continue;
                    try { return curve.GetEndPoint(0).Z; }
                    catch { }
                }
            }

            return fallback;
        }

        private static Curve FlattenCurveToZ(Curve c, double z)
        {
            XYZ p0 = c.GetEndPoint(0), p1 = c.GetEndPoint(1);
            XYZ f0 = new XYZ(p0.X, p0.Y, z), f1 = new XYZ(p1.X, p1.Y, z);

            if (c is Line) return Line.CreateBound(f0, f1);

            if (c is Arc arc)
            {
                XYZ mid = arc.Evaluate(0.5, true);
                XYZ fm = new XYZ(mid.X, mid.Y, z);
                try { return Arc.Create(f0, f1, fm); } catch { }
            }

            return Line.CreateBound(f0, f1);
        }

        private static Curve GetCurveFromElement(Element elem)
            => (elem as CurveElement)?.GeometryCurve;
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
        public bool AllowElement(Element elem) => elem is DetailCurve || elem is ModelCurve;
        public bool AllowReference(Reference r, XYZ pt) => false;
    }
}
