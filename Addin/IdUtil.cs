using Autodesk.Revit.DB;

namespace ALADIN
{
    /// <summary>
    /// Lấy giá trị số của ElementId cho mọi phiên bản Revit.
    /// Revit 2022-2023 chỉ có IntegerValue (int); 2024+ dùng Value (long), IntegerValue bị obsolete/bỏ.
    /// Dùng hàm này thay vì gọi trực tiếp .IntegerValue để một mã nguồn build được 2022 → 2025+.
    /// </summary>
    internal static class IdUtil
    {
        /// <summary>Giá trị số của ElementId; trả 0 nếu id null.</summary>
        public static long Val(ElementId id)
        {
            if (id == null) return 0;
#if REVIT2022 || REVIT2023
            return id.IntegerValue;
#else
            return id.Value;
#endif
        }
    }
}
