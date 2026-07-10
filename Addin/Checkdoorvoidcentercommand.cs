using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using WinForms = System.Windows.Forms;

namespace ALADIN
{
    /// <summary>
    /// Model dữ liệu cho 1 cặp (Void Generic Model + Cửa) bị lệch tâm.
    /// Tách riêng khỏi Form để có thể tái sử dụng / test độc lập với UI.
    /// </summary>
    public class DoorVoidCheckResult
    {
        public FamilyInstance VoidInstance { get; set; }
        public FamilyInstance DoorInstance { get; set; }

        /// <summary>
        /// Độ lệch tâm theo phương SONG SONG với cửa (mm), có dấu để biết lệch về hướng nào.
        /// Dấu +/- tùy theo chiều HandOrientation của cửa, không mang ý nghĩa trái/phải cố định.
        /// </summary>
        public double OffsetMm { get; set; }
    }

    /// <summary>
    /// Bọc HWND của Revit main window thành IWin32Window để dùng làm "owner" thật sự cho form modeless.
    /// BẮT BUỘC phải gán owner này khi Show() form — nếu không, mỗi lần người dùng click chọn đối
    /// tượng trong Revit (khiến Revit main window được activate lại), Windows sẽ xử lý sai Z-order/focus
    /// của 1 form "mồ côi" (không owner), gây hiện tượng form tự thu nhỏ / lọt ra sau cửa sổ Revit.
    /// </summary>
    public class RevitWindowHandle : WinForms.IWin32Window
    {
        public IntPtr Handle { get; }
        public RevitWindowHandle(IntPtr handle) { Handle = handle; }
    }

    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class CheckDoorVoidCenterCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiApp = commandData.Application;
            UIDocument uiDoc = uiApp.ActiveUIDocument;
            Document doc = uiDoc.Document;
            View activeView = doc.ActiveView;

            // ---------- B1: liệt kê các FamilySymbol Generic Model đang có trong dự án ----------
            List<FamilySymbol> genericModelSymbols = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_GenericModel)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .OrderBy(fs => fs.Family.Name)
                .ThenBy(fs => fs.Name)
                .ToList();

            if (genericModelSymbols.Count == 0)
            {
                TaskDialog.Show("Thông báo", "Dự án không có Family Generic Model nào để chọn.");
                return Result.Cancelled;
            }

            // ---------- B2: cho người dùng chọn family/type generic model dùng làm "void cắt lỗ mở cửa" ----------
            HashSet<ElementId> selectedSymbolIds;
            using (var picker = new GenericModelTypePickerForm(genericModelSymbols))
            {
                if (picker.ShowDialog() != WinForms.DialogResult.OK || picker.SelectedSymbolIds.Count == 0)
                    return Result.Cancelled;
                selectedSymbolIds = picker.SelectedSymbolIds;
            }

            // ---------- B3: kiểm tra sơ bộ có instance/cửa nào trong view hiện tại không ----------
            bool hasVoidInstance = new FilteredElementCollector(doc, activeView.Id)
                .OfCategory(BuiltInCategory.OST_GenericModel)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Any(fi => selectedSymbolIds.Contains(fi.GetTypeId()));

            if (!hasVoidInstance)
            {
                TaskDialog.Show("Thông báo",
                    "Không tìm thấy family instance nào thuộc type đã chọn trong view hiện tại.");
                return Result.Cancelled;
            }

            bool hasDoor = new FilteredElementCollector(doc, activeView.Id)
                .OfCategory(BuiltInCategory.OST_Doors)
                .OfClass(typeof(FamilyInstance))
                .GetElementCount() > 0;

            if (!hasDoor)
            {
                TaskDialog.Show("Thông báo", "View hiện tại không có Cửa nào để đối chiếu.");
                return Result.Cancelled;
            }

            // ---------- B4: tính toán lệch tâm bằng logic dùng chung (DoorVoidChecker) ----------
            int skippedNoDoor;
            List<DoorVoidCheckResult> results = DoorVoidChecker.ComputeResults(
                doc, activeView, selectedSymbolIds, out skippedNoDoor);

            if (results.Count == 0)
            {
                string ok = "✅ Tất cả family Generic Model đã kiểm tra đều nằm đúng tâm cửa (theo phương song song).";
                if (skippedNoDoor > 0)
                    ok += $"\n\n⚠ {skippedNoDoor} family không tìm thấy cửa tương ứng gần đó (đã bỏ qua, không tính là lỗi).";
                TaskDialog.Show("Kết quả", ok);
                return Result.Succeeded;
            }

            // ---------- B5: hiển thị bảng kết quả (modeless), đồng bộ 2 chiều với selection trong Revit ----------
            // Truyền thêm selectedSymbolIds + Id của view hiện tại để form có thể tự quét lại
            // (nút "Cập nhật") sau khi người dùng đã chỉnh sửa vị trí void/cửa trong Revit.
            var resultForm = new DoorVoidCenterResultForm(uiApp, results, selectedSymbolIds, activeView.Id);

            // QUAN TRỌNG: gán owner = Revit main window, tránh form bị Windows tự thu nhỏ/mất focus
            // mỗi khi người dùng click chọn đối tượng trong Revit view.
            resultForm.Show(new RevitWindowHandle(uiApp.MainWindowHandle));

            return Result.Succeeded;
        }
    }
}