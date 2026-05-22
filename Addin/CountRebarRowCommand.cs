using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class CountRebarRowCommand : IExternalCommand
    {
        private const double GeometryTolerance = 0.00328084; // 1 mm in feet
        private const string CountParameterName = "count";

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uiDocument = commandData.Application.ActiveUIDocument;
            Document document = uiDocument.Document;

            List<Rebar> rebars = CollectTargetRebars(document, uiDocument);
            if (rebars.Count == 0)
            {
                TaskDialog.Show(
                    "ALADIN",
                    "Select one or more rebar elements before running Count Rebar Row.");
                return Result.Cancelled;
            }

            List<RebarDescriptor> descriptors = BuildDescriptors(rebars);
            if (descriptors.Count == 0)
            {
                TaskDialog.Show(
                    "ALADIN",
                    "No valid rebar geometry was found to evaluate horizontal rows.");
                return Result.Cancelled;
            }

            Dictionary<string, int> counts = descriptors
                .GroupBy(x => x.RowKey)
                .ToDictionary(group => group.Key, group => group.Count());

            int updatedCount = 0;
            int skippedCount = 0;

            using (Transaction transaction = new Transaction(document, "ALADIN - Count rebar rows"))
            {
                transaction.Start();

                foreach (RebarDescriptor descriptor in descriptors)
                {
                    if (!counts.TryGetValue(descriptor.RowKey, out int count))
                    {
                        skippedCount++;
                        continue;
                    }

                    if (TryWriteCount(descriptor.Rebar, count))
                    {
                        updatedCount++;
                    }
                    else
                    {
                        skippedCount++;
                    }
                }

                transaction.Commit();
            }

            TaskDialog.Show(
                "ALADIN",
                $"Updated parameter '{CountParameterName}' for {updatedCount} rebar(s)." +
                $"\nDetected {counts.Count} similar rebar group(s)." +
                (skippedCount > 0 ? $"\nSkipped {skippedCount} rebar(s)." : string.Empty));

            return updatedCount > 0 ? Result.Succeeded : Result.Cancelled;
        }

        private static List<Rebar> CollectTargetRebars(Document document, UIDocument uiDocument)
        {
            HashSet<ElementId> visitedElementIds = new HashSet<ElementId>();
            Dictionary<ElementId, Rebar> rebarsById = new Dictionary<ElementId, Rebar>();

            foreach (ElementId elementId in uiDocument.Selection.GetElementIds())
            {
                CollectRebarsFromElement(document, elementId, visitedElementIds, rebarsById);
            }

            return rebarsById.Values.ToList();
        }

        private static void CollectRebarsFromElement(
            Document document,
            ElementId elementId,
            ISet<ElementId> visitedElementIds,
            IDictionary<ElementId, Rebar> rebarsById)
        {
            if (!visitedElementIds.Add(elementId))
            {
                return;
            }

            Element? element = document.GetElement(elementId);
            if (element == null)
            {
                return;
            }

            if (element is Rebar rebar)
            {
                rebarsById[rebar.Id] = rebar;
                return;
            }

            if (element is Group group)
            {
                foreach (ElementId memberId in group.GetMemberIds())
                {
                    CollectRebarsFromElement(document, memberId, visitedElementIds, rebarsById);
                }
            }
        }

        private static List<RebarDescriptor> BuildDescriptors(IEnumerable<Rebar> rebars)
        {
            List<RebarDescriptor> descriptors = new List<RebarDescriptor>();

            foreach (Rebar rebar in rebars)
            {
                RebarDescriptor? descriptor = TryCreateDescriptor(rebar);
                if (descriptor != null)
                {
                    descriptors.Add(descriptor);
                }
            }

            return descriptors;
        }

        private static RebarDescriptor? TryCreateDescriptor(Rebar rebar)
        {
            string rebarNumber = GetRebarNumber(rebar);
            if (string.IsNullOrWhiteSpace(rebarNumber))
            {
                return null;
            }

            IList<Curve> curves = rebar.GetCenterlineCurves(
                false,
                false,
                false,
                MultiplanarOption.IncludeAllMultiplanarCurves,
                0);

            if (curves.Count == 0)
            {
                return null;
            }

            List<XYZ> endpoints = new List<XYZ>();
            foreach (Curve curve in curves)
            {
                endpoints.Add(curve.GetEndPoint(0));
                endpoints.Add(curve.GetEndPoint(1));
            }

            if (!TryGetPrimaryEndpoints(endpoints, out XYZ startPoint, out XYZ endPoint))
            {
                return null;
            }

            XYZ axis = endPoint - startPoint;
            XYZ planAxis = new XYZ(axis.X, axis.Y, 0.0);
            if (planAxis.GetLength() < GeometryTolerance)
            {
                return null;
            }

            XYZ direction = planAxis.Normalize();
            if (ShouldFlip(direction))
            {
                direction = direction.Negate();

                XYZ swap = startPoint;
                startPoint = endPoint;
                endPoint = swap;
            }

            string rowKey = BuildRowKey(rebarNumber, curves, startPoint, endPoint);
            return new RebarDescriptor(rebar, rowKey);
        }

        private static string GetRebarNumber(Rebar rebar)
        {
            Parameter? parameter = rebar.get_Parameter(BuiltInParameter.REBAR_NUMBER);
            if (parameter == null)
            {
                return string.Empty;
            }

            string? value = parameter.AsString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }

            value = parameter.AsValueString();
            return value == null ? string.Empty : value.Trim();
        }

        private static bool TryGetPrimaryEndpoints(IList<XYZ> points, out XYZ startPoint, out XYZ endPoint)
        {
            startPoint = XYZ.Zero;
            endPoint = XYZ.Zero;

            if (points.Count < 2)
            {
                return false;
            }

            double maxDistance = 0.0;
            for (int i = 0; i < points.Count - 1; i++)
            {
                XYZ pointA = points[i];
                XYZ pointAPlan = new XYZ(pointA.X, pointA.Y, 0.0);

                for (int j = i + 1; j < points.Count; j++)
                {
                    XYZ pointB = points[j];
                    XYZ pointBPlan = new XYZ(pointB.X, pointB.Y, 0.0);
                    double distance = pointAPlan.DistanceTo(pointBPlan);
                    if (distance > maxDistance)
                    {
                        maxDistance = distance;
                        startPoint = pointA;
                        endPoint = pointB;
                    }
                }
            }

            return maxDistance >= GeometryTolerance;
        }

        private static bool ShouldFlip(XYZ direction)
        {
            if (Math.Abs(direction.X) >= GeometryTolerance)
            {
                return direction.X < 0.0;
            }

            return direction.Y < 0.0;
        }

        private static string BuildRowKey(string rebarNumber, IEnumerable<Curve> curves, XYZ startPoint, XYZ endPoint)
        {
            XYZ startPlan = ProjectToPlan(startPoint);
            XYZ endPlan = ProjectToPlan(endPoint);
            XYZ vector = endPlan - startPlan;
            double vectorLength = vector.GetLength();
            if (vectorLength < GeometryTolerance)
            {
                vector = XYZ.Zero;
            }
            else
            {
                vector = vector.Normalize();
            }

            string geometrySignature = BuildGeometrySignature(curves);

            return string.Join(
                "|",
                rebarNumber,
                Quantize(startPlan.DistanceTo(endPlan)),
                Quantize(vector.X),
                Quantize(vector.Y),
                Quantize(startPoint.Z),
                Quantize(endPoint.Z),
                geometrySignature);
        }

        private static XYZ ProjectToPlan(XYZ point)
        {
            return new XYZ(point.X, point.Y, 0.0);
        }

        private static string BuildGeometrySignature(IEnumerable<Curve> curves)
        {
            List<string> parts = new List<string>();

            foreach (Curve curve in curves)
            {
                XYZ startPlan = ProjectToPlan(curve.GetEndPoint(0));
                XYZ endPlan = ProjectToPlan(curve.GetEndPoint(1));
                XYZ segment = endPlan - startPlan;
                double segmentLength = segment.GetLength();
                XYZ normalized = XYZ.Zero;

                if (segmentLength >= GeometryTolerance)
                {
                    normalized = segment.Normalize();
                    if (ShouldFlip(normalized))
                    {
                        normalized = normalized.Negate();
                    }
                }

                parts.Add(curve.GetType().Name);
                parts.Add(Quantize(curve.Length));
                parts.Add(Quantize(segmentLength));
                parts.Add(Quantize(normalized.X));
                parts.Add(Quantize(normalized.Y));
            }

            parts.Sort(StringComparer.Ordinal);
            return string.Join(";", parts);
        }

        private static string Quantize(double value)
        {
            return Math.Round(value / GeometryTolerance).ToString(CultureInfo.InvariantCulture);
        }

        private static bool TryWriteCount(Rebar rebar, int count)
        {
            Parameter? parameter = FindWritableCountParameter(rebar);
            if (parameter == null)
            {
                return false;
            }

            switch (parameter.StorageType)
            {
                case StorageType.Integer:
                    return parameter.Set(count);

                case StorageType.Double:
                    return parameter.Set(count);

                case StorageType.String:
                    return parameter.Set(count.ToString(CultureInfo.InvariantCulture));

                default:
                    return false;
            }
        }

        private static Parameter? FindWritableCountParameter(Rebar rebar)
        {
            Parameter? directMatch = rebar.LookupParameter(CountParameterName);
            if (directMatch != null && !directMatch.IsReadOnly)
            {
                return directMatch;
            }

            foreach (Parameter parameter in rebar.Parameters)
            {
                Definition? definition = parameter.Definition;
                if (definition == null || parameter.IsReadOnly)
                {
                    continue;
                }

                if (string.Equals(definition.Name, CountParameterName, StringComparison.OrdinalIgnoreCase))
                {
                    return parameter;
                }
            }

            return null;
        }

        private class RebarDescriptor
        {
            public RebarDescriptor(Rebar rebar, string rowKey)
            {
                Rebar = rebar;
                RowKey = rowKey;
            }

            public Rebar Rebar { get; }

            public string RowKey { get; }
        }
    }
}
