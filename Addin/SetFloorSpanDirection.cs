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
    /// <summary>
    /// Đặt span direction của các sàn structural theo phương kích thước
    /// tổng thể ngắn hơn của biên ngoài từng sàn.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class SetFloorSpanDirectionByShortEdgeCommand : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;

            List<Floor> floors = uiDoc.Selection
                .GetElementIds()
                .Select(id => doc.GetElement(id) as Floor)
                .Where(floor => floor != null)
                .GroupBy(floor => floor.Id)
                .Select(group => group.First())
                .ToList();

            if (floors.Count == 0)
            {
                try
                {
                    IList<Reference> references = uiDoc.Selection.PickObjects(
                        ObjectType.Element,
                        new FloorSelectionFilter(),
                        "Chọn các sàn Structural cần đặt Span Direction → Finish");

                    floors = references
                        .Select(reference => doc.GetElement(reference) as Floor)
                        .Where(floor => floor != null)
                        .GroupBy(floor => floor.Id)
                        .Select(group => group.First())
                        .ToList();
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }
            }

            if (floors.Count == 0)
            {
                TaskDialog.Show(
                    "Set Floor Span Direction",
                    "Không có Floor hợp lệ được chọn.");
                return Result.Cancelled;
            }

            var succeeded = new List<string>();
            var skipped = new List<string>();

            using (var transaction = new Transaction(
                doc,
                "Set Floor Span Direction By Short Edge"))
            {
                transaction.Start();

                foreach (Floor floor in floors)
                {
                    string floorTag = $"Floor {floor.Id.IntegerValue}";

                    if (!IsStructuralFloor(floor))
                    {
                        skipped.Add($"{floorTag}: không phải sàn Structural.");
                        continue;
                    }

                    if (!TryGetShortSpanDirection(
                        doc,
                        floor,
                        out XYZ shortDirection,
                        out double shortSpan,
                        out double longSpan,
                        out string reason))
                    {
                        skipped.Add($"{floorTag}: {reason}");
                        continue;
                    }

                    double angle = NormalizeAxisAngle(
                        Math.Atan2(shortDirection.Y, shortDirection.X));

                    using (var subTransaction = new SubTransaction(doc))
                    {
                        try
                        {
                            subTransaction.Start();
                            floor.SpanDirectionAngle = angle;
                            subTransaction.Commit();

                            double degrees = angle * 180.0 / Math.PI;
                            succeeded.Add(
                                $"{floorTag}: {degrees:0.##}° " +
                                $"(nhịp ngắn {shortSpan * 304.8:0.#} mm, " +
                                $"nhịp dài {longSpan * 304.8:0.#} mm).");
                        }
                        catch (Exception ex)
                        {
                            if (subTransaction.GetStatus() == TransactionStatus.Started)
                                subTransaction.RollBack();

                            skipped.Add($"{floorTag}: {ex.Message}");
                        }
                    }
                }

                if (succeeded.Count > 0)
                    transaction.Commit();
                else
                    transaction.RollBack();
            }

            var summary = new StringBuilder();
            summary.AppendLine(
                $"Hoàn tất: {succeeded.Count}/{floors.Count} sàn được cập nhật.");

            if (succeeded.Count > 0)
            {
                summary.AppendLine();
                summary.AppendLine("✅ Thành công:");
                foreach (string item in succeeded)
                    summary.AppendLine("  • " + item);
            }

            if (skipped.Count > 0)
            {
                summary.AppendLine();
                summary.AppendLine("⚠ Bỏ qua / lỗi:");
                foreach (string item in skipped)
                    summary.AppendLine("  • " + item);
            }

            TaskDialog.Show(
                "Set Span Direction — Short Edge",
                summary.ToString());
            return Result.Succeeded;
        }

        private static bool IsStructuralFloor(Floor floor)
        {
            Parameter parameter = floor.get_Parameter(
                BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL);
            return parameter != null && parameter.AsInteger() == 1;
        }

        private static bool TryGetShortSpanDirection(
            Document doc,
            Floor floor,
            out XYZ shortDirection,
            out double shortSpan,
            out double longSpan,
            out string reason)
        {
            shortDirection = null;
            shortSpan = 0;
            longSpan = 0;
            reason = null;

            Sketch sketch = GetFloorSketch(doc, floor);
            if (sketch == null)
            {
                reason = "không lấy được Floor Sketch.";
                return false;
            }

            List<List<Curve>> loops = GetProfileLoops(sketch);
            if (loops.Count == 0)
            {
                reason = "Floor Sketch không có đường biên.";
                return false;
            }

            // Sketch.Profile không bảo đảm loop ngoài đứng đầu.
            // Loop có trị tuyệt đối diện tích lớn nhất được xem là biên ngoài.
            List<Curve> outerLoop = loops
                .OrderByDescending(loop => Math.Abs(GetSignedArea2D(loop)))
                .First();

            return TryCalculateShortSpanDirection(
                outerLoop,
                out shortDirection,
                out shortSpan,
                out longSpan,
                out reason);
        }

        private static bool TryCalculateShortSpanDirection(
            List<Curve> outerLoop,
            out XYZ shortDirection,
            out double shortSpan,
            out double longSpan,
            out string reason)
        {
            shortDirection = null;
            shortSpan = 0;
            longSpan = 0;
            reason = null;

            List<XYZ> boundaryPoints = GetLoopPoints(outerLoop);
            if (boundaryPoints.Count < 3)
            {
                reason = "biên ngoài không đủ điểm để xác định phương sàn.";
                return false;
            }

            // Không lấy đoạn line ngắn nhất: một notch/chamfer nhỏ sẽ làm sai.
            // Thay vào đó, thử các trục song song với cạnh thẳng của biên ngoài.
            // Với mỗi trục, tính bounding rectangle theo chính trục đó và chọn
            // rectangle có diện tích nhỏ nhất. Trục có kích thước nhỏ hơn của
            // rectangle kết quả chính là phương nhịp ngắn tổng thể của sàn.
            List<XYZ> candidateAxes = outerLoop
                .OfType<Line>()
                .Select(GetCanonicalPlanDirection)
                .Where(direction => direction != null)
                .GroupBy(DirectionKey)
                .Select(group => group.First())
                .ToList();

            if (candidateAxes.Count == 0)
            {
                reason = "biên ngoài không có cạnh thẳng hợp lệ.";
                return false;
            }

            double bestArea = double.MaxValue;
            double bestShortSpan = 0;
            double bestLongSpan = 0;
            XYZ bestShortDirection = null;

            foreach (XYZ axisU in candidateAxes)
            {
                XYZ axisV = new XYZ(-axisU.Y, axisU.X, 0);
                GetProjectionRange(
                    boundaryPoints,
                    axisU,
                    out double minU,
                    out double maxU);
                GetProjectionRange(
                    boundaryPoints,
                    axisV,
                    out double minV,
                    out double maxV);

                double sizeU = maxU - minU;
                double sizeV = maxV - minV;
                if (sizeU < 1e-8 || sizeV < 1e-8) continue;

                double area = sizeU * sizeV;
                double currentShortSpan = Math.Min(sizeU, sizeV);
                double currentLongSpan = Math.Max(sizeU, sizeV);
                XYZ currentShortDirection =
                    sizeU <= sizeV ? axisU : axisV;

                bool isBetter =
                    area < bestArea - 1e-8 ||
                    (Math.Abs(area - bestArea) <= 1e-8 &&
                     currentShortSpan < bestShortSpan - 1e-8);

                if (!isBetter) continue;

                bestArea = area;
                bestShortSpan = currentShortSpan;
                bestLongSpan = currentLongSpan;
                bestShortDirection = currentShortDirection;
            }

            if (bestShortDirection == null)
            {
                reason = "không xác định được hai kích thước tổng thể của sàn.";
                return false;
            }

            shortDirection = bestShortDirection;
            shortSpan = bestShortSpan;
            longSpan = bestLongSpan;
            return true;
        }

        private static Sketch GetFloorSketch(Document doc, Floor floor)
        {
            try
            {
                ElementId sketchId = floor.SketchId;
                if (sketchId != ElementId.InvalidElementId)
                    return doc.GetElement(sketchId) as Sketch;
            }
            catch
            {
                // Fallback cho model/API cũ hoặc floor đặc biệt.
            }

            try
            {
                ICollection<ElementId> dependentIds =
                    floor.GetDependentElements(
                        new ElementClassFilter(typeof(Sketch)));
                return dependentIds
                    .Select(id => doc.GetElement(id) as Sketch)
                    .FirstOrDefault(sketch => sketch != null);
            }
            catch
            {
                return null;
            }
        }

        private static List<List<Curve>> GetProfileLoops(Sketch sketch)
        {
            var loops = new List<List<Curve>>();
            foreach (CurveArray curveArray in sketch.Profile)
            {
                var curves = new List<Curve>();
                foreach (Curve curve in curveArray)
                    curves.Add(curve);

                if (curves.Count > 0)
                    loops.Add(curves);
            }

            return loops;
        }

        private static double GetSignedArea2D(IEnumerable<Curve> curves)
        {
            List<XYZ> points = GetLoopPoints(curves);

            if (points.Count < 3) return 0;

            double area2 = 0;
            for (int i = 0; i < points.Count; i++)
            {
                XYZ current = points[i];
                XYZ next = points[(i + 1) % points.Count];
                area2 += current.X * next.Y - next.X * current.Y;
            }

            return area2 * 0.5;
        }

        private static List<XYZ> GetLoopPoints(IEnumerable<Curve> curves)
        {
            var points = new List<XYZ>();

            foreach (Curve curve in curves)
            {
                IList<XYZ> tessellation;
                try
                {
                    tessellation = curve.Tessellate();
                }
                catch
                {
                    tessellation = new List<XYZ>
                    {
                        curve.GetEndPoint(0),
                        curve.GetEndPoint(1)
                    };
                }

                for (int i = 0; i < tessellation.Count - 1; i++)
                    points.Add(tessellation[i]);
            }

            return points;
        }

        private static XYZ GetCanonicalPlanDirection(Line line)
        {
            XYZ start = line.GetEndPoint(0);
            XYZ end = line.GetEndPoint(1);
            double dx = end.X - start.X;
            double dy = end.Y - start.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            if (length < 1e-8) return null;

            var direction = new XYZ(dx / length, dy / length, 0);

            // θ và θ + 180° là cùng một trục. Chuẩn hóa để gộp các cạnh
            // song song nhưng vẽ ngược chiều.
            if (direction.X < -1e-10 ||
                (Math.Abs(direction.X) <= 1e-10 && direction.Y < 0))
                direction = direction.Negate();

            return direction;
        }

        private static string DirectionKey(XYZ direction)
        {
            const double snap = 1e-6;
            long x = (long)Math.Round(direction.X / snap);
            long y = (long)Math.Round(direction.Y / snap);
            return $"{x},{y}";
        }

        private static void GetProjectionRange(
            IEnumerable<XYZ> points,
            XYZ axis,
            out double min,
            out double max)
        {
            min = double.MaxValue;
            max = double.MinValue;

            foreach (XYZ point in points)
            {
                double value = point.X * axis.X + point.Y * axis.Y;
                min = Math.Min(min, value);
                max = Math.Max(max, value);
            }
        }

        private static double NormalizeAxisAngle(double angle)
        {
            // Span direction là một trục, nên θ và θ + 180° là như nhau.
            while (angle < 0) angle += Math.PI;
            while (angle >= Math.PI) angle -= Math.PI;
            return angle;
        }
    }
}
