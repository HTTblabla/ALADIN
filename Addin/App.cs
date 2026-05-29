using ALADIN;
using Autodesk.Revit.UI;
using StirrupDim;
using System.Reflection;

namespace ALADIN
{
    public class App : IExternalApplication
    {
        private const string TabName = "ALADIN";
        private const string PanelName = "Tools";

        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                application.CreateRibbonTab(TabName);
            }
            catch
            {
                // The tab already exists in this Revit session.
            }

            RibbonPanel panel = GetOrCreatePanel(application);
            string assemblyPath = Assembly.GetExecutingAssembly().Location;
            AddPushButton(
                panel,
                assemblyPath,
                "ALADIN.CenterWallLine",
                "Wall Centerline",
                typeof(CenterWallLineCommand).FullName,
                "Select walls and draw detail lines on the wall centerline in the active view.");

            AddPushButton(
                panel,
                assemblyPath,
                "ALADIN.CountRebarRow",
                "Count Rebar Row",
                typeof(CountRebarRowCommand).FullName,
                "Count similar rebars in the same horizontal row and write the result into the instance parameter 'count'.");
            AddPushButton(
                panel,
                assemblyPath,
                "ALADIN.CheckWallDimension",
                "Check Wall Dimension",
                typeof(CheckBadDimensions).FullName,
                "Check Wall Dimension Reference");
            AddPushButton(
             panel,
             assemblyPath,
             "ALADIN.DimStirrup",
             "Dim Stirrup",
             typeof(StirrupDimCommand).FullName,
             "Dim Stirrup in View.");
            AddPushButton(
          panel,
          assemblyPath,
          "ALADIN.EditSlopeFloor",
          "EditSlopeFloor",
          typeof(SyncFloorSlopeCommand).FullName,
          "EditSlopeFloor.");
            //AddPushButton(
            //    panel,
            //    assemblyPath,
            //    "ALADIN.DragDimensionLeader",
            //    "Align Dim Leader",
            //    typeof(DragDimensionLeaderCommand).FullName,
            //    "Select dimensions, then click a target point to align the dimension leader and text presentation toward that location.");
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            return Result.Succeeded;
        }

        private static RibbonPanel GetOrCreatePanel(UIControlledApplication application)
        {
            foreach (RibbonPanel panel in application.GetRibbonPanels(TabName))
            {
                if (panel.Name == PanelName)
                {
                    return panel;
                }
            }

            return application.CreateRibbonPanel(TabName, PanelName);
        }

        private static void AddPushButton(
            RibbonPanel panel,
            string assemblyPath,
            string name,
            string text,
            string className,
            string toolTip)
        {
            PushButtonData buttonData = new PushButtonData(name, text, assemblyPath, className);
            PushButton button = (PushButton)panel.AddItem(buttonData);
            button.ToolTip = toolTip;
            button.LargeImage = RibbonIconLoader.LoadPng("icon32.png");
            button.Image = RibbonIconLoader.LoadPng("icon16.png");
        }
    }
}
