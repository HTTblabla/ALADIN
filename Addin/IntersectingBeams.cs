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
    public class SelectIntersectingBeams : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDoc =
                commandData.Application.ActiveUIDocument;

            Document doc =
                uiDoc.Document;

            try
            {
                IList<Reference> refs =
                    uiDoc.Selection.PickObjects(
                        ObjectType.Element,
                        new BeamSelectionFilter(),
                        "Select beam(s)");

                List<FamilyInstance> selectedBeams =
                    refs.Select(x => doc.GetElement(x))
                        .OfType<FamilyInstance>()
                        .ToList();

                List<FamilyInstance> allBeams =
                    new FilteredElementCollector(doc)
                        .OfCategory(
                            BuiltInCategory.OST_StructuralFraming)
                        .WhereElementIsNotElementType()
                        .OfType<FamilyInstance>()
                        .ToList();

                HashSet<ElementId> resultIds =
                    new HashSet<ElementId>();

                foreach (FamilyInstance sourceBeam in selectedBeams)
                {
                    foreach (FamilyInstance targetBeam in allBeams)
                    {
                        if (sourceBeam.Id == targetBeam.Id)
                            continue;

                        if (BeamsIntersect(
                            sourceBeam,
                            targetBeam))
                        {
                            resultIds.Add(
                                targetBeam.Id);
                        }
                    }
                }

                if (resultIds.Count == 0)
                {
                    TaskDialog.Show(
                        "ALADIN",
                        "No intersecting beams found.");

                    return Result.Succeeded;
                }

                uiDoc.Selection.SetElementIds(
                    resultIds);

                TaskDialog.Show(
                    "ALADIN",
                    $"Found {resultIds.Count} beam(s).");

                return Result.Succeeded;
            }
            catch (
                Autodesk.Revit.Exceptions
                .OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                message = ex.ToString();
                return Result.Failed;
            }
        }

        // public static — để PlaceFramingSectionDetails gọi được
        public static bool BeamsIntersect(
            FamilyInstance beam1,
            FamilyInstance beam2)
        {
            BoundingBoxXYZ bb1 =
                beam1.get_BoundingBox(null);

            BoundingBoxXYZ bb2 =
                beam2.get_BoundingBox(null);

            if (bb1 == null || bb2 == null)
                return false;

            Outline o1 =
                new Outline(bb1.Min, bb1.Max);

            Outline o2 =
                new Outline(bb2.Min, bb2.Max);

            if (!o1.Intersects(o2, 0.0))
                return false;

            Solid solid1 = GetLargestSolid(beam1);
            Solid solid2 = GetLargestSolid(beam2);

            if (solid1 == null || solid2 == null)
                return true;

            try
            {
                Solid intersectSolid =
                    BooleanOperationsUtils
                    .ExecuteBooleanOperation(
                        solid1,
                        solid2,
                        BooleanOperationsType.Intersect);

                if (intersectSolid != null &&
                    intersectSolid.Volume > 1e-6)
                {
                    return true;
                }
            }
            catch
            {
            }

            return true;
        }

        // public static — để PlaceFramingSectionDetails gọi được
        public static Solid GetLargestSolid(
            Element element)
        {
            Options opt =
                new Options();

            opt.DetailLevel =
                ViewDetailLevel.Fine;

            opt.ComputeReferences =
                false;

            GeometryElement geo =
                element.get_Geometry(opt);

            Solid largestSolid = null;

            double maxVolume = 0;

            foreach (GeometryObject obj in geo)
            {
                if (obj is Solid solid &&
                    solid.Volume > maxVolume)
                {
                    largestSolid = solid;
                    maxVolume = solid.Volume;
                }

                GeometryInstance gi =
                    obj as GeometryInstance;

                if (gi == null)
                    continue;

                foreach (GeometryObject instObj
                    in gi.GetInstanceGeometry())
                {
                    Solid instSolid =
                        instObj as Solid;

                    if (instSolid == null)
                        continue;

                    if (instSolid.Volume >
                        maxVolume)
                    {
                        largestSolid =
                            instSolid;

                        maxVolume =
                            instSolid.Volume;
                    }
                }
            }

            return largestSolid;
        }
    }

    public class BeamSelectionFilter
        : ISelectionFilter
    {
        public bool AllowElement(
            Element elem)
        {
            return elem.Category != null
                && elem.Category.Id.IntegerValue
                == (int)BuiltInCategory
                .OST_StructuralFraming;
        }

        public bool AllowReference(
            Reference reference,
            XYZ position)
        {
            return false;
        }
    }
}