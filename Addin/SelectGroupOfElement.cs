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
    public class SelectElementGroup : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiApp = commandData.Application;
            UIDocument uiDoc = uiApp.ActiveUIDocument;
            Document doc = uiDoc.Document;

            try
            {
                Element pickedElement = null;

                // Kiểm tra xem user đã chọn element nào chưa
                ICollection<ElementId> currentSelection = uiDoc.Selection.GetElementIds();

                if (currentSelection.Count != 0)
                {
                    List<ElementId> groupIds = new List<ElementId>();

                    foreach (ElementId id in currentSelection)
                    {
                        Element el = doc.GetElement(id);
                        if (el.GroupId != ElementId.InvalidElementId)
                            groupIds.Add(el.GroupId);
                    }

                    // Loại trùng
                    groupIds = groupIds.Distinct().ToList();

                    // Select tất cả group
                    uiDoc.Selection.SetElementIds(groupIds);
                    return Result.Succeeded;
                }
                else
                {
                    // Chưa chọn gì  => yêu cầu pick
                    Reference pickedRef = uiDoc.Selection.PickObject(
                        ObjectType.Element,
                        "Chọn một đối tượng để tìm Group chứa nó");

                    pickedElement = doc.GetElement(pickedRef);
                }

                if (pickedElement == null)
                {
                    message = "Không tìm thấy đối tượng.";
                    return Result.Failed;
                }

                // Kiểm tra element có thuộc Group không
                ElementId groupId = pickedElement.GroupId;

                if (groupId == ElementId.InvalidElementId)
                {
                    TaskDialog.Show("Thông báo",
                        $"Đối tượng \"{pickedElement.Name}\" (Id: {pickedElement.Id})\nkhông thuộc bất kỳ Group nào.");
                    return Result.Succeeded;
                }

                // Lấy Group element
                Group group = doc.GetElement(groupId) as Group;
                if (group == null)
                {
                    message = "Không thể lấy thông tin Group.";
                    return Result.Failed;
                }

                // Select Group và zoom vào
                uiDoc.Selection.SetElementIds(new List<ElementId> { group.Id });
                //uiDoc.ShowElements(group.Id);

                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
}