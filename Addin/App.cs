using Autodesk.Revit.UI;
using System.Collections.Generic;
using System.Linq;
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
                // Tab already exists
            }

            RibbonPanel panel = GetOrCreatePanel(application);

            string assemblyPath =
                Assembly.GetExecutingAssembly().Location;
            PulldownButton ViewMenu =
            RibbonHelper.AddPulldownButton(
                panel,
                "ViewMenu",
                "View",
                "View Tools",
                largeIcon: RibbonIcons.GroupView32,
                smallIcon: RibbonIcons.GroupView16);

            PulldownButton beamMenu =
                RibbonHelper.AddPulldownButton(
                    panel,
                    "BeamMenu",
                    "Beam",
                    "Beam Tools",
                    largeIcon: RibbonIcons.GroupBeam32,
                    smallIcon: RibbonIcons.GroupBeam16);

            PulldownButton rebarMenu =
                RibbonHelper.AddPulldownButton(
                    panel,
                    "RebarMenu",
                    "Rebar",
                    "Rebar Tools",
                    largeIcon: RibbonIcons.GroupRebar32,
                    smallIcon: RibbonIcons.GroupRebar16);

            PulldownButton floorMenu =
                RibbonHelper.AddPulldownButton(
                    panel,
                    "FloorMenu",
                    "Floor",
                    "Floor Tools",
                    largeIcon: RibbonIcons.GroupFloor32,
                    smallIcon: RibbonIcons.GroupFloor16);

            PulldownButton groupMenu =
                RibbonHelper.AddPulldownButton(
                    panel,
                    "GroupMenu",
                    "Group",
                    "Group Tools",
                    largeIcon: RibbonIcons.GroupModel32,
                    smallIcon: RibbonIcons.GroupModel16);

            PulldownButton annotationMenu =
                RibbonHelper.AddPulldownButton(
                    panel,
                    "AnnotationMenu",
                    "Annotation",
                    "Annotation Tools",
                    largeIcon: RibbonIcons.GroupAnnotation32,
                    smallIcon: RibbonIcons.GroupAnnotation16);

            foreach (RibbonButtonInfo button in GetButtons())
            {
                switch (button.Group)
                {
                    case "Beam":
                        RibbonHelper.AddPushButton(
                            beamMenu,
                            assemblyPath,
                            button);
                        break;

                    case "Rebar":
                        RibbonHelper.AddPushButton(
                            rebarMenu,
                            assemblyPath,
                            button);
                        break;

                    case "Floor":
                        RibbonHelper.AddPushButton(
                            floorMenu,
                            assemblyPath,
                            button);
                        break;

                    case "Group":
                        RibbonHelper.AddPushButton(
                            groupMenu,
                            assemblyPath,
                            button);
                        break;
                    case "View":
                        RibbonHelper.AddPushButton(
                            ViewMenu,
                            assemblyPath,
                            button);
                        break;

                    case "Annotation":
                        RibbonHelper.AddPushButton(
                            annotationMenu,
                            assemblyPath,
                            button);
                        break;
                }
            }

            // Nút đứng riêng: Drag Tag Leader
            RibbonHelper.AddPushButton(
                panel,
                assemblyPath,
                new RibbonButtonInfo(
                    group: "Tag",
                    name: "ALADIN.DragTagLeader",
                    text: "Adjust Tag",
                    commandClass: typeof(DragTagLeaderZOnlyCommand).FullName,
                    toolTip: "Kéo leader của Tag: đổi cao độ Z / theo điểm pick / khoảng cách X cố định; "
                           + "góc 90° hoặc tùy chỉnh; pick liên tục nhiều tag.",
                    smallIcon: RibbonIcons.DragTag16,
                    largeIcon: RibbonIcons.DragTag32));

            // Nút đứng riêng: Check & AutoFix vị trí lệch trục
            RibbonHelper.AddPushButton(
                panel,
                assemblyPath,
                new RibbonButtonInfo(
                    group: "Check",
                    name: "ALADIN.CheckAxisAlignment",
                    text: "Fix Axis",
                    commandClass: typeof(CheckAxisAlignmentCommand).FullName,
                    toolTip: "Check & AutoFix vị trí cấu kiện bị lẻ so với trục:\n"
                           + "1. Pick 2 trục tham chiếu (X, Y)\n"
                           + "2. Tick loại cấu kiện + nhập số chữ số thập phân\n"
                           + "3. Quét → chọn cấu kiện lệch → AutoFix nắn về vị trí chẵn.",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32));

            return Result.Succeeded;
        }

        public Result OnShutdown(
            UIControlledApplication application)
        {
            return Result.Succeeded;
        }

        private static RibbonPanel GetOrCreatePanel(
            UIControlledApplication application)
        {
            foreach (RibbonPanel panel
                in application.GetRibbonPanels(TabName))
            {
                if (panel.Name == PanelName)
                    return panel;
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
                    group: "Rebar",
                    name: "ALADIN.CountRebarRow",
                    text: "Count Rebar Row",
                    commandClass: typeof(CountRebarRowCommand).FullName,
                    toolTip: "Count similar rebars in the same row.",
                    smallIcon: RibbonIcons.CountRebar16,
                    largeIcon: RibbonIcons.CountRebar32),

                new RibbonButtonInfo(
                    group: "Rebar",
                    name: "ALADIN.DimStirrup",
                    text: "Dim Stirrup",
                    commandClass: typeof(StirrupDimCommand).FullName,
                    toolTip: "Create dimensions for stirrups.",
                    smallIcon: RibbonIcons.DimStirrup16,
                    largeIcon: RibbonIcons.DimStirrup32),

                new RibbonButtonInfo(
                    group: "Rebar",
                    name: "ALADIN.CheckPartition",
                    text: "Check Partition",
                    commandClass: typeof(CheckRebarPartition).FullName,
                    toolTip: "Check Partition",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32),

                new RibbonButtonInfo(
                    group: "Beam",
                    name: "ALADIN.SelectIntersectingBeams",
                    text: "Select Intersecting Beams",
                    commandClass: typeof(SelectIntersectingBeams).FullName,
                    toolTip: "Select all Intersecting Beams",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32),

                new RibbonButtonInfo(
                    group: "Beam",
                    name: "ALADIN.PlaceFramingSectionDetails",
                    text: "Place Framing Detail Item",
                    commandClass: typeof(PlaceFramingSectionDetails).FullName,
                    toolTip: "Place Framing Detail Item",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32),

                new RibbonButtonInfo(
                    group: "Floor",
                    name: "ALADIN.SplitFloorByLinesCommand",
                    text: "Split Floor By Lines",
                    commandClass: typeof(SplitFloorByLinesCommand).FullName,
                    toolTip: "Slit Floor By Lines.",
                    smallIcon: RibbonIcons.CountRebar16,
                    largeIcon: RibbonIcons.CountRebar32),
                new RibbonButtonInfo(
                    group: "Floor",
                    name: "ALADIN.SetFloorSpanDirectionByShortEdge",
                    text: "Span By Short Edge",
                    commandClass: typeof(SetFloorSpanDirectionByShortEdgeCommand).FullName,
                    toolTip: "Đặt Span Direction của sàn Structural theo "
                           + "phương kích thước tổng thể ngắn hơn của biên ngoài.",
                    smallIcon: RibbonIcons.Floor16_blue,
                    largeIcon: RibbonIcons.Floor32_blue),

                new RibbonButtonInfo(
                    group: "Floor",
                    name: "ALADIN.JoinSelectedObjects",
                    text: "Join Selected Objects",
                    commandClass: typeof(JoinSelectedObjects).FullName,
                    toolTip: "Join Geometry cho các đối tượng được chọn. "
                           + "Chỉ kiểm tra các cặp có bounding box giao nhau.",
                    smallIcon: RibbonIcons.Floor16,
                    largeIcon: RibbonIcons.Floor32),

                 new RibbonButtonInfo(
                    group: "Floor",
                    name: "ALADIN.EditSlopeFloor",
                    text: "Edit Slope Floor",
                    commandClass: typeof(SyncFloorSlopeCommand).FullName,
                    toolTip: "Edit floor slope arrow.",
                    smallIcon: RibbonIcons.EditSlope16,
                    largeIcon: RibbonIcons.EditSlope32),
                   new RibbonButtonInfo(
                    group: "View",
                    name: "ALADIN.FindTemplateAppliedFilter",
                    text: "Find Template Applied Filter",
                    commandClass: typeof(FilterUsageCheckerCommand).FullName,
                    toolTip: ".....",
                    smallIcon: RibbonIcons.FindFilter16,
                    largeIcon: RibbonIcons.FindFilter32),

                new RibbonButtonInfo(
                    group: "View",
                    name: "ALADIN.WhyHidden",
                    text: "Why Hidden",
                    commandClass: typeof(WhyHiddenCommand).FullName,
                    toolTip: "Chọn đối tượng, chuyển sang view cần kiểm tra rồi chạy lệnh: "
                           + "báo nguyên nhân đối tượng bị ẩn trong view hiện hành (chỉ đọc).",
                    smallIcon: RibbonIcons.FindFilter16,
                    largeIcon: RibbonIcons.FindFilter32),
                new RibbonButtonInfo(
                    group: "Floor",
                    name: "ALADIN.MergeFloorsCommand",
                    text: "Merge Floors Remaining ID",
                    commandClass: typeof(MergeFloorsCommand).FullName,
                    toolTip: "1.Pick Orgirin Floor (Remaining ID)\n" +
                    "2. Pick Intersecting Floor",
                    smallIcon: RibbonIcons.Floor16_blue,
                    largeIcon: RibbonIcons.Floor32_blue),

                new RibbonButtonInfo(
                    group: "Group",
                    name: "ALADIN.SelectGroupOfElement",
                    text: "Select Group",
                    commandClass: typeof(SelectElementGroup).FullName,
                    toolTip: "Select all elements in the same group.",
                    smallIcon: RibbonIcons.SelectGroup16,
                    largeIcon: RibbonIcons.SelectGroup32),

                new RibbonButtonInfo(
                    group: "Annotation",
                    name: "ALADIN.FreezeLinkedTags",
                    text: "Freeze Linked Tags",
                    commandClass: typeof(
                        FreezeLinkedTagsCommand).FullName,
                    toolTip: "Tạo TextNote từ Tag và lưu vị trí, cao độ, "
                           + "Family/Type của phần tử trong Link hoặc Bound Group.",
                    smallIcon: RibbonIcons.GroupAnnotation16,
                    largeIcon: RibbonIcons.GroupAnnotation32),

                new RibbonButtonInfo(
                    group: "Annotation",
                    name: "ALADIN.CheckLinkedTagChanges",
                    text: "Check Linked Tags",
                    commandClass: typeof(
                        CheckLinkedTagChangesCommand).FullName,
                    toolTip: "Sau khi reload hoặc Bind bản mới, kiểm tra "
                           + "Type, vị trí và cao độ. Text sai lệch sẽ đỏ.",
                    smallIcon: RibbonIcons.GroupAnnotation16,
                    largeIcon: RibbonIcons.GroupAnnotation32)
            };
        }
    }
}
