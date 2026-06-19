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
        // Bật/tắt TaskDialog debug ref dầm khi cần kiểm tra.
        private const bool DebugBeamRefs = true;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            View view = doc.ActiveView;
            XYZ beamDir = view.RightDirection.Normalize();

            try
            {
                EnsureViewWorkPlane(doc, view);

                // 0. Pick group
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
                const double posTolFt = 5.0 / 304.8; // 5mm
                var grouped = new List<StirrupInfo>();
                foreach (var info in infos)
                {
                    if (grouped.Count > 0 &&
                        Math.Abs(info.AxisPos - grouped.Last().AxisPos) < posTolFt)
                        continue;
                    grouped.Add(info);
                }
                infos = grouped;

                if (infos.Count < 2)
                {
                    TaskDialog.Show("Lỗi", $"Chỉ lấy được {infos.Count} ref hợp lệ.");
                    return Result.Failed;
                }

                // 3. Pick cột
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

                // 3b. Pick dầm vuông góc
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

                // Cột — giữ nguyên logic cũ (đã chạy ổn)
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

                // Dầm vuông góc view — tự dò 2 ref kết cấu theo kiểu CUONG_DimBeam:
                // lấy mặt bê tông ngoài, gom candidate ref, rồi probe dimension tạm
                // để tìm ref gần nhất phía trong. Không phụ thuộc tên ref trong family.
                var beamDbg = DebugBeamRefs ? new System.Text.StringBuilder() : null;

                foreach (var beam in pickedBeams)
                {
                    BoundingBoxXYZ bb = beam.get_BoundingBox(null);
                    if (bb == null)
                    {
                        if (DebugBeamRefs) beamDbg.AppendLine($"Beam {beam.Id}: BoundingBox null, bỏ qua");
                        continue;
                    }
                    double centerPos = ((bb.Min + bb.Max) * 0.5).DotProduct(beamDir);

                    if (DebugBeamRefs)
                        beamDbg.AppendLine($"Beam {beam.Id}: centerPos={centerPos * 304.8:F1}mm");

                    var picked = GetPerpendicularBeamStructuralRefs(
                        doc,
                        view,
                        beam,
                        beamDir,
                        centerPos,
                        DebugBeamRefs ? beamDbg : null);

                    if (DebugBeamRefs)
                    {
                        beamDbg.AppendLine($"   -> structural left: {(picked.left.rf != null ? $"pos={picked.left.pos * 304.8:F1}mm" : "KHÔNG có")}");
                        beamDbg.AppendLine($"   -> structural right: {(picked.right.rf != null ? $"pos={picked.right.pos * 304.8:F1}mm" : "KHÔNG có")}");
                    }

                    if (picked.left.rf != null) allRefItems.Add((picked.left.pos, picked.left.rf, true));
                    if (picked.right.rf != null) allRefItems.Add((picked.right.pos, picked.right.rf, true));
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

                Line dimLine = Line.CreateUnbound(pt, beamDir);

                // 6. Tạo dim + gán Below
                using (var tx = new Transaction(doc, "Dim Thép Đai"))
                {
                    tx.Start();

                    List<(double pos, Reference rf)> finalRefs =
                        NormalizeAndFilterDimensionRefs(
                            doc,
                            view,
                            dimLine,
                            dedupedFinal);

                    if (finalRefs.Count < 2)
                    {
                        tx.RollBack();
                        TaskDialog.Show("Lỗi", "Không đủ geometric reference để tạo dimension.");
                        return Result.Failed;
                    }

                    var refs = new ReferenceArray();
                    foreach (var item in finalRefs)
                        refs.Append(item.rf);

                    Dimension dim = doc.Create.NewDimension(view, dimLine, refs);
                    if (dim == null)
                    {
                        TaskDialog.Show("Lỗi", "NewDimension trả về null.");
                        tx.RollBack();
                        return Result.Failed;
                    }

                    ApplyBelow(dim, finalRefs, infos, multiRebars, doc, beamDir);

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

        private List<(double pos, Reference rf)> NormalizeAndFilterDimensionRefs(
            Document doc,
            View view,
            Line dimLine,
            List<(double pos, Reference rf)> refs)
        {
            var normalized = new List<(double pos, Reference rf)>();

            foreach (var item in refs)
            {
                Reference parsed = NormalizeReference(doc, item.rf);
                if (parsed != null)
                    normalized.Add((item.pos, parsed));
            }

            if (normalized.Count < 2)
                return normalized;

            bool[,] canPair = new bool[normalized.Count, normalized.Count];
            var rejected = new List<double>();

            for (int i = 0; i < normalized.Count; i++)
            {
                for (int j = i + 1; j < normalized.Count; j++)
                {
                    if (CanCreateProbeDimension(doc, view, dimLine, normalized[i].rf, normalized[j].rf))
                    {
                        canPair[i, j] = true;
                        canPair[j, i] = true;
                    }
                }
            }

            HashSet<int> goodIndexes = GetLargestCompatibleComponent(canPair, normalized.Count);

            var result = new List<(double pos, Reference rf)>();
            for (int i = 0; i < normalized.Count; i++)
            {
                if (goodIndexes.Contains(i))
                    result.Add(normalized[i]);
                else
                    rejected.Add(normalized[i].pos);
            }

            if (DebugBeamRefs && rejected.Count > 0)
            {
                var dbg = new System.Text.StringBuilder();
                dbg.AppendLine("Loại ref không tạo được probe dimension:");
                foreach (double pos in rejected)
                    dbg.AppendLine($"  pos={pos * 304.8:F1}mm");
                TaskDialog.Show("Debug - Rejected Refs", dbg.ToString());
            }

            return result;
        }

        private HashSet<int> GetLargestCompatibleComponent(
            bool[,] canPair,
            int count)
        {
            var visited = new bool[count];
            var best = new HashSet<int>();

            for (int i = 0; i < count; i++)
            {
                if (visited[i]) continue;

                var current = new HashSet<int>();
                var stack = new Stack<int>();
                stack.Push(i);
                visited[i] = true;

                while (stack.Count > 0)
                {
                    int index = stack.Pop();
                    current.Add(index);

                    for (int j = 0; j < count; j++)
                    {
                        if (visited[j] || !canPair[index, j]) continue;
                        visited[j] = true;
                        stack.Push(j);
                    }
                }

                if (current.Count > best.Count)
                    best = current;
            }

            if (best.Count < 2)
                return new HashSet<int>();

            return best;
        }

        private Reference NormalizeReference(
            Document doc,
            Reference rf)
        {
            if (rf == null) return null;

            try
            {
                string stable = rf.ConvertToStableRepresentation(doc);
                if (string.IsNullOrEmpty(stable)) return null;

                Reference parsed = Reference.ParseFromStableRepresentation(doc, stable);
                return parsed ?? rf;
            }
            catch
            {
                return rf;
            }
        }

        private bool CanCreateProbeDimension(
            Document doc,
            View view,
            Line dimLine,
            Reference a,
            Reference b)
        {
            if (a == null || b == null) return false;

            var ra = new ReferenceArray();
            ra.Append(a);
            ra.Append(b);

            SubTransaction subTx = new SubTransaction(doc);
            try
            {
                subTx.Start();

                Dimension dim = doc.Create.NewDimension(view, dimLine, ra);
                bool ok = dim != null;

                subTx.RollBack();
                return ok;
            }
            catch
            {
                try
                {
                    if (subTx.GetStatus() == TransactionStatus.Started)
                        subTx.RollBack();
                }
                catch { }

                return false;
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

        // ── Lấy ref face cột (giữ nguyên logic cũ – dùng cho cột, đã chạy ổn) ────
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
        // LẤY 2 REF KẾT CẤU DẦM VUÔNG GÓC VIEW — NAME-FREE
        //
        // Dựa trên CUONG_DimBeam: lấy mặt bê tông ngoài trái/phải theo hướng
        // dim, gom mọi candidate ref, tạo dimension tạm để đo từ mặt ngoài vào
        // trong, chọn ref gần nhất có khoảng cách hợp lệ. Nhờ vậy không cần
        // biết tên reference plane của family dầm.
        // ════════════════════════════════════════════════════════════════════
        private ((double pos, Reference rf) left, (double pos, Reference rf) right)
            GetPerpendicularBeamStructuralRefs(
                Document doc,
                View view,
                FamilyInstance beam,
                XYZ dimDir,
                double centerPos,
                System.Text.StringBuilder debug)
        {
            Reference outerLeft;
            Reference outerRight;
            double outerLeftPos;
            double outerRightPos;
            ResolveBeamOuterRefsOnDimAxis(
                beam,
                view,
                dimDir,
                out outerLeft,
                out outerRight,
                out outerLeftPos,
                out outerRightPos);

            List<Reference> candidates = GatherBeamReferenceCandidates(doc, view, beam);

            if (debug != null)
            {
                debug.AppendLine($"   outerLeft={(outerLeft != null ? "OK" : "NULL")}, outerRight={(outerRight != null ? "OK" : "NULL")}");
                debug.AppendLine($"   candidate refs={candidates.Count}");
            }

            var linearProfileRefs = GetBeamLinearProfileRefs(beam, view, dimDir, centerPos);
            if (debug != null)
                debug.AppendLine($"   linear profile refs={linearProfileRefs.Count}");

            var linearPicked = PickLinearProfileRefs(linearProfileRefs, centerPos);
            if (linearPicked.left.rf != null || linearPicked.right.rf != null)
            {
                return linearPicked;
            }

            if (debug != null)
                debug.AppendLine("   -> no valid LINEAR beam refs; skip SURFACE fallback");

            return ((0, null), (0, null));
        }

        private List<(double pos, Reference rf)> GetBeamLinearProfileRefs(
            FamilyInstance beam,
            View view,
            XYZ dimDir,
            double centerPos)
        {
            var result = new List<(double pos, Reference rf)>();
            var seen = new HashSet<string>();
            Document doc = beam.Document;
            XYZ viewDir = view.ViewDirection.Normalize();
            XYZ upDir = view.UpDirection.Normalize();

            Action<Reference, Curve, Transform> addCurveRef = (rf, curve, xf) =>
            {
                if (!IsRefValid(doc, rf)) return;

                try
                {
                    if (rf.ElementReferenceType != ElementReferenceType.REFERENCE_TYPE_LINEAR)
                        return;
                }
                catch { return; }

                try
                {
                    if (beam.GetGeometryObjectFromReference(rf) == null)
                        return;
                }
                catch { return; }

                XYZ p0;
                XYZ p1;
                try
                {
                    p0 = xf.OfPoint(curve.GetEndPoint(0));
                    p1 = xf.OfPoint(curve.GetEndPoint(1));
                }
                catch { return; }

                XYZ lineDir = p1 - p0;
                if (lineDir.GetLength() < 1e-9) return;
                lineDir = lineDir.Normalize();

                // Ref biên trái/phải của mặt cắt chạy trong mặt view và vuông góc hướng dim.
                if (Math.Abs(lineDir.DotProduct(viewDir)) > 0.3) return;
                if (Math.Abs(lineDir.DotProduct(dimDir)) > 0.3) return;
                if (Math.Abs(lineDir.DotProduct(upDir)) < 0.7) return;

                double pos = ((p0 + p1) * 0.5).DotProduct(dimDir);
                if (Math.Abs(pos - centerPos) < 20.0 / 304.8) return;

                string stable;
                try { stable = rf.ConvertToStableRepresentation(doc); }
                catch { return; }

                if (seen.Add(stable))
                    result.Add((pos, rf));
            };

            Action<GeometryElement, Transform> collect = null;
            collect = (ge, xf) =>
            {
                if (ge == null) return;

                foreach (GeometryObject go in ge)
                {
                    GeometryInstance gi = go as GeometryInstance;
                    if (gi != null)
                    {
                        collect(gi.GetSymbolGeometry(), gi.Transform);
                        continue;
                    }

                    Curve curve = go as Curve;
                    if (curve != null)
                    {
                        addCurveRef(curve.Reference, curve, xf);
                        continue;
                    }

                    Solid solid = go as Solid;
                    if (solid == null) continue;

                    foreach (Edge edge in solid.Edges)
                    {
                        Curve edgeCurve;
                        try { edgeCurve = edge.AsCurve(); }
                        catch { continue; }

                        addCurveRef(edge.Reference, edgeCurve, xf);
                    }
                }
            };

            foreach (bool useView in new[] { true, false })
            {
                try
                {
                    Options opt = useView
                        ? new Options
                        {
                            ComputeReferences = true,
                            IncludeNonVisibleObjects = true,
                            View = view
                        }
                        : new Options
                        {
                            ComputeReferences = true,
                            IncludeNonVisibleObjects = true,
                            DetailLevel = ViewDetailLevel.Fine
                        };

                    collect(beam.get_Geometry(opt), Transform.Identity);
                }
                catch { }
            }

            result.Sort((a, b) => a.pos.CompareTo(b.pos));

            const double mergeTol = 2.0 / 304.8;
            var merged = new List<(double pos, Reference rf)>();
            foreach (var item in result)
            {
                if (merged.Count > 0 && Math.Abs(item.pos - merged.Last().pos) < mergeTol)
                    continue;

                merged.Add(item);
            }

            return merged;
        }

        private ((double pos, Reference rf) left, (double pos, Reference rf) right)
            PickLinearProfileRefs(
                List<(double pos, Reference rf)> refs,
                double centerPos)
        {
            var left = refs
                .Where(x => x.pos < centerPos)
                .OrderByDescending(x => x.pos)
                .FirstOrDefault();

            var right = refs
                .Where(x => x.pos > centerPos)
                .OrderBy(x => x.pos)
                .FirstOrDefault();

            return (left, right);
        }

        private void ResolveBeamOuterRefsOnDimAxis(
            FamilyInstance beam,
            View view,
            XYZ dimDir,
            out Reference outerLeft,
            out Reference outerRight,
            out double outerLeftPos,
            out double outerRightPos)
        {
            outerLeft = null;
            outerRight = null;
            outerLeftPos = 0;
            outerRightPos = 0;

            XYZ viewDir = view.ViewDirection.Normalize();
            double minPos = double.MaxValue;
            double maxPos = double.MinValue;
            Reference localOuterLeft = null;
            Reference localOuterRight = null;
            double localOuterLeftPos = 0;
            double localOuterRightPos = 0;

            Options opt = new Options
            {
                ComputeReferences = true,
                IncludeNonVisibleObjects = true,
                DetailLevel = ViewDetailLevel.Fine
            };

            GeometryElement ge;
            try { ge = beam.get_Geometry(opt); }
            catch { return; }
            if (ge == null) return;

            Action<Face, Transform> inspectFace = (face, xf) =>
            {
                PlanarFace pf = face as PlanarFace;
                if (pf == null || pf.Reference == null) return;

                XYZ normal = xf.OfVector(pf.FaceNormal).Normalize();
                if (Math.Abs(normal.DotProduct(viewDir)) > 0.707) return;
                if (Math.Abs(normal.DotProduct(dimDir)) < 0.707) return;

                double pos = xf.OfPoint(pf.Origin).DotProduct(dimDir);
                if (pos < minPos)
                {
                    minPos = pos;
                    localOuterLeftPos = pos;
                    localOuterLeft = pf.Reference;
                }
                if (pos > maxPos)
                {
                    maxPos = pos;
                    localOuterRightPos = pos;
                    localOuterRight = pf.Reference;
                }
            };

            foreach (GeometryObject go in ge)
            {
                Solid solid = go as Solid;
                if (solid != null && solid.Faces.Size > 0)
                {
                    foreach (Face face in solid.Faces)
                        inspectFace(face, Transform.Identity);
                    continue;
                }

                GeometryInstance gi = go as GeometryInstance;
                if (gi == null) continue;

                GeometryElement sym = gi.GetSymbolGeometry();
                if (sym == null) continue;

                foreach (GeometryObject so in sym)
                {
                    Solid ss = so as Solid;
                    if (ss == null || ss.Faces.Size == 0) continue;
                    foreach (Face face in ss.Faces)
                        inspectFace(face, gi.Transform);
                }
            }

            outerLeft = localOuterLeft;
            outerRight = localOuterRight;
            outerLeftPos = localOuterLeftPos;
            outerRightPos = localOuterRightPos;
        }

        private List<Reference> GatherBeamReferenceCandidates(
            Document doc,
            View view,
            FamilyInstance beam)
        {
            var pool = new List<Reference>();
            var seen = new HashSet<string>();

            Action<Reference> add = r =>
            {
                if (!IsRefValid(doc, r)) return;
                string stable;
                try { stable = r.ConvertToStableRepresentation(doc); }
                catch { return; }
                if (seen.Add(stable)) pool.Add(r);
            };

            foreach (FamilyInstanceReferenceType refType
                in Enum.GetValues(typeof(FamilyInstanceReferenceType)))
            {
                IList<Reference> refs;
                try { refs = beam.GetReferences(refType); }
                catch { continue; }
                if (refs == null) continue;
                foreach (Reference rf in refs) add(rf);
            }

            foreach (string name in GetFamilyReferencePlaneNames(doc, beam))
            {
                try { add(beam.GetReferenceByName(name)); }
                catch { }
            }

            try
            {
                Options opt = new Options
                {
                    ComputeReferences = true,
                    IncludeNonVisibleObjects = true,
                    DetailLevel = ViewDetailLevel.Fine
                };
                CollectGeometryReferences(beam.get_Geometry(opt), add);
            }
            catch { }

            try
            {
                Options viewOpt = new Options
                {
                    ComputeReferences = true,
                    IncludeNonVisibleObjects = true,
                    View = view
                };
                CollectGeometryReferences(beam.get_Geometry(viewOpt), add);
            }
            catch { }

            return pool;
        }

        private static readonly Dictionary<int, List<string>> _beamRefPlaneNameCache =
            new Dictionary<int, List<string>>();

        private List<string> GetFamilyReferencePlaneNames(
            Document doc,
            FamilyInstance beam)
        {
            Family family = beam.Symbol?.Family;
            if (family == null) return new List<string>();

            int key = family.Id.IntegerValue;
            if (_beamRefPlaneNameCache.TryGetValue(key, out List<string> cached))
                return cached;

            var names = new List<string>();
            try
            {
                if (family.IsEditable)
                {
                    Document familyDoc = doc.EditFamily(family);
                    try
                    {
                        foreach (ReferencePlane rp in new FilteredElementCollector(familyDoc)
                            .OfClass(typeof(ReferencePlane))
                            .Cast<ReferencePlane>())
                        {
                            if (!string.IsNullOrWhiteSpace(rp.Name))
                                names.Add(rp.Name);
                        }
                    }
                    finally
                    {
                        familyDoc.Close(false);
                    }
                }
            }
            catch { }

            _beamRefPlaneNameCache[key] = names;
            return names;
        }

        private void CollectGeometryReferences(
            GeometryElement ge,
            Action<Reference> add)
        {
            if (ge == null) return;

            foreach (GeometryObject go in ge)
            {
                GeometryInstance gi = go as GeometryInstance;
                if (gi != null)
                {
                    CollectGeometryReferences(gi.GetSymbolGeometry(), add);
                    CollectGeometryReferences(gi.GetInstanceGeometry(), add);
                    continue;
                }

                Solid solid = go as Solid;
                if (solid != null)
                {
                    foreach (Face face in solid.Faces)
                        if (face is PlanarFace)
                            add(face.Reference);

                    foreach (Edge edge in solid.Edges)
                    {
                        try
                        {
                            if (edge.AsCurve() is Line)
                                add(edge.Reference);
                        }
                        catch { }
                    }
                    continue;
                }

                Curve curve = go as Curve;
                if (curve != null)
                    add(curve.Reference);
            }
        }

        private double HalfSpan(
            Document doc,
            View view,
            Reference a,
            Reference b,
            XYZ origin,
            XYZ dir)
        {
            double? span = ProbeVal(doc, view, a, b, origin, dir);
            if (span.HasValue && span.Value > 2.0 / 304.8)
                return span.Value / 2.0 - 1.0 / 304.8;

            return 200.0 / 304.8;
        }

        private Reference NearestInward(
            Document doc,
            View view,
            Reference outer,
            double cap,
            List<Reference> pool,
            XYZ origin,
            XYZ dir)
        {
            if (outer == null) return null;

            double tol = 1.0 / 304.8;
            double near = 2.0 / 304.8;

            var hits = new List<(double d, Reference r, bool linear)>();
            foreach (Reference candidate in pool)
            {
                double? value = ProbeVal(doc, view, outer, candidate, origin, dir);
                if (!value.HasValue) continue;

                double d = value.Value;
                if (d <= tol || d > cap) continue;

                bool linear = false;
                try { linear = candidate.ElementReferenceType == ElementReferenceType.REFERENCE_TYPE_LINEAR; }
                catch { }

                hits.Add((d, candidate, linear));
            }

            if (hits.Count == 0) return null;

            double min = hits.Min(x => x.d);
            Reference best = null;
            bool bestLinear = false;
            double bestD = double.MaxValue;

            foreach (var hit in hits)
            {
                if (hit.d > min + near) continue;

                bool better =
                    (hit.linear && !bestLinear) ||
                    (hit.linear == bestLinear && hit.d < bestD);

                if (best == null || better)
                {
                    best = hit.r;
                    bestLinear = hit.linear;
                    bestD = hit.d;
                }
            }

            return best;
        }

        private (double pos, Reference rf) ReferenceToPosition(
            FamilyInstance beam,
            XYZ dimDir,
            double centerPos,
            Reference rf,
            double outerPos,
            double? inwardOffset,
            bool fromLeftSide)
        {
            if (rf == null) return (0, null);

            if (inwardOffset.HasValue && inwardOffset.Value > 1.0 / 304.8)
            {
                double pos = fromLeftSide
                    ? outerPos + inwardOffset.Value
                    : outerPos - inwardOffset.Value;

                return (pos, rf);
            }

            if (Math.Abs(outerPos) > 1e-9)
                return (outerPos, rf);

            BoundingBoxXYZ bb = beam.get_BoundingBox(null);
            if (bb != null)
            {
                double min = Math.Min(bb.Min.DotProduct(dimDir), bb.Max.DotProduct(dimDir));
                double max = Math.Max(bb.Min.DotProduct(dimDir), bb.Max.DotProduct(dimDir));
                return (fromLeftSide ? min : max, rf);
            }

            return (centerPos, rf);
        }

        private double? ProbeVal(
            Document doc,
            View view,
            Reference a,
            Reference b,
            XYZ origin,
            XYZ dir)
        {
            if (a == null || b == null) return null;

            ReferenceArray refs = new ReferenceArray();
            refs.Append(a);
            refs.Append(b);

            Dimension dim = null;
            try
            {
                dim = doc.Create.NewDimension(
                    view,
                    Line.CreateUnbound(origin, dir),
                    refs);

                if (dim == null) return null;
                doc.Regenerate();
                return dim.Value;
            }
            catch
            {
                return null;
            }
        }

        private bool IsRefValid(Document doc, Reference rf)
        {
            if (rf == null) return false;
            try
            {
                string stable = rf.ConvertToStableRepresentation(doc);
                return !string.IsNullOrEmpty(stable)
                    && Reference.ParseFromStableRepresentation(doc, stable) != null;
            }
            catch
            {
                return false;
            }
        }

        private void EnsureViewWorkPlane(Document doc, View view)
        {
            if (view.SketchPlane != null) return;

            using (Transaction tx = new Transaction(doc, "Set View Work Plane"))
            {
                tx.Start();
                Plane plane = Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
                view.SketchPlane = SketchPlane.Create(doc, plane);
                tx.Commit();
            }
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
