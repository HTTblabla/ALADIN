using Autodesk.Revit.UI;

namespace ALADIN
{
    public static class RibbonHelper
    {
        public static PulldownButton AddPulldownButton(
    RibbonPanel panel,
    string name,
    string text,
    string tooltip,
    string largeIcon,
    string smallIcon = null)
        {
            PulldownButtonData data = new PulldownButtonData(name, text);

            PulldownButton button = panel.AddItem(data) as PulldownButton;

            button.ToolTip = tooltip;
            button.LargeImage = RibbonIconLoader.LoadPng(largeIcon);

            if (smallIcon != null)
                button.Image = RibbonIconLoader.LoadPng(smallIcon);

            return button;
        }

        public static void AddPushButton(
            RibbonPanel panel,
            string assemblyPath,
            RibbonButtonInfo info)
        {
            PushButtonData data =
                new PushButtonData(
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

        public static void AddPushButton(
            PulldownButton menu,
            string assemblyPath,
            RibbonButtonInfo info)
        {
            PushButtonData data =
                new PushButtonData(
                    info.Name,
                    info.Text,
                    assemblyPath,
                    info.CommandClass);

            PushButton button =
                menu.AddPushButton(data);

            button.ToolTip = info.ToolTip;

            button.Image =
                RibbonIconLoader.LoadPng(info.SmallIcon);

            button.LargeImage =
                RibbonIconLoader.LoadPng(info.LargeIcon);
        }
    }
}