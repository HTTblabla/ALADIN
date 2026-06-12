using System;
using System.Collections.Generic;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class PickByFilter : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;

            try
            {
                // ===== Cấu hình filter =====

                FilterSelection filter = new FilterSelection
                {
                    AllowRebar = true,
                    AllowGroup = true,
                    AllowWall = false,
                    AllowFloor = false,
                    AllowBeam = false,
                    AllowColumn = false
                };

                // ===== Pick nhiều đối tượng =====

                IList<Reference> refs =
                    uiDoc.Selection.PickObjects(
                        ObjectType.Element,
                        filter,
                        "Select elements");

                List<string> lines = new List<string>();

                foreach (Reference r in refs)
                {
                    Element e = doc.GetElement(r);

                    lines.Add(
                        $"{e.Id.IntegerValue} - {e.Category?.Name}");
                }

                TaskDialog.Show(
                    "Selection Result",
                    $"Selected {lines.Count} element(s)");

                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                message = ex.ToString();
                return Result.Failed;
            }
        }
    }

    public class FilterSelection : ISelectionFilter
    {
        public bool AllowRebar { get; set; }
        public bool AllowGroup { get; set; }
        public bool AllowWall { get; set; }
        public bool AllowFloor { get; set; }
        public bool AllowBeam { get; set; }
        public bool AllowColumn { get; set; }

        public bool AllowElement(Element elem)
        {
            // Rebar
            if (elem is Rebar)
                return AllowRebar;

            // Group
            if (elem is Group)
                return AllowGroup;

            // Wall
            if (elem is Wall)
                return AllowWall;

            // Floor
            if (elem is Floor)
                return AllowFloor;

            // Beam
            if (elem.Category != null &&
                elem.Category.Id.IntegerValue ==
                (int)BuiltInCategory.OST_StructuralFraming)
            {
                return AllowBeam;
            }

            // Column
            if (elem.Category != null &&
                elem.Category.Id.IntegerValue ==
                (int)BuiltInCategory.OST_StructuralColumns)
            {
                return AllowColumn;
            }

            return false;
        }

        public bool AllowReference(
            Reference reference,
            XYZ position)
        {
            return true;
        }
    }
}