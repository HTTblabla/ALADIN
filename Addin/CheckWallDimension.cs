using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class CheckBadDimensions : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            List<ElementId> badDims = new List<ElementId>();

            StringBuilder sb = new StringBuilder();

            var dimensions = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>()
                .ToList();

            foreach (Dimension dim in dimensions)
            {
                bool hasFace = false;
                bool hasCurve = false;
                bool hasEdge = false;
                bool suspiciousStableRef = false;

                List<string> stableRefs = new List<string>();

                foreach (Reference r in dim.References)
                {
                    if (r == null)
                        continue;

                    Element refElem = doc.GetElement(r.ElementId);

                    if (refElem == null)
                        continue;

                    GeometryObject geo = null;

                    try
                    {
                        geo = refElem.GetGeometryObjectFromReference(r);
                    }
                    catch
                    {
                    }

                    // Detect geometry types
                    if (geo is Face)
                        hasFace = true;

                    if (geo is Curve)
                        hasCurve = true;

                    if (geo is Edge)
                        hasEdge = true;

                    // Stable representation
                    try
                    {
                        string stable = r
                            .ConvertToStableRepresentation(doc)
                            .ToUpper();

                        stableRefs.Add(stable);

                        if (stable.Contains("EDGE") ||
                            stable.Contains("LINEAR") ||
                            stable.Contains("CUT"))
                        {
                            suspiciousStableRef = true;
                        }
                    }
                    catch
                    {
                    }
                }

                bool mixedRefs =
                    (hasFace && hasCurve) ||
                    (hasFace && hasEdge) ||
                    (hasCurve && hasEdge);

                bool isBad =
                    mixedRefs ||
                    suspiciousStableRef;

                if (isBad)
                {
                    badDims.Add(dim.Id);

                    sb.AppendLine(
                        $"DIM ID: {dim.Id.IntegerValue}");

                    sb.AppendLine(
                        $"Mixed Refs: {mixedRefs}");

                    sb.AppendLine(
                        $"Face: {hasFace} | Curve: {hasCurve} | Edge: {hasEdge}");

                    sb.AppendLine(
                        $"Suspicious Stable Ref: {suspiciousStableRef}");

                    sb.AppendLine("References:");

                    foreach (string s in stableRefs)
                    {
                        sb.AppendLine($"   {s}");
                    }

                    sb.AppendLine("--------------------------------");
                }
            }

            // Highlight bad dimensions
            if (badDims.Count > 0)
            {
                uidoc.Selection.SetElementIds(badDims);
            }

            TaskDialog.Show(
                "Dimension QA Check",
                $"Checked Dimensions: {dimensions.Count}\n" +
                $"Suspicious Dimensions: {badDims.Count}\n\n" +
                sb.ToString());

            return Result.Succeeded;
        }
    }
}