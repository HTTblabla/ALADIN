using Autodesk.Revit.DB;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    internal class WallSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element element)
        {
            return element is Wall;
        }

        public bool AllowReference(Reference reference, XYZ position)
        {
            return false;
        }
    }
}
