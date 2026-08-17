using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class JoinSelectedObjects : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;

            List<ElementId> selectedIds = uiDoc.Selection
                .GetElementIds()
                .Distinct()
                .ToList();

            if (selectedIds.Count < 2)
            {
                try
                {
                    IList<Reference> references = uiDoc.Selection.PickObjects(
                        ObjectType.Element,
                        "Chọn ít nhất 2 đối tượng cần Join Geometry → Finish");

                    selectedIds = references
                        .Select(x => x.ElementId)
                        .Distinct()
                        .ToList();
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }
            }

            if (selectedIds.Count < 2)
            {
                TaskDialog.Show(
                    "Join Selected Objects",
                    "Cần chọn ít nhất 2 đối tượng.");
                return Result.Cancelled;
            }

            List<Element> selectedElements = selectedIds
                .Select(doc.GetElement)
                .Where(x => x != null)
                .ToList();

            const double boundingBoxTolerance = 0.1 / 304.8; // 0.1 mm

            List<ElementBounds> boundedElements = selectedElements
                .Select(x => CreateElementBounds(x))
                .Where(x => x != null)
                .OrderBy(x => x.Min.X)
                .ToList();

            if (boundedElements.Count < 2)
            {
                TaskDialog.Show(
                    "Join Selected Objects",
                    "Không tìm thấy ít nhất 2 đối tượng có hình học để Join.");
                return Result.Cancelled;
            }

            long totalPairCount =
                (long)boundedElements.Count * (boundedElements.Count - 1) / 2;

            int candidateCount = 0;
            int joinedCount = 0;
            int alreadyJoinedCount = 0;
            int failedCount = 0;

            using (Transaction transaction =
                   new Transaction(doc, "Join Selected Objects"))
            {
                transaction.Start();

                // Sweep theo trục X: dừng ngay khi bounding box kế tiếp nằm
                // ngoài phạm vi. Sau đó mới kiểm tra Y/Z. Nhờ vậy không gọi
                // Revit API cho hàng nghìn cặp ở xa nhau.
                for (int i = 0; i < boundedElements.Count - 1; i++)
                {
                    ElementBounds firstBounds = boundedElements[i];

                    for (int j = i + 1; j < boundedElements.Count; j++)
                    {
                        ElementBounds secondBounds = boundedElements[j];

                        if (secondBounds.Min.X >
                            firstBounds.Max.X + boundingBoxTolerance)
                        {
                            break;
                        }

                        if (!Overlaps(
                            firstBounds,
                            secondBounds,
                            boundingBoxTolerance))
                        {
                            continue;
                        }

                        candidateCount++;

                        Element first = firstBounds.Element;
                        Element second = secondBounds.Element;

                        try
                        {
                            if (JoinGeometryUtils.AreElementsJoined(
                                doc,
                                first,
                                second))
                            {
                                alreadyJoinedCount++;
                                continue;
                            }
                        }
                        catch
                        {
                            failedCount++;
                            continue;
                        }

                        try
                        {
                            // Không Regenerate và không mở SubTransaction cho
                            // từng cặp; Revit cập nhật một lần khi Commit.
                            JoinGeometryUtils.JoinGeometry(
                                doc,
                                first,
                                second);

                            joinedCount++;
                        }
                        catch
                        {
                            failedCount++;
                        }
                    }
                }

                transaction.Commit();
            }

            TaskDialog.Show(
                "Join Selected Objects",
                "Đã xử lý " + selectedElements.Count + " đối tượng.\n\n" +
                "• Tổng số cặp: " + totalPairCount + "\n" +
                "• Cặp có bounding box giao nhau: " + candidateCount + "\n" +
                "• Join thành công: " + joinedCount + " cặp\n" +
                "• Đã Join từ trước: " + alreadyJoinedCount + " cặp\n" +
                "• Không thể Join: " + failedCount + " cặp");

            return Result.Succeeded;
        }

        private ElementBounds CreateElementBounds(Element element)
        {
            BoundingBoxXYZ box;

            try
            {
                box = element.get_BoundingBox(null);
            }
            catch
            {
                return null;
            }

            if (box == null)
                return null;

            Transform transform = box.Transform ?? Transform.Identity;
            XYZ min = null;
            XYZ max = null;

            for (int x = 0; x <= 1; x++)
            {
                for (int y = 0; y <= 1; y++)
                {
                    for (int z = 0; z <= 1; z++)
                    {
                        XYZ localPoint = new XYZ(
                            x == 0 ? box.Min.X : box.Max.X,
                            y == 0 ? box.Min.Y : box.Max.Y,
                            z == 0 ? box.Min.Z : box.Max.Z);

                        XYZ worldPoint = transform.OfPoint(localPoint);

                        if (min == null)
                        {
                            min = worldPoint;
                            max = worldPoint;
                            continue;
                        }

                        min = new XYZ(
                            Math.Min(min.X, worldPoint.X),
                            Math.Min(min.Y, worldPoint.Y),
                            Math.Min(min.Z, worldPoint.Z));

                        max = new XYZ(
                            Math.Max(max.X, worldPoint.X),
                            Math.Max(max.Y, worldPoint.Y),
                            Math.Max(max.Z, worldPoint.Z));
                    }
                }
            }

            return new ElementBounds(element, min, max);
        }

        private bool Overlaps(
            ElementBounds first,
            ElementBounds second,
            double tolerance)
        {
            return
                first.Min.X <= second.Max.X + tolerance &&
                first.Max.X + tolerance >= second.Min.X &&
                first.Min.Y <= second.Max.Y + tolerance &&
                first.Max.Y + tolerance >= second.Min.Y &&
                first.Min.Z <= second.Max.Z + tolerance &&
                first.Max.Z + tolerance >= second.Min.Z;
        }

        private sealed class ElementBounds
        {
            public Element Element { get; }
            public XYZ Min { get; }
            public XYZ Max { get; }

            public ElementBounds(Element element, XYZ min, XYZ max)
            {
                Element = element;
                Min = min;
                Max = max;
            }
        }
    }
}
