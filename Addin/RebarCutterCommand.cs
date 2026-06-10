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
    public class RebarCutterCommand : IExternalCommand
    {
        private const double FeetToMm = 304.8;
        private const double MmToFeet = 1.0 / 304.8;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiApp = commandData.Application;
            UIDocument uiDoc = uiApp.ActiveUIDocument;
            Document doc = uiDoc.Document;

            try
            {
                // ── Bước 1: Chọn rebar gốc ──────────────────────────────────────
                IList<Reference> rebarRefs = uiDoc.Selection.PickObjects(
                    ObjectType.Element,
                    new RebarSelectionFilter(),
                    "Chọn thanh thép cần cắt (Enter để xác nhận)");

                if (rebarRefs == null || rebarRefs.Count == 0)
                    return Result.Cancelled;

                // Lấy rebar đầu tiên để đọc thông số tự động
                Rebar firstRebar = doc.GetElement(rebarRefs[0]) as Rebar;
                if (firstRebar == null) return Result.Failed;

                // Tự động đọc total length và hook length từ rebar
                double autoTotalLen = GetRebarTotalLength(firstRebar);
                double autoHookStart = GetRebarHookLength(doc, firstRebar, 0);
                double autoHookEnd = GetRebarHookLength(doc, firstRebar, 1);
                double autoHookLen = Math.Max(autoHookStart, autoHookEnd); // dùng cái lớn hơn làm default

                TaskDialog.Show("DEBUG Hook",
                    $"Total length: {autoTotalLen * FeetToMm:F0} mm\n" +
                    $"Hook START:   {autoHookStart * FeetToMm:F0} mm\n" +
                    $"Hook END:     {autoHookEnd * FeetToMm:F0} mm");

                // ── Bước 2: Dialog nhập thông số ────────────────────────────────
                var dialog = new RebarCutDialog(autoTotalLen * FeetToMm, autoHookLen * FeetToMm);
                bool? dlgResult = dialog.ShowDialog();
                if (dlgResult != true) return Result.Cancelled;

                RebarCutInput baseInput = dialog.Result;

                // Nếu chưa nhập spans → click điểm trên model
                if (baseInput.SpanLengths.Count == 0)
                {
                    baseInput.SpanLengths = PickSpanPoints(uiDoc);
                    if (baseInput.SpanLengths == null) return Result.Cancelled;
                }

                // ── Bước 3: Xử lý từng rebar ────────────────────────────────────
                var solver = new RebarCutSolver();
                var debugLines = new List<string>();

                using (Transaction tx = new Transaction(doc, "Cắt thép"))
                {
                    tx.Start();

                    foreach (Reference rebarRef in rebarRefs)
                    {
                        Rebar rebar = doc.GetElement(rebarRef) as Rebar;
                        if (rebar == null) continue;

                        double totalLen = GetRebarTotalLength(rebar);
                        if (totalLen <= 0)
                        {
                            debugLines.Add($"Rebar {rebar.Id}: không lấy được chiều dài, bỏ qua.");
                            continue;
                        }

                        // Override total length từ rebar thực tế
                        var input = CloneInput(baseInput);
                        input.TotalLength = totalLen;

                        debugLines.Add($"=== Rebar {rebar.Id} (dài {totalLen * FeetToMm:F0}mm) ===");

                        RebarCutResult cutResult = solver.Solve(input);
                        debugLines.Add(cutResult.DebugInfo);

                        if (!cutResult.IsValid)
                        {
                            debugLines.Add("→ Không tìm được phương án, bỏ qua.");
                            continue;
                        }

                        CreateCutRebars(doc, rebar, cutResult, input, debugLines);
                        doc.Delete(rebar.Id);
                    }

                    tx.Commit();
                }

                TaskDialog.Show("Kết quả cắt thép", string.Join("\n", debugLines));
                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return Result.Failed;
            }
        }

        // ── Clone input để không mutate object gốc ───────────────────────────────
        private RebarCutInput CloneInput(RebarCutInput src) => new RebarCutInput
        {
            MaxBarLength = src.MaxBarLength,
            HookLength = src.HookLength,
            LapLength = src.LapLength,
            Position = src.Position,
            SpanLengths = src.SpanLengths,
            TotalLength = src.TotalLength
        };

        // ── Lấy tổng chiều dài rebar (bao gồm hook) ─────────────────────────────
        // REBAR_ELEM_LENGTH = chiều dài thân (không hook)
        // REBAR_ELEM_TOTAL_LENGTH = chiều dài tổng (có hook) — dùng cái này
        private double GetRebarTotalLength(Rebar rebar)
        {
            // Thử Total Bar Length trước
            Parameter totalParam = rebar.get_Parameter(BuiltInParameter.REBAR_ELEM_TOTAL_LENGTH);
            if (totalParam != null && totalParam.AsDouble() > 0)
                return totalParam.AsDouble();

            // Fallback: REBAR_ELEM_LENGTH
            Parameter lenParam = rebar.get_Parameter(BuiltInParameter.REBAR_ELEM_LENGTH);
            if (lenParam != null && lenParam.AsDouble() > 0)
                return lenParam.AsDouble();

            // Fallback cuối: tính từ centerline curves
            IList<Curve> curves = rebar.GetCenterlineCurves(
                true, true, true,
                MultiplanarOption.IncludeAllMultiplanarCurves, 0);
            return curves?.Sum(c => c.Length) ?? 0;
        }

        // ── Lấy chiều dài hook từ hook type ──────────────────────────────────────
        private double GetRebarHookLength(Document doc, Rebar rebar, int end = 0)
        {
            // end=0: hook đầu, end=1: hook cuối
            Parameter hookTypeParam = end == 0
                ? rebar.get_Parameter(BuiltInParameter.REBAR_ELEM_HOOK_START_TYPE)
                : rebar.get_Parameter(BuiltInParameter.REBAR_ELEM_HOOK_END_TYPE);
            if (hookTypeParam == null) return 0;

            ElementId hookTypeId = hookTypeParam.AsElementId();
            if (hookTypeId == ElementId.InvalidElementId) return 0;

            RebarHookType hookType = doc.GetElement(hookTypeId) as RebarHookType;
            if (hookType == null) return 0;

            // Duyệt tất cả parameter của hook type, lấy parameter kiểu Length đầu tiên > 0
            foreach (Parameter p in hookType.Parameters)
            {
                if (p.StorageType == StorageType.Double
                    && p.Definition.ParameterType == ParameterType.Length
                    && p.AsDouble() > 0)
                    return p.AsDouble();
            }

            return 0;
        }

        // ── Click điểm mép dầm để xác định nhịp ──────────────────────────────────
        private List<double> PickSpanPoints(UIDocument uiDoc)
        {
            TaskDialog.Show("Hướng dẫn",
                "Click lần lượt các điểm mép dầm từ trái sang phải.\nEsc để kết thúc (cần ít nhất 2 điểm).");

            var pickedPoints = new List<XYZ>();

            while (true)
            {
                try
                {
                    XYZ pt = uiDoc.Selection.PickPoint(
                        ObjectSnapTypes.Endpoints | ObjectSnapTypes.Midpoints | ObjectSnapTypes.Nearest,
                        $"Click điểm mép dầm #{pickedPoints.Count + 1} (Esc để kết thúc)");
                    pickedPoints.Add(pt);
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    break;
                }
            }

            if (pickedPoints.Count < 2) return null;

            // Sort theo trục chủ đạo
            XYZ first = pickedPoints.First();
            XYZ last = pickedPoints.Last();
            bool useX = Math.Abs(last.X - first.X) >= Math.Abs(last.Y - first.Y);

            var sorted = useX
                ? pickedPoints.OrderBy(p => p.X).ToList()
                : pickedPoints.OrderBy(p => p.Y).ToList();

            var spans = new List<double>();
            for (int i = 0; i < sorted.Count - 1; i++)
                spans.Add(sorted[i].DistanceTo(sorted[i + 1]));

            return spans;
        }

        // ── Làm tròn lên bội số 5mm ──────────────────────────────────────────────
        private double RoundUpTo5mm(double lengthFeet)
        {
            double mm = lengthFeet * FeetToMm;
            double rounded = Math.Ceiling(mm / 5.0) * 5.0;
            return rounded * MmToFeet;
        }

        // ── Tạo các rebar đoạn sau khi cắt ───────────────────────────────────────
        private void CreateCutRebars(Document doc, Rebar sourceRebar,
            RebarCutResult cutResult, RebarCutInput input, List<string> debugLines)
        {
            // Lấy curves của rebar gốc — dùng includeHooks=false để lấy thân thẳng
            IList<Curve> originalCurves = sourceRebar.GetCenterlineCurves(
                false, false, false,
                MultiplanarOption.IncludeAllMultiplanarCurves, 0);

            if (originalCurves == null || originalCurves.Count == 0)
            {
                debugLines.Add("  Không lấy được centerline curves.");
                return;
            }

            Curve baseCurve = originalCurves[0];
            XYZ startPt = baseCurve.GetEndPoint(0);
            XYZ endPt = baseCurve.GetEndPoint(1);
            XYZ direction = (endPt - startPt).Normalize();
            double totalLen = input.TotalLength;

            RebarBarType barType = doc.GetElement(sourceRebar.GetTypeId()) as RebarBarType;
            Element host = doc.GetElement(sourceRebar.GetHostId());

            if (host == null)
            {
                debugLines.Add("  Không tìm được host element.");
                return;
            }

            // ── Lấy normal ĐÚNG: vuông góc với direction, nằm trong mặt phẳng đứng ──
            // Với thép dầm nằm ngang: normal = BasisZ x direction (normalize)
            // Đây là vector nằm trong mặt phẳng nằm ngang, vuông góc với dầm
            // => mặt phẳng rebar = mặt phẳng đứng chứa trục dầm
            XYZ rebarNormal;
            var shapeDriven = sourceRebar.GetShapeDrivenAccessor();
            if (shapeDriven != null)
            {
                rebarNormal = shapeDriven.Normal;
            }
            else
            {
                XYZ cross = XYZ.BasisZ.CrossProduct(direction);
                rebarNormal = cross.IsZeroLength() ? XYZ.BasisX : cross.Normalize();
            }

            // Hook orientation từ rebar gốc
            RebarHookOrientation startHookOrient = RebarHookOrientation.Left;
            RebarHookOrientation endHookOrient = RebarHookOrientation.Left;
            Parameter hookStartOrientParam = sourceRebar.get_Parameter(BuiltInParameter.REBAR_ELEM_HOOK_START_ORIENT);
            Parameter hookEndOrientParam = sourceRebar.get_Parameter(BuiltInParameter.REBAR_ELEM_HOOK_END_ORIENT);
            if (hookStartOrientParam != null)
                startHookOrient = hookStartOrientParam.AsInteger() == 1
                    ? RebarHookOrientation.Right : RebarHookOrientation.Left;
            if (hookEndOrientParam != null)
                endHookOrient = hookEndOrientParam.AsInteger() == 1
                    ? RebarHookOrientation.Right : RebarHookOrientation.Left;

            // Log debug sau khi đã khai báo đủ biến
            debugLines.Add($"  === DEBUG NORMAL ===");
            debugLines.Add($"  direction:       ({direction.X:F4},{direction.Y:F4},{direction.Z:F4})");
            debugLines.Add($"  rebarNormal:     ({rebarNormal.X:F4},{rebarNormal.Y:F4},{rebarNormal.Z:F4})");
            debugLines.Add($"  startPt:         ({startPt.X:F3},{startPt.Y:F3},{startPt.Z:F3})");
            debugLines.Add($"  shapeDriven:     {(shapeDriven != null ? "YES" : "NO")}");
            debugLines.Add($"  startHookOrient: {startHookOrient}");
            debugLines.Add($"  endHookOrient:   {endHookOrient}");

            // ── Tính segments ────────────────────────────────────────────────────
            var allPoints = new List<double> { 0 };
            allPoints.AddRange(cutResult.CutPoints);
            allPoints.Add(totalLen);

            for (int i = 0; i < allPoints.Count - 1; i++)
            {
                double segStart = i == 0 ? 0 : allPoints[i] - input.LapLength;
                double segEnd = allPoints[i + 1];
                bool hasStartHook = (i == 0);
                bool hasEndHook = (i == allPoints.Count - 2);

                // Làm tròn chiều dài đoạn lên bội số 5mm bằng cách mở rộng segEnd
                double rawLen = segEnd - segStart;
                double roundedLen = RoundUpTo5mm(rawLen);
                double roundedEnd = segStart + roundedLen;

                // Không cho vượt quá total
                roundedEnd = Math.Min(roundedEnd, totalLen);

                XYZ segStart3D = startPt + direction * segStart;
                XYZ segEnd3D = startPt + direction * roundedEnd;

                double segLenMm = (roundedEnd - segStart) * FeetToMm;

                try
                {
                    Line segLine = Line.CreateBound(segStart3D, segEnd3D);

                    Rebar newRebar = Rebar.CreateFromCurves(
                        doc,
                        RebarStyle.Standard,
                        barType,
                        hasStartHook ? GetHookType(doc, sourceRebar, 0) : null,
                        hasEndHook ? GetHookType(doc, sourceRebar, 1) : null,
                        host,
                        rebarNormal,
                        new List<Curve> { segLine },
                        startHookOrient,
                        endHookOrient,
                        true, true);

                    debugLines.Add($"  Đoạn {i + 1}: {segStart * FeetToMm:F0}→{roundedEnd * FeetToMm:F0}mm " +
                                   $"= {segLenMm:F0}mm" +
                                   $"{(hasStartHook ? " [hook đầu]" : "")}" +
                                   $"{(hasEndHook ? " [hook cuối]" : "")}");
                }
                catch (Exception ex)
                {
                    debugLines.Add($"  Lỗi đoạn {i + 1}: {ex.Message}");
                }
            }
        }

        // ── Lấy hook type từ rebar gốc ────────────────────────────────────────────
        private RebarHookType GetHookType(Document doc, Rebar sourceRebar, int end)
        {
            Parameter hookTypeParam = end == 0
                ? sourceRebar.get_Parameter(BuiltInParameter.REBAR_ELEM_HOOK_START_TYPE)
                : sourceRebar.get_Parameter(BuiltInParameter.REBAR_ELEM_HOOK_END_TYPE);

            if (hookTypeParam == null) return null;
            ElementId hookId = hookTypeParam.AsElementId();
            if (hookId == ElementId.InvalidElementId) return null;
            return doc.GetElement(hookId) as RebarHookType;
        }
    }

    // ── Filter: chỉ cho phép chọn Rebar ─────────────────────────────────────────
    public class RebarSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is Rebar;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }
}