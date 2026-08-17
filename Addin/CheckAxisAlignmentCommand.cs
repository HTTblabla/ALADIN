using System;
using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class CheckAxisAlignmentCommand : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;
            View activeView = doc.ActiveView;

            if (activeView.ViewType == ViewType.ThreeD ||
                activeView.ViewType == ViewType.DrawingSheet)
            {
                TaskDialog.Show(
                    "ALADIN",
                    "Hãy mở một view mặt bằng (Plan) trước khi chạy tool.");
                return Result.Cancelled;
            }

            try
            {
                Reference ref1 = uiDoc.Selection.PickObject(
                    ObjectType.Element,
                    new GridSelectionFilter(),
                    "Chọn trục tham chiếu thứ 1 (phương X)");

                Reference ref2 = uiDoc.Selection.PickObject(
                    ObjectType.Element,
                    new GridSelectionFilter(),
                    "Chọn trục tham chiếu thứ 2 (phương Y)");

                Grid? grid1 = doc.GetElement(ref1) as Grid;
                Grid? grid2 = doc.GetElement(ref2) as Grid;

                AxisRef? axisX = AxisRef.FromGrid(grid1!);
                AxisRef? axisY = AxisRef.FromGrid(grid2!);

                if (axisX == null || axisY == null)
                {
                    TaskDialog.Show(
                        "ALADIN",
                        "Trục tham chiếu phải là trục thẳng (không hỗ trợ trục cong).");
                    return Result.Cancelled;
                }

                if (grid1!.Id == grid2!.Id)
                {
                    TaskDialog.Show(
                        "ALADIN",
                        "Hãy chọn 2 trục khác nhau (một theo phương X, một theo phương Y).");
                    return Result.Cancelled;
                }

                AxisAlignmentHandler handler = new AxisAlignmentHandler
                {
                    AxisX = axisX,
                    AxisY = axisY
                };
                ExternalEvent extEvent = ExternalEvent.Create(handler);

                AxisAlignmentWindow window =
                    new AxisAlignmentWindow(extEvent, handler, axisX, axisY);
                handler.Window = window;

                // Neo cửa sổ vào Revit để nổi trên cửa sổ chính và đóng cùng Revit.
                new WindowInteropHelper(window)
                {
                    Owner = commandData.Application.MainWindowHandle
                };

                // Idling để đồng bộ 2 chiều lựa chọn ⇄ cột Fix; huỷ khi đóng cửa sổ.
                UIApplication uiApp = commandData.Application;
           
                uiApp.Idling += handler.OnIdling;
                window.Closed += (s, e) =>
                {
                    uiApp.Idling -= handler.OnIdling;
                    handler.Window = null;
                };

                window.Show(); // modeless — không chặn Revit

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

    public class GridSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
        {
            return elem is Grid;
        }

        public bool AllowReference(Reference reference, XYZ position)
        {
            return false;
        }
    }
}
