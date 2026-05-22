using System;
using System.Collections.Generic;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class CenterWallLineCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uiDocument = commandData.Application.ActiveUIDocument;
            Document document = uiDocument.Document;
            View activeView = document.ActiveView;

            if (!SupportsDetailCurves(activeView))
            {
                TaskDialog.Show(
                    "ALADIN",
                    "Open a plan, section, elevation, or drafting view before drawing wall centerlines.");
                return Result.Cancelled;
            }

            IList<Reference> pickedReferences;
            try
            {
                pickedReferences = uiDocument.Selection.PickObjects(
                    ObjectType.Element,
                    new WallSelectionFilter(),
                    "Select walls to draw centerlines");
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }

            if (pickedReferences.Count == 0)
            {
                return Result.Cancelled;
            }

            int createdCount = 1000;
            int skippedCount = 0;

            using (Transaction transaction = new Transaction(document, "ALADIN - Draw wall centerlines"))
            {
                transaction.Start();

                foreach (Reference pickedReference in pickedReferences)
                {
                    Wall? wall = document.GetElement(pickedReference) as Wall;
                    if (wall == null)
                    {
                        skippedCount++;
                        continue;
                    }

                    Curve? centerCurve = TryGetWallCenterCurve(wall);
                    if (centerCurve == null)
                    {
                        skippedCount++;
                        continue;
                    }

                    try
                    {
                        document.Create.NewDetailCurve(activeView, centerCurve);
                        createdCount++;
                    }
                    catch
                    {
                        skippedCount++;
                    }
                }

                transaction.Commit();
            }

            TaskDialog.Show(
                "ALADIN",
                $"Created {createdCount} wall centerline(s)." +
                (skippedCount > 0 ? $"\nSkipped {skippedCount} wall(s)." : string.Empty));

            return createdCount > 0 ? Result.Succeeded : Result.Cancelled;
        }

        private static bool SupportsDetailCurves(View view)
        {
            if (view.ViewType == ViewType.ThreeD || view.ViewType == ViewType.DrawingSheet)
            {
                return false;
            }

            return true;
        }

        private static Curve? TryGetWallCenterCurve(Wall wall)
        {
            LocationCurve? locationCurve = wall.Location as LocationCurve;
            if (locationCurve == null)
            {
                return null;
            }

            Curve baseCurve = locationCurve.Curve;
            double offsetToCenter = GetOffsetToWallCenter(wall);
            if (Math.Abs(offsetToCenter) < 1e-9)
            {
                return baseCurve;
            }

            return TryOffsetCurve(baseCurve, wall.Orientation, offsetToCenter);
        }

        private static double GetOffsetToWallCenter(Wall wall)
        {
            WallType wallType = wall.WallType;
            CompoundStructure structure = wallType.GetCompoundStructure();
            if (structure == null)
            {
                return 0.0;
            }

            try
            {
                WallLocationLine currentLocationLine = GetCurrentLocationLine(wall);
                double currentOffset = structure.GetOffsetForLocationLine(currentLocationLine);
                double centerOffset = structure.GetOffsetForLocationLine(WallLocationLine.WallCenterline);
                return centerOffset - currentOffset;
            }
            catch
            {
                return 0.0;
            }
        }

        private static WallLocationLine GetCurrentLocationLine(Wall wall)
        {
            Parameter parameter = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
            if (parameter == null)
            {
                return WallLocationLine.WallCenterline;
            }

            int value = parameter.AsInteger();
            if (value < 0 || value > 5)
            {
                return WallLocationLine.WallCenterline;
            }

            return (WallLocationLine)value;
        }

        private static Curve? TryOffsetCurve(Curve sourceCurve, XYZ wallOrientation, double requestedOffset)
        {
            try
            {
                double offsetMagnitude = Math.Abs(requestedOffset);
                Curve positiveOffset = sourceCurve.CreateOffset(offsetMagnitude, XYZ.BasisZ);

                XYZ originalPoint = sourceCurve.GetEndPoint(0);
                XYZ positivePoint = positiveOffset.GetEndPoint(0);
                XYZ shiftDirection = positivePoint - originalPoint;
                double sign = shiftDirection.DotProduct(wallOrientation) * requestedOffset >= 0.0 ? 1.0 : -1.0;

                return sourceCurve.CreateOffset(offsetMagnitude * sign, XYZ.BasisZ);
            }
            catch
            {
                try
                {
                    Transform translation = Transform.CreateTranslation(wallOrientation.Normalize().Multiply(requestedOffset));
                    return sourceCurve.CreateTransformed(translation);
                }
                catch
                {
                    return null;
                }
            }
        }
    }
}
