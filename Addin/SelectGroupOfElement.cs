using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ALADIN
{
    /// <summary>
    /// Chọn Group chứa các đối tượng đang chọn (hoặc đối tượng được pick).
    /// - Đối tượng là Group sẵn: giữ nguyên Group đó.
    /// - Đối tượng nằm trong Group (model / detail / attached detail): chọn Group chứa nó.
    /// - Đối tượng không thuộc Group nào: bỏ qua. Nếu không có đối tượng nào thuộc Group
    ///   thì giữ nguyên selection hiện tại và báo cho người dùng.
    /// </summary>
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
                var source = new List<Element>();

                foreach (ElementId id in uiDoc.Selection.GetElementIds())
                {
                    Element el = doc.GetElement(id);
                    if (el != null) source.Add(el);
                }

                if (source.Count == 0)
                {
                    // Chưa chọn gì => yêu cầu pick
                    Reference pickedRef = uiDoc.Selection.PickObject(
                        ObjectType.Element,
                        "Chọn một đối tượng để tìm Group chứa nó");

                    Element picked = doc.GetElement(pickedRef);
                    if (picked == null)
                    {
                        message = "Không tìm thấy đối tượng.";
                        return Result.Failed;
                    }
                    source.Add(picked);
                }

                var groupIds = new List<ElementId>();
                int notInGroup = 0;

                foreach (Element el in source)
                {
                    if (el is Group)
                    {
                        // Bản thân là Group (Revit thường chọn nguyên Group khi click vào thành viên).
                        groupIds.Add(el.Id);
                    }
                    else if (el.GroupId != null && el.GroupId != ElementId.InvalidElementId)
                    {
                        groupIds.Add(el.GroupId);
                    }
                    else
                    {
                        notInGroup++;
                    }
                }

                groupIds = groupIds.Distinct().ToList();

                if (groupIds.Count == 0)
                {
                    // Giữ nguyên selection hiện tại, chỉ báo kết quả.
                    TaskDialog.Show("Thông báo", source.Count == 1
                        ? $"Đối tượng (Id: {source[0].Id}) không thuộc Group nào."
                        : $"Không có đối tượng nào trong {source.Count} đối tượng đã chọn thuộc Group.");
                    return Result.Cancelled;
                }

                uiDoc.Selection.SetElementIds(groupIds);

                if (notInGroup > 0)
                {
                    TaskDialog.Show("Thông báo",
                        $"Đã chọn {groupIds.Count} Group.\n{notInGroup} đối tượng không thuộc Group nào nên bị bỏ qua.");
                }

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
