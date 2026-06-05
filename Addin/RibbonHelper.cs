using Autodesk.Revit.UI;

namespace ALADIN
{
    public static class RibbonHelper
    {
        public static void AddPushButton(
            RibbonPanel panel,
            string assemblyPath,
            RibbonButtonInfo info)
        {
            PushButtonData data = new PushButtonData(
                info.Name,
                info.Text,
                assemblyPath,
                info.CommandClass);

            PushButton button =
                (PushButton)panel.AddItem(data);

            button.ToolTip = info.ToolTip;

            button.Image =
                RibbonIconLoader.LoadPng(info.SmallIcon);

            button.LargeImage =
                RibbonIconLoader.LoadPng(info.LargeIcon);
        }
    }
}