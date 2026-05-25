```csharp
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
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

        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDocument =
                commandData.Application.ActiveUIDocument;

            Document document = uiDocument.Document;

            List<Rebar> allRebars =
                CollectTargetRebars(document, uiDocument);

            if (allRebars.Count == 0)
            {
                TaskDialog.Show(
                    "ALADIN",
                    "Select one or more rebar elements before running Count Rebar Row.");

                return Result.Cancelled;
            }

            List<DiameterEntry> availableDiameters =
                GetAvailableDiameters(document, allRebars);

            RebarRoleDialog dialog =
                new RebarRoleDialog(availableDiameters);

            if (dialog.ShowDialog() != DialogResult.OK)
                return Result.Cancelled;

            HashSet<string> excludeKeys =
                dialog.ExcludeDiameterKeys;

            HashSet<string> supportKeys =
                dialog.SupportDiameterKeys;

            List<Rebar> mainRebars = new List<Rebar>();
            List<Rebar> supportRebars = new List<Rebar>();

            foreach (Rebar rebar in allRebars)
            {
                string dKey = GetDiameterKey(rebar);

                if (excludeKeys.Contains(dKey))
                    continue;

                if (supportKeys.Contains(dKey))
                    supportRebars.Add(rebar);
                else
                    mainRebars.Add(rebar);
            }

            // MAIN
            List<RebarDescriptor> mainDescriptors =
                BuildMainDescriptors(mainRebars);

            Dictionary<string, int> mainCounts =
                mainDescriptors
                .GroupBy(x => x.RowKey)
                .ToDictionary(g => g.Key, g => g.Count());

            // SUPPORT
            List<RebarDescriptor> supportDescriptors =
                BuildSupportDescriptors(supportRebars);

            Dictionary<string, int> supportCounts =
                supportDescriptors
                .GroupBy(x => x.RowKey)
                .ToDictionary(g => g.Key, g => g.Count());

            int updatedCount = 0;
            int skippedCount = 0;

            using (Transaction transaction =
                new Transaction(document, "ALADIN - Count rebar rows"))
            {
                transaction.Start();

                foreach (RebarDescriptor descriptor in mainDescriptors)
                {
                    if (!mainCounts.TryGetValue(
                        descriptor.RowKey,
                        out int count))
                    {
                        skippedCount++;
                        continue;
                    }

                    if (TryWriteCount(descriptor.Rebar, count))
                        updatedCount++;
                    else
                        skippedCount++;
                }

                foreach (RebarDescriptor descriptor in supportDescriptors)
                {
                    if (!supportCounts.TryGetValue(
                        descriptor.RowKey,
                        out int count))
                    {
                        skippedCount++;
                        continue;
                    }

                    if (TryWriteCount(descriptor.Rebar, count))
                        updatedCount++;
                    else
                        skippedCount++;
                }

                transaction.Commit();
            }

            TaskDialog.Show(
                "ALADIN",
                $"Updated parameter '{CountParameterName}' for {updatedCount} rebar(s)." +
                $"\nMain rebar groups: {mainCounts.Count}" +
                $"\nSupport bar groups: {supportCounts.Count}" +
                (skippedCount > 0
                    ? $"\nSkipped {skippedCount} rebar(s)."
                    : string.Empty));

            return updatedCount > 0
                ? Result.Succeeded
                : Result.Cancelled;
        }

        // ================================================================
        // MAIN REBAR
        // ================================================================

        private static List<RebarDescriptor> BuildMainDescriptors(
            IEnumerable<Rebar> rebars)
        {
            List<RebarDescriptor> descriptors =
                new List<RebarDescriptor>();

            foreach (Rebar rebar in rebars)
            {
                RebarDescriptor descriptor =
                    TryCreateMainDescriptor(rebar);

                if (descriptor != null)
                    descriptors.Add(descriptor);
            }

            return descriptors;
        }

        private static RebarDescriptor TryCreateMainDescriptor(
            Rebar rebar)
        {
            string rebarNumber = GetRebarNumber(rebar);

            if (string.IsNullOrWhiteSpace(rebarNumber))
                return null;

            IList<Curve> curves =
                rebar.GetCenterlineCurves(
                    false,
                    false,
                    false,
                    MultiplanarOption.IncludeAllMultiplanarCurves,
                    0);

            if (curves.Count == 0)
                return null;

            XYZ startPoint;
            XYZ endPoint;

            if (!TryGetPrimaryEndpoints(
                curves,
                out startPoint,
                out endPoint))
            {
                return null;
            }

            XYZ startPlan = ProjectToPlan(startPoint);
            XYZ endPlan = ProjectToPlan(endPoint);

            XYZ vector = endPlan - startPlan;

            double vLen = vector.GetLength();

            vector =
                vLen < GeometryTolerance
                ? XYZ.Zero
                : vector.Normalize();

            // IMPORTANT:
            // giữ nguyên orientation thật
            // không flip
            // không swap

            string rowKey = string.Join("|",
                rebarNumber,
                Quantize(startPlan.DistanceTo(endPlan)),
                Quantize(vector.X),
                Quantize(vector.Y),
                Quantize(startPoint.Z),
                Quantize(endPoint.Z),
                BuildGeometrySignature(curves));

            return new RebarDescriptor(
                rebar,
                rowKey,
                startPlan.DistanceTo(endPlan),
                0,
                startPoint,
                endPoint);
        }

        // ================================================================
        // SUPPORT REBAR
        // ================================================================

        private static List<RebarDescriptor> BuildSupportDescriptors(
            IEnumerable<Rebar> rebars)
        {
            List<RebarDescriptor> descriptors =
                new List<RebarDescriptor>();

            foreach (Rebar rebar in rebars)
            {
                RebarDescriptor descriptor =
                    TryCreateSupportDescriptor(rebar);

                if (descriptor != null)
                    descriptors.Add(descriptor);
            }

            return descriptors;
        }

        private static RebarDescriptor TryCreateSupportDescriptor(
            Rebar rebar)
        {
            string rebarNumber = GetRebarNumber(rebar);

            if (string.IsNullOrWhiteSpace(rebarNumber))
                return null;

            IList<Curve> curves =
                rebar.GetCenterlineCurves(
                    false,
                    false,
                    false,
                    MultiplanarOption.IncludeAllMultiplanarCurves,
                    0);

            if (curves.Count == 0)
                return null;

            Curve mainCurve = null;

            double maxPlanLen = 0.0;

            foreach (Curve curve in curves)
            {
                double pLen =
                    ProjectToPlan(
                        curve.GetEndPoint(1)
                        - curve.GetEndPoint(0))
                    .GetLength();

                if (pLen > maxPlanLen)
                {
                    maxPlanLen = pLen;
                    mainCurve = curve;
                }
            }

            if (mainCurve == null)
                return null;

            XYZ axisDir =
                ProjectToPlan(
                    mainCurve.GetEndPoint(1)
                    - mainCurve.GetEndPoint(0));

            if (axisDir.GetLength() < GeometryTolerance)
                return null;

            axisDir = axisDir.Normalize();

            // IMPORTANT:
            // KHÔNG flip direction

            double minLocalX = double.MaxValue;
            double maxLocalX = double.MinValue;

            foreach (Curve curve in curves)
            {
                foreach (XYZ pt in new[]
                {
                    curve.GetEndPoint(0),
                    curve.GetEndPoint(1)
                })
                {
                    double localX =
                        pt.X * axisDir.X +
                        pt.Y * axisDir.Y;

                    if (localX < minLocalX)
                        minLocalX = localX;

                    if (localX > maxLocalX)
                        maxLocalX = localX;
                }
            }

            double midLocalX =
                (minLocalX + maxLocalX) / 2.0;

            double span =
                maxLocalX - minLocalX;

            string rowKey = string.Join("|",
                rebarNumber,
                Quantize(midLocalX),
                Quantize(span),
                BuildSupportGeometrySignature(curves));

            return new RebarDescriptor(
                rebar,
                rowKey,
                minLocalX,
                maxLocalX,
                mainCurve.GetEndPoint(0),
                mainCurve.GetEndPoint(1));
        }

        // ================================================================
        // HELPERS
        // ================================================================

        private static bool TryGetPrimaryEndpoints(
            IList<Curve> curves,
            out XYZ startPoint,
            out XYZ endPoint)
        {
            startPoint = XYZ.Zero;
            endPoint = XYZ.Zero;

            if (curves == null || curves.Count == 0)
                return false;

            Curve mainCurve = null;

            double maxPlanLength = 0.0;

            foreach (Curve curve in curves)
            {
                XYZ planVec =
                    ProjectToPlan(
                        curve.GetEndPoint(1)
                        - curve.GetEndPoint(0));

                double planLen =
                    planVec.GetLength();

                if (planLen > maxPlanLength)
                {
                    maxPlanLength = planLen;
                    mainCurve = curve;
                }
            }

            if (mainCurve == null ||
                maxPlanLength < GeometryTolerance)
            {
                return false;
            }

            // GIỮ orientation thật
            startPoint = mainCurve.GetEndPoint(0);
            endPoint = mainCurve.GetEndPoint(1);

            return true;
        }

        private static XYZ ProjectToPlan(XYZ point)
        {
            return new XYZ(point.X, point.Y, 0.0);
        }

        private static string BuildGeometrySignature(
            IEnumerable<Curve> curves)
        {
            List<string> parts =
                new List<string>();

            foreach (Curve curve in curves)
            {
                XYZ start =
                    curve.GetEndPoint(0);

                XYZ end =
                    curve.GetEndPoint(1);

                XYZ seg =
                    ProjectToPlan(end)
                    - ProjectToPlan(start);

                double planLen =
                    seg.GetLength();

                XYZ norm = XYZ.Zero;

                if (planLen >= GeometryTolerance)
                    norm = seg.Normalize();

                // IMPORTANT:
                // giữ nguyên direction
                // giữ nguyên curve order

                parts.Add(string.Join(",",
                    curve.GetType().Name,
                    Quantize(curve.Length),
                    Quantize(planLen),
                    Quantize(norm.X),
                    Quantize(norm.Y),
                    Quantize(start.Z),
                    Quantize(end.Z)));
            }

            // IMPORTANT:
            // KHÔNG SORT

            return string.Join(";", parts);
        }

        private static string BuildSupportGeometrySignature(
            IEnumerable<Curve> curves)
        {
            List<string> parts =
                new List<string>();

            foreach (Curve curve in curves)
            {
                XYZ start =
                    curve.GetEndPoint(0);

                XYZ end =
                    curve.GetEndPoint(1);

                XYZ seg =
                    ProjectToPlan(end)
                    - ProjectToPlan(start);

                double planLen =
                    seg.GetLength();

                XYZ norm = XYZ.Zero;

                if (planLen >= GeometryTolerance)
                    norm = seg.Normalize();

                parts.Add(string.Join(",",
                    curve.GetType().Name,
                    Quantize(curve.Length),
                    Quantize(planLen),
                    Quantize(norm.X),
                    Quantize(norm.Y),
                    Quantize(start.Z),
                    Quantize(end.Z)));
            }

            return string.Join(";", parts);
        }

        private static string Quantize(double value)
        {
            return Math.Round(
                value / GeometryTolerance)
                .ToString(CultureInfo.InvariantCulture);
        }

        private static string GetRebarNumber(Rebar rebar)
        {
            Parameter parameter =
                rebar.get_Parameter(
                    BuiltInParameter.REBAR_NUMBER);

            if (parameter == null)
                return string.Empty;

            string value = parameter.AsString();

            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();

            value = parameter.AsValueString();

            return value == null
                ? string.Empty
                : value.Trim();
        }

        private static bool TryWriteCount(
            Rebar rebar,
            int count)
        {
            Parameter parameter =
                FindWritableCountParameter(rebar);

            if (parameter == null)
                return false;

            switch (parameter.StorageType)
            {
                case StorageType.Integer:
                    return parameter.Set(count);

                case StorageType.Double:
                    return parameter.Set((double)count);

                case StorageType.String:
                    return parameter.Set(
                        count.ToString(
                            CultureInfo.InvariantCulture));

                default:
                    return false;
            }
        }

        private static Parameter FindWritableCountParameter(
            Rebar rebar)
        {
            Parameter directMatch =
                rebar.LookupParameter(
                    CountParameterName);

            if (directMatch != null &&
                !directMatch.IsReadOnly)
            {
                return directMatch;
            }

            foreach (Parameter parameter in rebar.Parameters)
            {
                Definition definition =
                    parameter.Definition;

                if (definition == null ||
                    parameter.IsReadOnly)
                {
                    continue;
                }

                if (string.Equals(
                    definition.Name,
                    CountParameterName,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return parameter;
                }
            }

            return null;
        }

        private static List<Rebar> CollectTargetRebars(
            Document document,
            UIDocument uiDocument)
        {
            HashSet<ElementId> visitedElementIds =
                new HashSet<ElementId>();

            Dictionary<ElementId, Rebar> rebarsById =
                new Dictionary<ElementId, Rebar>();

            foreach (ElementId elementId
                in uiDocument.Selection.GetElementIds())
            {
                CollectRebarsFromElement(
                    document,
                    elementId,
                    visitedElementIds,
                    rebarsById);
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
                return;

            Element element =
                document.GetElement(elementId);

            if (element == null)
                return;

            if (element is Rebar rebar)
            {
                rebarsById[rebar.Id] = rebar;
                return;
            }

            if (element is Group group)
            {
                foreach (ElementId memberId
                    in group.GetMemberIds())
                {
                    CollectRebarsFromElement(
                        document,
                        memberId,
                        visitedElementIds,
                        rebarsById);
                }
            }
        }

        private static List<DiameterEntry> GetAvailableDiameters(
            Document document,
            IEnumerable<Rebar> rebars)
        {
            Dictionary<string, DiameterEntry> map =
                new Dictionary<string, DiameterEntry>();

            foreach (Rebar rebar in rebars)
            {
                string key =
                    GetDiameterKey(rebar);

                string label =
                    GetDiameterLabel(document, rebar);

                if (!string.IsNullOrWhiteSpace(key) &&
                    !map.ContainsKey(key))
                {
                    map[key] =
                        new DiameterEntry(key, label);
                }
            }

            List<DiameterEntry> list =
                map.Values.ToList();

            list.Sort((a, b) =>
                string.Compare(
                    a.Label,
                    b.Label,
                    StringComparison.OrdinalIgnoreCase));

            return list;
        }

        private static string GetDiameterKey(Rebar rebar)
        {
            ElementId typeId =
                rebar.GetTypeId();

            if (typeId == null ||
                typeId == ElementId.InvalidElementId)
            {
                return string.Empty;
            }

            return typeId.IntegerValue
                .ToString(CultureInfo.InvariantCulture);
        }

        private static string GetDiameterLabel(
            Document document,
            Rebar rebar)
        {
            ElementId typeId =
                rebar.GetTypeId();

            if (typeId == null ||
                typeId == ElementId.InvalidElementId)
            {
                return "Unknown";
            }

            RebarBarType barType =
                document.GetElement(typeId)
                as RebarBarType;

            if (barType == null)
            {
                return typeId.IntegerValue
                    .ToString(CultureInfo.InvariantCulture);
            }

            Parameter diamParam =
                barType.get_Parameter(
                    BuiltInParameter.REBAR_BAR_DIAMETER);

            if (diamParam != null)
            {
                double diamMm =
                    Math.Round(
                        diamParam.AsDouble() * 304.8);

                return $"D{diamMm} ({barType.Name})";
            }

            return barType.Name;
        }

        // ================================================================
        // INNER CLASS
        // ================================================================

        private class RebarDescriptor
        {
            public RebarDescriptor(
                Rebar rebar,
                string rowKey,
                double minLocalX = 0,
                double maxLocalX = 0,
                XYZ startXYZ = null,
                XYZ endXYZ = null)
            {
                Rebar = rebar;
                RowKey = rowKey;
                MinLocalX = minLocalX;
                MaxLocalX = maxLocalX;
                StartXYZ = startXYZ ?? XYZ.Zero;
                EndXYZ = endXYZ ?? XYZ.Zero;
            }

            public Rebar Rebar { get; }

            public string RowKey { get; }

            public double MinLocalX { get; }

            public double MaxLocalX { get; }

            public XYZ StartXYZ { get; }

            public XYZ EndXYZ { get; }
        }
    }
}
```
