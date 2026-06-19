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
        // Bật/tắt TaskDialog debug ref dầm khi cần kiểm tra (không cần sửa
        // project Conditional Compilation Symbols, chỉ đổi true/false rồi build lại).
        private const bool DebugBeamRefs = true;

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

                // isSupport = true → ref cột/dầm; false → ref đai đơn
                var allRefItems = new List<(double pos, Reference rf, bool isSupport)>();

                // Cột
                foreach (var col in pickedCols)
                {
                    BoundingBoxXYZ bb = col.get_BoundingBox(null);
                    if (bb == null) continue;
                    double colCenter = ((bb.Min + bb.Max) * 0.5).DotProduct(beamDir);

                    if (colCenter < firstPos)
                    {
                        var rf = GetFaceRef(col, beamDir, lookForMax: true);
                        if (rf.rf != null) allRefItems.Add((rf.pos, rf.rf, true));
                    }
                    else if (colCenter > lastPos)
                    {
                        var rf = GetFaceRef(col, beamDir, lookForMax: false);
                        if (rf.rf != null) allRefItems.Add((rf.pos, rf.rf, true));
                    }
                    else
                    {
                        var rfMin = GetFaceRef(col, beamDir, lookForMax: false);
                        var rfMax = GetFaceRef(col, beamDir, lookForMax: true);
                        if (rfMin.rf != null) allRefItems.Add((rfMin.pos, rfMin.rf, true));
                        if (rfMax.rf != null) allRefItems.Add((rfMax.pos, rfMax.rf, true));
                    }
                }

                // Dầm vuông góc – tìm 2 ref KẾT CẤU (lõi) gần tâm nhất bằng cách
                // PROBE (tạo Dimension thử từ mặt bê tông ngoài cùng vào trong,
                // đo Value thật rồi rollback). Cách này không cần biết tên ref,
                // không cần biết tên reference plane trong family, và chính xác
                // hơn cách ước lượng qua dot-product bbox cũ. Nếu probe không ra
                // kết quả nào (family quá đặc biệt / không compute được geometry),
                // fallback về cách cũ (GetAllRefsFromGeometry / GetAllFaceRefs).
                var beamDbg = DebugBeamRefs ? new System.Text.StringBuilder() : null;

                foreach (var beam in pickedBeams)
                {
                    var (structLeft, structLeftPos, structRight, structRightPos) =
                        GetBeamStructuralRefs(doc, view, beam, beamDir);

                    bool gotProbe = structLeft != null || structRight != null;

                    if (DebugBeamRefs)
                    {
                        beamDbg.AppendLine($"Beam {beam.Id}: probe -> " +
                            (structLeft != null ? $"left pos={structLeftPos * 304.8:F1}mm" : "left KHÔNG có") +
                            " | " +
                            (structRight != null ? $"right pos={structRightPos * 304.8:F1}mm" : "right KHÔNG có"));
                    }

                    if (!gotProbe)
                    {
                        // Fallback: cách cũ (ước lượng qua dot-product bbox, không probe dimension thật)
                        var allRefs = GetAllRefsFromGeometry(beam, beamDir);
                        bool usedFallback = false;

                        if (allRefs.Count == 0)
                        {
                            allRefs = GetAllFaceRefs(beam, beamDir);
                            usedFallback = true;
                        }

                        if (DebugBeamRefs)
                            beamDbg.AppendLine($"   -> probe rỗng, fallback " +
                                $"{(usedFallback ? "GetAllFaceRefs" : "GetAllRefsFromGeometry")}, {allRefs.Count} ref");

                        if (allRefs.Count == 0)
                        {
                            if (DebugBeamRefs)
                                beamDbg.AppendLine("   -> KHÔNG có ref nào (probe + cả 2 fallback đều rỗng)");
                            continue;
                        }

                        BoundingBoxXYZ bb = beam.get_BoundingBox(null);
                        if (bb == null)
                        {
                            if (DebugBeamRefs)
                                beamDbg.AppendLine("   -> BoundingBox null, bỏ qua");
                            continue;
                        }
                        double centerPos = ((bb.Min + bb.Max) * 0.5).DotProduct(beamDir);

                        var picked = PickStructuralRefs(allRefs, centerPos);
                        structLeft = picked.left.rf; structLeftPos = picked.left.pos;
                        structRight = picked.right.rf; structRightPos = picked.right.pos;

                        if (DebugBeamRefs)
                        {
                            beamDbg.AppendLine($"   centerPos={centerPos * 304.8:F1}mm");
                            beamDbg.AppendLine($"   -> left ref: {(structLeft != null ? $"pos={structLeftPos * 304.8:F1}mm" : "KHÔNG có")}");
                            beamDbg.AppendLine($"   -> right ref: {(structRight != null ? $"pos={structRightPos * 304.8:F1}mm" : "KHÔNG có")}");
                        }
                    }

                    if (structLeft != null) allRefItems.Add((structLeftPos, structLeft, true));
                    if (structRight != null) allRefItems.Add((structRightPos, structRight, true));
                }

                if (DebugBeamRefs && pickedBeams.Any())
                    TaskDialog.Show("Debug Beam Refs", beamDbg.ToString());

                foreach (var info in infos)
                    allRefItems.Add((info.AxisPos, info.CenterRef, false));

                allRefItems.Sort((a, b) => a.pos.CompareTo(b.pos));

                const double dupTolFt = 2.0 / 304.8;
                var deduped = new List<(double pos, Reference rf, bool isSupport)>();
                foreach (var item in allRefItems)
                {
                    if (deduped.Count == 0 || Math.Abs(item.pos - deduped.Last().pos) > dupTolFt)
                        deduped.Add(item);
                }

                // Bỏ đai đơn "cô lập": cả 2 bên đều là đai đơn (không có cột/dầm kề)
                // Chỉ giữ đai đơn nếu có ít nhất 1 bên (trái hoặc phải) là cột/dầm
                var filtered = new List<(double pos, Reference rf)>();
                for (int i = 0; i < deduped.Count; i++)
                {
                    if (deduped[i].isSupport)
                    {
                        filtered.Add((deduped[i].pos, deduped[i].rf));
                        continue;
                    }

                    bool leftIsSupport = i > 0 && deduped[i - 1].isSupport;
                    bool rightIsSupport = i < deduped.Count - 1 && deduped[i + 1].isSupport;

                    if (leftIsSupport || rightIsSupport)
                        filtered.Add((deduped[i].pos, deduped[i].rf));
                    // else: bỏ qua – đai đơn cô lập giữa 2 đai đơn khác
                }

                var dedupedFinal = filtered;

                if (dedupedFinal.Count < 2)
                {
                    var dbg = new System.Text.StringBuilder();
                    dbg.AppendLine($"Cột picked: {pickedCols.Count}");
                    dbg.AppendLine($"Dầm picked: {pickedBeams.Count}");
                    dbg.AppendLine($"Stirrup (infos): {infos.Count}");
                    dbg.AppendLine($"allRefItems (trước dedup): {allRefItems.Count}");
                    dbg.AppendLine($"  - support refs: {allRefItems.Count(x => x.isSupport)}");
                    dbg.AppendLine($"  - stirrup refs: {allRefItems.Count(x => !x.isSupport)}");
                    dbg.AppendLine($"deduped: {deduped.Count}");
                    dbg.AppendLine($"  - support: {deduped.Count(x => x.isSupport)}");
                    dbg.AppendLine($"  - stirrup: {deduped.Count(x => !x.isSupport)}");
                    dbg.AppendLine($"filtered (final): {dedupedFinal.Count}");
                    TaskDialog.Show("Debug", dbg.ToString());

                    TaskDialog.Show("Lỗi", "Không đủ ref để tạo dimension (sau khi lọc đai cô lập).");
                    return Result.Failed;
                }

                var refs = new ReferenceArray();
                foreach (var item in dedupedFinal) refs.Append(item.rf);

                if (DebugBeamRefs)
                {
                    var refDbg = new System.Text.StringBuilder();
                    refDbg.AppendLine($"Đã có {dedupedFinal.Count} ref hợp lệ. Chi tiết:");
                    foreach (var item in dedupedFinal)
                    {
                        string typeStr;
                        try { typeStr = item.rf.ElementReferenceType.ToString(); }
                        catch (Exception exType) { typeStr = $"ERR: {exType.Message}"; }
                        refDbg.AppendLine($"  pos={item.pos * 304.8:F1}mm | Type={typeStr}");
                    }
                    refDbg.AppendLine("\nTiếp theo: Click 1 điểm trên view để đặt đường dim.");
                    TaskDialog.Show("Debug – Ref Types", refDbg.ToString());
                }

                // 4b. Tự set Work Plane theo view hiện tại, tránh lỗi
                // "Không có work plane hiện hành" khi PickPoint trên view không
                // có sẵn sketch plane (thường gặp ở Section/Elevation/3D View
                // chưa từng active work plane). Plane lấy theo hướng nhìn của
                // view (ViewDirection làm normal), đi qua Origin của view —
                // luôn song song mặt phẳng người dùng đang nhìn thấy, nên
                // PickPoint trả điểm đúng như mong đợi (không bị lệch theo
                // phương sâu của view).
                try
                {
                    using (var txWp = new Transaction(doc, "Set Work Plane cho Dim"))
                    {
                        txWp.Start();
                        Plane plane = Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
                        SketchPlane sp = SketchPlane.Create(doc, plane);
                        view.SketchPlane = sp;
                        txWp.Commit();
                    }
                }
                catch (Exception exWp)
                {
                    if (DebugBeamRefs)
                        TaskDialog.Show("Debug – Set Work Plane lỗi",
                            $"Không set được work plane tự động:\n{exWp.Message}\n" +
                            "Sẽ thử PickPoint trực tiếp, nếu vẫn lỗi work plane, " +
                            "hãy tự đặt Work Plane (Set Work Plane) trước khi chạy lệnh.");
                }

                // 5. Click điểm đặt dim
                XYZ pt;
                try
                {
                    pt = uidoc.Selection.PickPoint("Click đặt đường dim – Esc huỷ");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }
                catch (Exception exPick)
                {
                    TaskDialog.Show("Exception (PickPoint)", exPick.ToString());
                    message = exPick.Message;
                    return Result.Failed;
                }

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

                    ApplyBelow(dim, dedupedFinal, infos, multiRebars, doc, beamDir);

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

        // ── Lấy ref face cột (giữ nguyên logic cũ – dùng cho cột) ───────────────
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

        // ════════════════════════════════════════════════════════════════════
        // PROBE-BASED STRUCTURAL REF FINDER (name-free) — port từ
        // koike_DimBeamWithCover_Section. Tìm ref kết cấu (lõi) gần tâm nhất
        // mỗi bên của dầm vuông góc, bằng cách tạo Dimension TẠM (probe) từ
        // mặt bê tông ngoài cùng vào trong rồi rollback (không sửa model thật).
        //
        // KHÔNG cần biết tên ref / tên reference plane nào trong family.
        // Toàn bộ pool ứng viên được build tự động qua GatherAllCandidates.
        // ════════════════════════════════════════════════════════════════════

        // Cache theo Family.Id: tên mọi reference plane trong family (đọc 1 lần qua EditFamily).
        private static readonly Dictionary<int, List<string>> _refPlaneNameCache =
            new Dictionary<int, List<string>>();

        // Trả về (ref kết cấu trái, pos trái, ref kết cấu phải, pos phải) theo beamDir.
        // Nếu không tìm được bên nào, trả về (null, 0, null, 0) → caller tự fallback.
        private static (Reference left, double leftPos, Reference right, double rightPos)
            GetBeamStructuralRefs(Document doc, View view, FamilyInstance beam, XYZ beamDir)
        {
            ResolveBeamSideFaceRefs(beam, beamDir,
                out Reference outerLeft, out double outerLeftPos,
                out Reference outerRight, out double outerRightPos);

            if (outerLeft == null && outerRight == null)
                return (null, 0, null, 0);

            List<Reference> pool = GatherAllCandidates(doc, view, beam);

            BoundingBoxXYZ bb = beam.get_BoundingBox(null);
            if (bb == null) return (null, 0, null, 0);
            XYZ origin = (bb.Min + bb.Max) * 0.5;

            Reference structLeft = null, structRight = null;
            double structLeftPos = 0, structRightPos = 0;

            using (Transaction pt = new Transaction(doc, "Probe beam structural ref"))
            {
                pt.Start();
                Plane pl = Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
                view.SketchPlane = SketchPlane.Create(doc, pl);

                double cap = (outerLeft != null && outerRight != null)
                    ? HalfSpan(doc, view, outerLeft, outerRight, origin, beamDir)
                    : 200.0 / 304.8;

                if (outerLeft != null)
                {
                    var (r, d) = NearestInward(doc, view, outerLeft, cap, pool, origin, beamDir);
                    if (r != null)
                    {
                        structLeft = r;
                        structLeftPos = outerLeftPos + d;   // đi vào trong = +beamDir từ mặt trái
                    }
                    else
                    {
                        // Không có ref "đắp thêm" tách biệt (dầm đơn giản, không vai/console)
                        // → outer CHÍNH LÀ mặt kết cấu thật, dùng luôn.
                        structLeft = outerLeft;
                        structLeftPos = outerLeftPos;
                    }
                }
                if (outerRight != null)
                {
                    var (r, d) = NearestInward(doc, view, outerRight, cap, pool, origin, beamDir);
                    if (r != null)
                    {
                        structRight = r;
                        structRightPos = outerRightPos - d; // đi vào trong = -beamDir từ mặt phải
                    }
                    else
                    {
                        structRight = outerRight;
                        structRightPos = outerRightPos;
                    }
                }

                pt.RollBack();
            }

            return (structLeft, structLeftPos, structRight, structRightPos);
        }

        // Tìm 2 mặt bê tông NGOÀI CÙNG (planar face, normal ‖ beamDir) — không cần tên ref,
        // chỉ dựa vào hình học (quét toàn bộ Solid trong geometry, kể cả qua GeometryInstance).
        private static void ResolveBeamSideFaceRefs(
            FamilyInstance beam, XYZ beamDir,
            out Reference outerLeft, out double outerLeftPos,
            out Reference outerRight, out double outerRightPos)
        {
            outerLeft = outerRight = null;
            const double tol = 0.85;

            Options opt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true };
            GeometryElement ge;
            try { ge = beam.get_Geometry(opt); } catch { ge = null; }

            Reference foundLeft = null, foundRight = null;
            double foundLt = double.MaxValue, foundRt = double.MinValue;

            void Consider(Reference r, double pos)
            {
                if (r == null) return;
                if (pos < foundLt) { foundLt = pos; foundLeft = r; }
                if (pos > foundRt) { foundRt = pos; foundRight = r; }
            }

            void Walk(GeometryElement geomEl, Transform xf)
            {
                if (geomEl == null) return;
                foreach (GeometryObject go in geomEl)
                {
                    if (go is GeometryInstance gi)
                    {
                        Walk(gi.GetSymbolGeometry(), gi.Transform);
                    }
                    else if (go is Solid s)
                    {
                        // Case 1: dầm chạy DỌC theo beamDir trong view (mặt cắt ngang dầm
                        // vuông góc beamDir) → mặt bê tông ngoài là PlanarFace có normal ‖ beamDir.
                        if (s.Faces != null)
                        {
                            foreach (Face f in s.Faces)
                            {
                                if (!(f is PlanarFace pf) || pf.Reference == null) continue;
                                XYZ n = xf.OfVector(pf.FaceNormal).Normalize();
                                if (Math.Abs(n.DotProduct(beamDir)) < tol) continue;

                                XYZ p = xf.OfPoint(pf.Origin);
                                Consider(pf.Reference, p.DotProduct(beamDir));
                            }
                        }

                        // Case 2: dầm chạy VUÔNG GÓC mặt giấy / xuyên qua view (trục dầm dọc
                        // theo ViewDirection, bị cut plane cắt ngang, hiển thị như profile cắt
                        // 2D). Lúc này KHÔNG có face nào normal ‖ beamDir — mặt bê tông ngoài
                        // chỉ lộ ra dưới dạng EDGE thẳng chạy ‖ beamDir (cạnh biên trái/phải
                        // của hình chữ nhật cắt trong view). Đây là trường hợp phổ biến với
                        // dầm/cột vuông góc được pick làm "support" trong view mặt cắt dọc
                        // theo dầm chính.
                        if (s.Edges != null)
                        {
                            foreach (Edge edge in s.Edges)
                            {
                                if (edge?.Reference == null) continue;
                                Curve ec;
                                try { ec = edge.AsCurve(); } catch { continue; }
                                if (!(ec is Line)) continue;

                                XYZ p0 = xf.OfPoint(ec.GetEndPoint(0));
                                XYZ p1 = xf.OfPoint(ec.GetEndPoint(1));
                                XYZ edir = p1 - p0;
                                if (edir.GetLength() < 1e-9) continue;
                                edir = edir.Normalize();
                                if (Math.Abs(edir.DotProduct(beamDir)) < tol) continue;

                                XYZ mid = (p0 + p1) * 0.5;
                                Consider(edge.Reference, mid.DotProduct(beamDir));
                            }
                        }
                    }
                }
            }

            Walk(ge, Transform.Identity);

            outerLeft = foundLeft;
            outerRight = foundRight;
            outerLeftPos = foundLt == double.MaxValue ? 0 : foundLt;
            outerRightPos = foundRt == double.MinValue ? 0 : foundRt;
        }

        // Pool ứng viên name-free: ref-plane theo FamilyInstanceReferenceType chuẩn +
        // ref-plane TỰ KHÁM PHÁ tên qua EditFamily (không cần bạn gõ tên) + face/edge
        // từ geometry (cả default geometry và geometry theo view).
        private static List<Reference> GatherAllCandidates(Document doc, View view, FamilyInstance fi)
        {
            var pool = new List<Reference>();
            var seen = new HashSet<string>();
            Action<Reference> add = r =>
            {
                if (r == null) return;
                try
                {
                    string s = r.ConvertToStableRepresentation(doc);
                    if (!string.IsNullOrEmpty(s) && seen.Add(s)) pool.Add(r);
                }
                catch { }
            };

            // 1) Ref gắn built-in type (Left/Right/Front/Back/Top/Bottom...)
            foreach (FamilyInstanceReferenceType t in Enum.GetValues(typeof(FamilyInstanceReferenceType)))
            {
                IList<Reference> rs;
                try { rs = fi.GetReferences(t); } catch { continue; }
                if (rs != null) foreach (Reference r in rs) add(r);
            }

            // 2) MỌI reference plane có tên trong family (khám phá tên tự động qua
            //    EditFamily) → GetReferenceByName. Bắt được các ref-plane chỉ-có-tên
            //    mà GetReferences/geometry bỏ sót. KHÔNG cần biết trước tên nào.
            foreach (string nm in GetFamilyReferencePlaneNames(doc, fi))
            {
                try { add(fi.GetReferenceByName(nm)); } catch { }
            }

            // 3) Mặt/cạnh/đường từ geometry mặc định
            try
            {
                Options opt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true };
                GeometryElement ge = fi.get_Geometry(opt);
                if (ge != null) CollectGeomRefs(ge, add);
            }
            catch { }

            // 4) Geometry THEO VIEW — bắt thêm line vẽ trong family (vd nét đứt thể hiện
            //    lớp tăng cường) khi plane tương ứng để "Not a Reference".
            try
            {
                Options vopt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true, View = view };
                GeometryElement vge = fi.get_Geometry(vopt);
                if (vge != null) CollectGeomRefs(vge, add);
            }
            catch { }

            return pool;
        }

        private static List<string> GetFamilyReferencePlaneNames(Document doc, FamilyInstance fi)
        {
            Family fam = fi.Symbol?.Family;
            if (fam == null) return new List<string>();

            int key = fam.Id.IntegerValue;
            if (_refPlaneNameCache.TryGetValue(key, out List<string> cached)) return cached;

            var names = new List<string>();
            try
            {
                if (fam.IsEditable)
                {
                    Document fdoc = doc.EditFamily(fam);
                    try
                    {
                        foreach (ReferencePlane rp in new FilteredElementCollector(fdoc)
                                     .OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>())
                        {
                            if (!string.IsNullOrEmpty(rp.Name)) names.Add(rp.Name);
                        }
                    }
                    finally { fdoc.Close(false); }
                }
            }
            catch { }

            _refPlaneNameCache[key] = names;
            return names;
        }

        private static void CollectGeomRefs(GeometryElement ge, Action<Reference> add)
        {
            foreach (GeometryObject go in ge)
            {
                if (go is GeometryInstance gi)
                {
                    GeometryElement sym = gi.GetSymbolGeometry();
                    if (sym != null) CollectGeomRefs(sym, add);
                }
                else if (go is Solid s)
                {
                    foreach (Face f in s.Faces) if (f is PlanarFace pf) add(pf.Reference);
                    foreach (Edge ed in s.Edges) if (ed.AsCurve() is Line) add(ed.Reference);
                }
                else if (go is Curve cv) add(cv.Reference);
            }
        }

        // Nửa khoảng cách giữa 2 mặt đối diện (ft). Trừ 1mm để loại đúng mặt phẳng tâm.
        // Fallback 200mm nếu không đo được (probe thất bại).
        private static double HalfSpan(Document doc, View view, Reference a, Reference b, XYZ origin, XYZ dir)
        {
            double? span = ProbeVal(doc, view, a, b, origin, dir);
            return span.HasValue && span.Value > 2.0 / 304.8
                ? span.Value / 2.0 - 1.0 / 304.8
                : 200.0 / 304.8;
        }

        // Dò từ mặt ngoài VÀO TRONG: trả (ref, khoảng cách) gần nhất có dim>0 và ≤ cap
        // (bỏ ref trùng dim≈0, tức ref trùng mặt ngoài). cap = nửa bề rộng dầm
        // (đo bằng probe giữa 2 mặt ngoài) → loại tâm & mặt đối diện, KHÔNG cần param.
        // ƯU TIÊN reference LINEAR (line/edge) hơn SURFACE (plane) khi cùng vị trí →
        // dim bắt vào line nét đứt thật, tránh hiện grip mũi tên kéo của weak-ref plane.
        private static (Reference rf, double dist) NearestInward(
            Document doc, View view, Reference outer, double cap,
            List<Reference> pool, XYZ origin, XYZ dir)
        {
            if (outer == null) return (null, 0);

            double tol = 1.0 / 304.8;
            double near = 2.0 / 304.8; // gom các ref ~cùng vị trí

            var hits = new List<(double d, Reference r, bool linear)>();
            foreach (Reference c in pool)
            {
                double? v = ProbeVal(doc, view, outer, c, origin, dir);
                if (!v.HasValue) continue;
                double d = v.Value;
                if (d <= tol || d > cap) continue;

                bool linear = false;
                try { linear = c.ElementReferenceType == ElementReferenceType.REFERENCE_TYPE_LINEAR; }
                catch { }
                hits.Add((d, c, linear));
            }
            if (hits.Count == 0) return (null, 0);

            double dMin = double.MaxValue;
            foreach (var h in hits) if (h.d < dMin) dMin = h.d;

            // Trong cụm gần nhất (±near): chọn LINEAR trước, rồi gần hơn trước.
            Reference best = null; bool bestLinear = false; double bestD = double.MaxValue;
            foreach (var h in hits)
            {
                if (h.d > dMin + near) continue;
                bool better = (h.linear && !bestLinear)
                           || (h.linear == bestLinear && h.d < bestD);
                if (best == null || better) { best = h.r; bestLinear = h.linear; bestD = h.d; }
            }
            return (best, bestD);
        }

        // Giá trị dim [a,b] (feet) hoặc null nếu không tạo được (probe trong transaction tạm).
        private static double? ProbeVal(Document doc, View view, Reference a, Reference b, XYZ origin, XYZ dir)
        {
            Dimension d = MakeOneDim(doc, view, a, b, origin, dir);
            if (d == null) return null;
            doc.Regenerate();
            return d.Value;
        }

        private static Dimension MakeOneDim(Document doc, View view, Reference a, Reference b, XYZ origin, XYZ dir)
        {
            if (a == null || b == null) return null;
            ReferenceArray refs = new ReferenceArray();
            refs.Append(a);
            refs.Append(b);
            try { return doc.Create.NewDimension(view, Line.CreateUnbound(origin, dir), refs); }
            catch { return null; }
        }

        // ── Lấy TẤT CẢ ref (mặt/face + cạnh/edge + đường/curve) của 1
        //    FamilyInstance bằng cách quét trực tiếp Geometry, KHÔNG cần biết
        //    tên loại ref (FamilyInstanceReferenceType) ────────────────────────
        // [FALLBACK #1 khi probe rỗng] Khác hẳn GetAllFaceRefs/GetFaceRef: không
        // gọi GetReferences() theo Left/Right/Front/Back, mà lấy Geometry với
        // ComputeReferences=true rồi đọc thuộc tính .Reference trên từng Face,
        // Edge, và Curve tìm được. Nhờ vậy không bỏ sót ref nào dù family đặt
        // ref dưới dạng reference line/plane tự do, mặt phụ, hay bất kỳ kiểu nào
        // không thuộc 4 loại chuẩn — chỉ cần ref đó "có thật" trong geometry.
        //
        // 2 trường hợp hình học khác nhau được xử lý:
        //  1) Dầm chạy DỌC theo beamDir (mặt cắt ngang dầm vuông góc beamDir):
        //     ref cần lấy là PlanarFace có normal song song beamDir.
        //  2) Dầm chạy VUÔNG GÓC mặt giấy / xuyên qua view (bị view's cut plane
        //     cắt ngang, hiển thị như 1 profile cắt 2D): mặt thật của dầm nằm
        //     dọc theo ViewDirection, không có PlanarFace nào normal song song
        //     beamDir. Ref cần lấy lúc này là EDGE của solid chạy SONG SONG
        //     beamDir (giao tuyến giữa 2 mặt bên dầm) – đây chính là ref Revit
        //     dùng để vẽ 2 cạnh trái/phải của hình chữ nhật cắt trong view.
        //
        // pos của mỗi ref được tính từ TOẠ ĐỘ THẬT của face/edge/curve đó
        // (không phải ước lượng theo bbox như GetAllFaceRefs), nên chính xác
        // hơn để so sánh "gần tâm nhất".
        private List<(double pos, Reference rf)> GetAllRefsFromGeometry(FamilyInstance elem, XYZ beamDir)
        {
            var result = new List<(double pos, Reference rf)>();
            if (elem == null) return result;

            const double normalTol = 0.85; // mặt được coi là vuông góc beamDir nếu |normal·beamDir| > tol

            Options opts = new Options
            {
                ComputeReferences = true,
                IncludeNonVisibleObjects = true,
                DetailLevel = ViewDetailLevel.Fine
            };

            GeometryElement geomElem;
            try { geomElem = elem.get_Geometry(opts); }
            catch { return result; }
            if (geomElem == null) return result;

            // Lọc bỏ các Reference KHÔNG phải geometric reference hợp lệ cho
            // NewDimension (ví dụ Reference.ElementReferenceType ==
            // REFERENCE_TYPE_NONE – thường gặp ở 1 số edge/curve không thuộc
            // hẳn về 1 face cụ thể). NewDimension throw ArgumentException nếu
            // bất kỳ ref nào trong ReferenceArray không hợp lệ kiểu này.
            bool IsValidGeometricRef(Reference rf)
            {
                if (rf == null) return false;
                try
                {
                    return rf.ElementReferenceType != ElementReferenceType.REFERENCE_TYPE_NONE;
                }
                catch
                {
                    // Nếu không đọc được ElementReferenceType (hiếm), an toàn
                    // hơn là loại bỏ ref đó thay vì giữ lại gây lỗi khi dim.
                    return false;
                }
            }

            void ProcessGeometryElement(GeometryElement ge)
            {
                foreach (GeometryObject obj in ge)
                {
                    switch (obj)
                    {
                        case Solid solid:
                            if (solid.Faces == null) break;
                            foreach (Face face in solid.Faces)
                            {
                                if (face?.Reference == null) continue;
                                if (!IsValidGeometricRef(face.Reference)) continue;

                                // Chỉ xét mặt phẳng (planar) – mặt cong không có 1 normal cố định
                                if (face is PlanarFace pf)
                                {
                                    XYZ normal = pf.FaceNormal.Normalize();
                                    if (Math.Abs(normal.DotProduct(beamDir)) < normalTol) continue;
                                    double pos = pf.Origin.DotProduct(beamDir);
                                    result.Add((pos, face.Reference));
                                }
                            }

                            // Quét EDGE của solid – bắt trường hợp dầm chạy
                            // VUÔNG GÓC mặt giấy (xuyên qua view, bị view's cut
                            // plane cắt ngang). Khi đó mặt cắt 2D hiển thị trong
                            // view không phải là 1 PlanarFace có normal song
                            // song beamDir (vì mặt thật của dầm nằm dọc theo
                            // ViewDirection, không phải beamDir) – ref cần lấy
                            // nằm trên EDGE dọc theo trục dầm (giao tuyến giữa
                            // 2 mặt bên dầm), chạy song song beamDir trong mặt
                            // phẳng cắt. Edge.Reference của các cạnh này chính
                            // là ref Revit dùng để vẽ đường biên cắt trong view.
                            if (solid.Edges != null)
                            {
                                foreach (Edge edge in solid.Edges)
                                {
                                    if (edge?.Reference == null) continue;
                                    if (!IsValidGeometricRef(edge.Reference)) continue;

                                    Curve ec;
                                    try { ec = edge.AsCurve(); }
                                    catch { continue; }
                                    if (ec == null) continue;

                                    XYZ p0, p1;
                                    try
                                    {
                                        p0 = ec.GetEndPoint(0);
                                        p1 = ec.GetEndPoint(1);
                                    }
                                    catch { continue; }

                                    XYZ edir = p1 - p0;
                                    if (edir.GetLength() < 1e-9) continue;
                                    edir = edir.Normalize();

                                    // Chỉ nhận edge gần như SONG SONG beamDir
                                    // (đây là cạnh dọc theo trục dầm tại mặt
                                    // cắt – tương ứng mép trái/phải của dầm
                                    // hiển thị trong view).
                                    if (Math.Abs(edir.DotProduct(beamDir)) < normalTol) continue;

                                    double pos = ((p0 + p1) * 0.5).DotProduct(beamDir);
                                    result.Add((pos, edge.Reference));
                                }
                            }
                            break;

                        case Curve curve:
                            if (curve.Reference == null) break;
                            if (!IsValidGeometricRef(curve.Reference)) break;
                            // Đường ref (reference line) – lấy điểm giữa để tính pos.
                            // Chỉ nhận nếu đường gần như vuông góc beamDir (đường biên
                            // mặt cắt ngang dầm thường nằm trong mặt phẳng vuông góc đó).
                            try
                            {
                                XYZ p0 = curve.GetEndPoint(0);
                                XYZ p1 = curve.GetEndPoint(1);
                                XYZ dir = (p1 - p0);
                                if (dir.GetLength() < 1e-9) break;
                                dir = dir.Normalize();
                                // Nếu đường gần như NẰM TRONG mặt phẳng vuông góc beamDir,
                                // thì dir sẽ gần vuông góc beamDir (dot nhỏ).
                                if (Math.Abs(dir.DotProduct(beamDir)) > 0.3) break;
                                double pos = ((p0 + p1) * 0.5).DotProduct(beamDir);
                                result.Add((pos, curve.Reference));
                            }
                            catch { }
                            break;

                        case GeometryInstance gi:
                            ProcessGeometryElement(gi.GetInstanceGeometry());
                            break;
                    }
                }
            }

            ProcessGeometryElement(geomElem);

            // Gộp các ref trùng vị trí (mặt bị tách thành nhiều face nhỏ,
            // hoặc nhiều edge cùng nằm trên 1 mặt phẳng) → giữ 1 ref đại diện
            const double mergeTolFt = 2.0 / 304.8;
            result.Sort((a, b) => a.pos.CompareTo(b.pos));
            var merged = new List<(double pos, Reference rf)>();
            foreach (var item in result)
            {
                if (merged.Count > 0 && Math.Abs(item.pos - merged.Last().pos) < mergeTolFt)
                    continue;
                merged.Add(item);
            }

            return merged;
        }

        // ── Lấy TẤT CẢ ref mặt (Left/Right/Front/Back) của 1 FamilyInstance ──────
        // [FALLBACK #2, dự phòng cuối] Cần biết tên FamilyInstanceReferenceType
        // (đây là enum chuẩn Revit, không phải tên người dùng đặt trong family).
        // Dùng khi cả probe lẫn GetAllRefsFromGeometry không tìm được ref nào
        // (ví dụ geometry không compute được reference vì lý do khác).
        // Khác với GetFaceRef (chỉ lấy 1 ref tốt nhất theo min/max), hàm này lấy
        // TOÀN BỘ ref khả dụng theo từng hướng song song beamDir, kể cả khi
        // GetReferences trả về nhiều ref cho cùng 1 loại (ví dụ ref kết cấu +
        // ref của phần bê tông đắp thêm/console nằm cùng hướng Left/Right).
        // pos gán cho mỗi ref là vị trí biên (min/max bbox) theo hướng đó —
        // chỉ dùng để XÁC ĐỊNH PHE (trái/phải so với tâm), không phải vị trí
        // hình học thật của từng ref riêng lẻ (vì Reference không tự cho biết
        // toạ độ chính xác mà không "resolve" qua geometry).
        private List<(double pos, Reference rf)> GetAllFaceRefs(FamilyInstance elem, XYZ beamDir)
        {
            var result = new List<(double pos, Reference rf)>();
            if (elem == null) return result;

            Transform tf = elem.GetTransform();
            XYZ xDir = tf.BasisX.Normalize();
            XYZ yDir = tf.BasisY.Normalize();

            BoundingBoxXYZ bb = elem.get_BoundingBox(null);
            if (bb == null) return result;

            double minPos = Math.Min(bb.Min.DotProduct(beamDir), bb.Max.DotProduct(beamDir));
            double maxPos = Math.Max(bb.Min.DotProduct(beamDir), bb.Max.DotProduct(beamDir));

            const double parallelTol = 0.85; // nới hơn GetFaceRef, phòng dầm hơi xoay

            var refTypeInfo = new[]
            {
                (FamilyInstanceReferenceType.Left,   -1, true),
                (FamilyInstanceReferenceType.Right,   1, true),
                (FamilyInstanceReferenceType.Front,  -1, false),
                (FamilyInstanceReferenceType.Back,    1, false),
            };

            foreach (var (refType, sign, isX) in refTypeInfo)
            {
                XYZ normal = (isX ? xDir : yDir) * sign;
                if (Math.Abs(normal.DotProduct(beamDir)) < parallelTol) continue;

                IList<Reference> refList;
                try { refList = elem.GetReferences(refType); }
                catch { continue; }

                if (refList == null || refList.Count == 0) continue;

                bool isMaxSide = normal.DotProduct(beamDir) > 0;
                double approxPos = isMaxSide ? maxPos : minPos;

                // Lấy TẤT CẢ ref trong list (không chỉ ref đầu tiên), vì có thể
                // có nhiều ref trùng loại ở cùng hướng (kết cấu + đắp thêm).
                foreach (var rf in refList)
                {
                    if (rf == null) continue;
                    result.Add((approxPos, rf));
                }
            }

            return result;
        }

        // ── Từ list ref (gồm ref kết cấu mép trái/phải + có thể có ref TIM dầm
        //    + ref đắp thêm), chọn ra ref TRÁI và ref PHẢI gần tâm nhất, sau khi
        //    đã loại bỏ ref nằm SÁT centerPos (chính là ref tim/centerline) ─────
        // [Chỉ dùng trong nhánh fallback] Lý do cần loại ref tim trước:
        // Nhiều family dầm có 3 ref theo phương ngang: mép trái, TIM, mép phải.
        // Nếu bbox-center trùng (hoặc rất gần) ref tim, thì áp "gần tâm nhất mỗi
        // bên" sẽ vô tình chọn luôn ref tim làm 1 trong 2 mốc (vì nó gần center
        // nhất), bỏ sót mép kết cấu thật ở phía đối diện. Do đó: trước khi so
        // sánh trái/phải, loại các ref có |pos - centerPos| < centerTolFt — đây
        // là ref tim, không phải mép kết cấu. Sau khi loại, ref gần tâm nhất ở
        // MỖI BÊN còn lại mới là mép kết cấu thật (ref đắp thêm – nếu có – luôn
        // nằm xa tâm hơn mép kết cấu nên không bị chọn nhầm).
        private ((double pos, Reference rf) left, (double pos, Reference rf) right)
            PickStructuralRefs(List<(double pos, Reference rf)> allRefs, double centerPos)
        {
            // Ngưỡng coi 1 ref là "ref tim" trùng tâm – nới đủ rộng để bắt được
            // sai số làm tròn bbox/geometry, nhưng vẫn nhỏ hơn khoảng cách thật
            // giữa tim và mép kết cấu của hầu hết tiết diện dầm (thường ≥ 50mm).
            const double centerTolFt = 20.0 / 304.8; // 20mm

            var filtered = allRefs
                .Where(r => Math.Abs(r.pos - centerPos) >= centerTolFt)
                .ToList();

            // Nếu lọc xong không còn gì (toàn bộ ref đều sát tâm – trường hợp lạ),
            // fallback dùng lại allRefs gốc để tránh trả về rỗng hoàn toàn.
            if (filtered.Count == 0) filtered = allRefs;

            var leftCandidates = filtered
                .Where(r => r.pos < centerPos)
                .OrderByDescending(r => r.pos) // gần tâm nhất = pos lớn nhất trong các pos < center
                .ToList();

            var rightCandidates = filtered
                .Where(r => r.pos > centerPos)
                .OrderBy(r => r.pos) // gần tâm nhất = pos nhỏ nhất trong các pos > center
                .ToList();

            (double pos, Reference rf) left = leftCandidates.Count > 0
                ? leftCandidates[0] : (0, null);
            (double pos, Reference rf) right = rightCandidates.Count > 0
                ? rightCandidates[0] : (0, null);

            return (left, right);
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