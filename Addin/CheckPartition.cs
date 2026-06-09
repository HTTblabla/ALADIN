using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class CheckRebarPartition : IExternalCommand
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
                        new GroupSelectionFilter(),
                        "Select rebar groups");

                List<Group> groups =
                    refs.Select(x =>
                        doc.GetElement(x))
                    .OfType<Group>()
                    .ToList();

                HashSet<ElementId> wrongGroups =
                    new HashSet<ElementId>();

                foreach (Group group in groups)
                {
                    string groupName =
                        group.GroupType.Name;

                    bool hasError = false;

                    ICollection<ElementId> memberIds =
                        group.GetMemberIds();

                    foreach (ElementId id in memberIds)
                    {
                        Rebar rebar =
                            doc.GetElement(id)
                            as Rebar;

                        if (rebar == null)
                            continue;

                        string partition =
                            GetPartition(rebar);

                        if (!string.Equals(
                            partition,
                            groupName,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            hasError = true;
                            break;
                        }
                    }

                    if (hasError)
                    {
                        wrongGroups.Add(
                            group.Id);
                    }
                }

                if (wrongGroups.Count == 0)
                {
                    TaskDialog.Show(
                        "ALADIN",
                        "All groups are correct.");

                    return Result.Succeeded;
                }

                uiDoc.Selection.SetElementIds(
                    wrongGroups);

                TaskDialog.Show(
                    "ALADIN",
                    $"{wrongGroups.Count} group(s) have incorrect partition.");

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

        private string GetPartition(
            Rebar rebar)
        {
            Parameter p =
                rebar.get_Parameter(
                    BuiltInParameter.NUMBER_PARTITION_PARAM);

            return p?.AsString() ?? "";
        }
    }

    public class GroupSelectionFilter
        : ISelectionFilter
    {
        public bool AllowElement(
            Element elem)
        {
            return elem is Group;
        }

        public bool AllowReference(
            Reference reference,
            XYZ position)
        {
            return false;
        }
    }
}