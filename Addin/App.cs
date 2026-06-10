using Autodesk.Revit.UI;
using System.Collections.Generic;
using System.Reflection;
using ALADIN;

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
                // Tab already exists.
            }

            RibbonPanel panel = GetOrCreatePanel(application);

            string assemblyPath =
                Assembly.GetExecutingAssembly().Location;

            foreach (RibbonButtonInfo buttonInfo in GetButtons())
            {
                RibbonHelper.AddPushButton(
                    panel,
                    assemblyPath,
                    buttonInfo);
            }

            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            return Result.Succeeded;
        }

        private static RibbonPanel GetOrCreatePanel(
            UIControlledApplication application)
        {
            foreach (RibbonPanel panel in application.GetRibbonPanels(TabName))
            {
                if (panel.Name == PanelName)
                {
                    return panel;
                }
            }

            return application.CreateRibbonPanel(
                TabName,
                PanelName);
        }

        private static List<RibbonButtonInfo> GetButtons()
        {
            return new List<RibbonButtonInfo>
            {
                new RibbonButtonInfo(
                    name: "ALADIN.CountRebarRow",
                    text: "Count Rebar Row",
                    commandClass: typeof(CountRebarRowCommand).FullName,
                    toolTip: "Count similar rebars in the same row.",
                    smallIcon: RibbonIcons.CountRebar16,
                    largeIcon: RibbonIcons.CountRebar32),

                new RibbonButtonInfo(
                    name: "ALADIN.DimStirrup",
                    text: "Dim Stirrup",
                    commandClass: typeof(StirrupDimCommand).FullName,
                    toolTip: "Create dimensions for stirrups.",
                    smallIcon: RibbonIcons.DimStirrup16,
                    largeIcon: RibbonIcons.DimStirrup32),

                new RibbonButtonInfo(
                    name: "ALADIN.EditSlopeFloor",
                    text: "Edit Slope Floor",
                    commandClass: typeof(SyncFloorSlopeCommand).FullName,
                    toolTip: "Edit floor slope arrow.",
                    smallIcon: RibbonIcons.EditSlope16,
                    largeIcon: RibbonIcons.EditSlope32),

                new RibbonButtonInfo(
                    name: "ALADIN.SelectGroupOfElement",
                    text: "Select Group",
                    commandClass: typeof(SelectElementGroup).FullName,
                    toolTip: "Select all elements in the same group.",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32),
                     new RibbonButtonInfo(
                    name: "ALADIN.SelectIntersectingBeams",
                    text: "Select Intersecting Beams",
                    commandClass: typeof(SelectIntersectingBeams).FullName,
                    toolTip: "Select all Intersecting Beams",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32),
                       new RibbonButtonInfo(
                    name: "ALADIN.CheckPartition",
                    text: "Check Partition",
                    commandClass: typeof(CheckRebarPartition).FullName,
                    toolTip: "Check Partition",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32),
                             new RibbonButtonInfo(
                    name: "ALADIN.CheckPartition",
                    text: "Check Partition",
                    commandClass: typeof(CheckRebarPartition).FullName,
                    toolTip: "Check Partition",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32),
                             new RibbonButtonInfo(
                    name: "ALADIN.CutRebar",
                    text: "CutRebar",
                    commandClass: typeof(RebarCutterCommand).FullName,
                    toolTip: "CutRebar",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32)

            };
        }
    }
}