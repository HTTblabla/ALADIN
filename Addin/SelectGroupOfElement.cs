using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;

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
                // Bước 1: Yêu cầu user pick 1 element
                Reference pickedRef = uiDoc.Selection.PickObject(
                    ObjectType.Element,
                    "Chọn một đối tượng để tìm Group chứa nó");

                Element pickedElement = doc.GetElement(pickedRef);
                if (pickedElement == null)
                {
                    message = "Không tìm thấy đối tượng.";
                    return Result.Failed;
                }

                // Bước 2: Kiểm tra xem element có thuộc Group không
                ElementId groupId = pickedElement.GroupId;

                if (groupId == ElementId.InvalidElementId)
                {
                    TaskDialog.Show("Thông báo",
                        $"Đối tượng \"{pickedElement.Name}\" (Id: {pickedElement.Id})\nkhông thuộc bất kỳ Group nào.");
                    return Result.Succeeded;
                }

                // Bước 3: Lấy Group element
                Group group = doc.GetElement(groupId) as Group;
                if (group == null)
                {
                    message = "Không thể lấy thông tin Group.";
                    return Result.Failed;
                }

                // Bước 4: Select Group trong UI
                uiDoc.Selection.SetElementIds(new List<ElementId> { group.Id });

                //// Bước 5: Zoom vào Group
                //uiDoc.ShowElements(group.Id);

                //TaskDialog.Show("Đã tìm thấy Group",
                //    $"Đối tượng:  {pickedElement.Name} (Id: {pickedElement.Id})\n" +
                //    $"Group:       {group.Name} (Id: {group.Id})\n" +
                //    $"Loại Group:  {group.GroupType?.Name ?? "N/A"}");

                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                // User nhấn Esc, thoát bình thường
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