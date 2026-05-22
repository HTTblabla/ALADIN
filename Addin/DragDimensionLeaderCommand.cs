using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class DragDimensionLeaderCommand : IExternalCommand
    {
        private const double DirectionTolerance = 1e-9;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uiDocument = commandData.Application.ActiveUIDocument;
            Document document = uiDocument.Document;

            List<Dimension> dimensions = GetSelectedDimensions(document, uiDocument);
            if (dimensions.Count == 0)
            {
                try
                {
                    IList<Reference> pickedReferences = uiDocument.Selection.PickObjects(
                        ObjectType.Element,
                        new DimensionSelectionFilter(),
                        "Select one or more dimensions");

                    dimensions = pickedReferences
                        .Select(reference => document.GetElement(reference))
                        .OfType<Dimension>()
                        .ToList();
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }
            }

            if (dimensions.Count == 0)
            {
                TaskDialog.Show("ALADIN", "No dimensions were selected.");
                return Result.Cancelled;
            }

            XYZ targetPoint;
            try
            {
                targetPoint = uiDocument.Selection.PickPoint("Click the point to drag the selected dimension leader(s) to");
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }

            int updatedCount = 0;
            int skippedCount = 0;

            using (Transaction transaction = new Transaction(document, "ALADIN - Drag dimension leaders"))
            {
                transaction.Start();

                foreach (Dimension dimension in dimensions)
                {
                    updatedCount += UpdateDimensionLeader(dimension, targetPoint, ref skippedCount);
                }

                transaction.Commit();
            }

            TaskDialog.Show(
                "ALADIN",
                $"Updated {updatedCount} dimension leader(s)." +
                (skippedCount > 0 ? $"\nSkipped {skippedCount} dimension or segment item(s)." : string.Empty));

            return updatedCount > 0 ? Result.Succeeded : Result.Cancelled;
        }

        private static List<Dimension> GetSelectedDimensions(Document document, UIDocument uiDocument)
        {
            return uiDocument.Selection
                .GetElementIds()
                .Select(document.GetElement)
                .OfType<Dimension>()
                .ToList();
        }

        private static int UpdateDimensionLeader(Dimension dimension, XYZ targetPoint, ref int skippedCount)
        {
            if (dimension.NumberOfSegments == 0)
            {
                if (!dimension.IsTextPositionAdjustable() || dimension.TextPosition == null || dimension.LeaderEndPosition == null)
                {
                    skippedCount++;
                    return 0;
                }

                dimension.LeaderEndPosition = BuildTargetLeaderPoint(
                    dimension.TextPosition,
                    dimension.LeaderEndPosition,
                    targetPoint);
                return 1;
            }

            int updated = 0;
            foreach (DimensionSegment segment in dimension.Segments)
            {
                if (!segment.IsTextPositionAdjustable() || segment.TextPosition == null || segment.LeaderEndPosition == null)
                {
                    skippedCount++;
                    continue;
                }

                segment.LeaderEndPosition = BuildTargetLeaderPoint(
                    segment.TextPosition,
                    segment.LeaderEndPosition,
                    targetPoint);
                updated++;
            }

            return updated;
        }

        private static XYZ BuildTargetLeaderPoint(XYZ textPosition, XYZ currentLeaderEnd, XYZ targetPoint)
        {
            XYZ currentLeaderVector = currentLeaderEnd - textPosition;
            double absX = Math.Abs(currentLeaderVector.X);
            double absY = Math.Abs(currentLeaderVector.Y);
            double absZ = Math.Abs(currentLeaderVector.Z);

            if (absX >= absY && absX >= absZ && absX > DirectionTolerance)
            {
                return new XYZ(targetPoint.X, currentLeaderEnd.Y, currentLeaderEnd.Z);
            }

            if (absY >= absX && absY >= absZ && absY > DirectionTolerance)
            {
                return new XYZ(currentLeaderEnd.X, targetPoint.Y, currentLeaderEnd.Z);
            }

            if (absZ > DirectionTolerance)
            {
                return new XYZ(currentLeaderEnd.X, currentLeaderEnd.Y, targetPoint.Z);
            }

            return targetPoint;
        }

        private class DimensionSelectionFilter : ISelectionFilter
        {
            public bool AllowElement(Element element)
            {
                return element is Dimension;
            }

            public bool AllowReference(Reference reference, XYZ position)
            {
                return false;
            }
        }
    }
}
