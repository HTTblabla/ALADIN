using Autodesk.Revit.DB;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    /// <summary>Chỉ cho phép chọn IndependentTag (dùng bởi Adjust Tag).</summary>
    public class IndependentTagSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is IndependentTag;
        public bool AllowReference(Reference r, XYZ p) => false;
    }
}
