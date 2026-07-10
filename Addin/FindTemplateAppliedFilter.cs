using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Condition = System.Windows.Automation.Condition;
using WBinding = System.Windows.Data.Binding;
using WBorder = System.Windows.Controls.Border;
using WBrushes = System.Windows.Media.Brushes;
using WColDef = System.Windows.Controls.ColumnDefinition;
using WColor = System.Windows.Media.Color;
using WDG = System.Windows.Controls.DataGrid;
// DataGridColumnHeader nằm trong Primitives
using WDGHdr = System.Windows.Controls.Primitives.DataGridColumnHeader;
using WDGHdrVis = System.Windows.Controls.DataGridHeadersVisibility;
using WDGLen = System.Windows.Controls.DataGridLength;
using WDGLines = System.Windows.Controls.DataGridGridLinesVisibility;
using WDGLUnit = System.Windows.Controls.DataGridLengthUnitType;
using WDGSel = System.Windows.Controls.DataGridSelectionMode;
using WDGText = System.Windows.Controls.DataGridTextColumn;
using WDGTmpl = System.Windows.Controls.DataGridTemplateColumn;
// Controls
using WDock = System.Windows.Controls.DockPanel;
using WDT = System.Windows.DataTemplate;
using WFEF = System.Windows.FrameworkElementFactory;
using WFFamily = System.Windows.Media.FontFamily;
// GridLength và GridUnitType nằm trong System.Windows — KHÔNG phải Controls
using WGLen = System.Windows.GridLength;
// Grid và GridSplitter nằm trong Controls nhưng cần tránh Revit.DB.Grid
using WGrid = System.Windows.Controls.Grid;
using WGSplit = System.Windows.Controls.GridSplitter;
using WGUnit = System.Windows.GridUnitType;
using WListBox = System.Windows.Controls.ListBox;
// ScrollViewer / ScrollBarVisibility — dùng để tắt scroll ngang cho ListBox (fix wrap text bên dưới)
using WSBVis = System.Windows.Controls.ScrollBarVisibility;
using WSelChg = System.Windows.Controls.SelectionChangedEventArgs;
using WSetter = System.Windows.Setter;
// WPF aliases — tránh ambiguous với Revit DB/UI namespaces
using WSolid = System.Windows.Media.SolidColorBrush;
using WStack = System.Windows.Controls.StackPanel;
using WStyle = System.Windows.Style;
using WSV = System.Windows.Controls.ScrollViewer;
using WTB = System.Windows.Controls.TextBlock;
using WTextBox = System.Windows.Controls.TextBox;
using WTxtChg = System.Windows.Controls.TextChangedEventArgs;

namespace ALADIN
{
    // ═══════════════════════════════════════════════════════════════════════
    //  FilterUsageCheckerCommand
    //  Kiểm tra filter đang được dùng ở View / ViewTemplate nào.
    //  Transaction: ReadOnly — chỉ đọc, không thay đổi document.
    // ═══════════════════════════════════════════════════════════════════════

    [Transaction(TransactionMode.ReadOnly)]
    [Regeneration(RegenerationOption.Manual)]
    public class FilterUsageCheckerCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData,
                              ref string message, ElementSet elements)
        {
            UIApplication uiApp = commandData.Application;
            Document doc = uiApp.ActiveUIDocument.Document;

            try
            {
                var allFilters = new FilteredElementCollector(doc)
                    .OfClass(typeof(ParameterFilterElement))
                    .Cast<ParameterFilterElement>()
                    .OrderBy(f => f.Name)
                    .ToList();

                if (allFilters.Count == 0)
                {
                    TaskDialog.Show("Filter Usage Checker",
                        "Không tìm thấy filter nào trong document này.");
                    return Result.Cancelled;
                }

                var allViews = new FilteredElementCollector(doc)
                    .OfClass(typeof(View))
                    .Cast<View>()
                    .Where(v => !v.IsTemplate && v.CanUseTemporaryVisibilityModes())
                    .OrderBy(v => v.Name).ToList();

                var allTemplates = new FilteredElementCollector(doc)
                    .OfClass(typeof(View))
                    .Cast<View>()
                    .Where(v => v.IsTemplate)
                    .OrderBy(v => v.Name).ToList();

                var usageMap = BuildUsageMap(allFilters, allViews, allTemplates);

                var dlg = new FilterUsageDialog(doc, uiApp, allFilters, usageMap);
                dlg.ShowDialog();

                return Result.Succeeded;
            }
            catch (Exception ex) { message = ex.Message; return Result.Failed; }
        }

        private static Dictionary<ElementId, FilterUsageInfo> BuildUsageMap(
            List<ParameterFilterElement> filters,
            List<View> views, List<View> templates)
        {
            var map = new Dictionary<ElementId, FilterUsageInfo>();
            foreach (var f in filters) map[f.Id] = new FilterUsageInfo();

            foreach (var v in views)
            {
                try
                {
                    foreach (var id in v.GetFilters())
                        if (map.ContainsKey(id)) map[id].Views.Add(v);
                }
                catch { }
            }
            foreach (var t in templates)
            {
                try
                {
                    foreach (var id in t.GetFilters())
                        if (map.ContainsKey(id)) map[id].Templates.Add(t);
                }
                catch { }
            }
            return map;
        }
    }

    // ── Data models ──────────────────────────────────────────────────────────

    public class FilterUsageInfo
    {
        public List<View> Templates { get; } = new List<View>();
        public List<View> Views { get; } = new List<View>();
    }

    public class FilterItem
    {
        public ParameterFilterElement Filter { get; set; }
        public string Name => Filter.Name;
        public int TemplateCount { get; set; }
        public int ViewCount { get; set; }
        public string UsageSummary =>
            TemplateCount == 0 && ViewCount == 0
                ? "Không dùng"
                : $"{TemplateCount} template  •  {ViewCount} view";
    }

    public class UsageRow
    {
        public string TemplateName { get; set; }
        public string ViewName { get; set; }
        public View TemplateElement { get; set; }
    }

    // ── WPF Dialog ────────────────────────────────────────────────────────────

    public class FilterUsageDialog : Window
    {
        private readonly Document _doc;
        private readonly UIApplication _uiApp;
        private readonly List<FilterItem> _allItems;
        private readonly Dictionary<ElementId, FilterUsageInfo> _usageMap;

        private WTextBox _searchBox;
        private WListBox _filterList;
        private WDG _usageGrid;
        private WTB _statusLabel;
        private List<FilterItem> _filtered;
        private View _pendingTemplate;

        // Dùng để hiện TaskDialog fallback từ background thread (auto-select
        // ViewTemplate) một cách an toàn. Xem vùng "Auto-select ViewTemplate" bên dưới.
        private readonly FallbackMessageHandler _fallbackHandler = new FallbackMessageHandler();
        private ExternalEvent _fallbackEvent;

        public FilterUsageDialog(Document doc, UIApplication uiApp,
            List<ParameterFilterElement> filters,
            Dictionary<ElementId, FilterUsageInfo> usageMap)
        {
            _doc = doc;
            _uiApp = uiApp;
            _usageMap = usageMap;
            // ExternalEvent.Create() phải gọi trong API context (main thread) — constructor
            // này được gọi từ Execute() nên vẫn đang ở main thread, an toàn.
            _fallbackEvent = ExternalEvent.Create(_fallbackHandler);

            _allItems = filters.Select(f => new FilterItem
            {
                Filter = f,
                TemplateCount = usageMap[f.Id].Templates.Count,
                ViewCount = usageMap[f.Id].Views.Count,
            }).ToList();
            _filtered = new List<FilterItem>(_allItems);

            BuildUI();
        }

        // ── Build UI ─────────────────────────────────────────────────────────

        private void BuildUI()
        {
            Title = "Filter Usage Checker — ALADIN";
            Width = 1060;
            Height = 680;
            MinWidth = 900;
            MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new WSolid(WColor.FromRgb(245, 245, 247));
            FontFamily = new WFFamily("Segoe UI");
            FontSize = 13;
            // Bo layout theo pixel thật của màn hình + snap border/gridline,
            // tránh hiện tượng viền/đường kẻ bị mờ hoặc lệch 1px khi render.
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            var root = new WDock();
            Content = root;

            // Header
            var header = new WBorder
            {
                Background = new WSolid(WColor.FromRgb(24, 59, 107)),
                Padding = new Thickness(18, 12, 18, 12),
            };
            WDock.SetDock(header, Dock.Top);
            root.Children.Add(header);
            header.Child = new WTB
            {
                Text = "🔍  Filter Usage Checker",
                Foreground = WBrushes.White,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
            };

            // Status bar
            var statusBar = new WBorder
            {
                Background = new WSolid(WColor.FromRgb(228, 228, 228)),
                BorderBrush = new WSolid(WColor.FromRgb(200, 200, 200)),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(12, 5, 12, 5),
            };
            WDock.SetDock(statusBar, Dock.Bottom);
            root.Children.Add(statusBar);

            _statusLabel = new WTB
            {
                Text = $"Tổng cộng {_allItems.Count} filter trong document.",
                Foreground = new WSolid(WColor.FromRgb(80, 80, 80)),
                FontSize = 12,
            };
            statusBar.Child = _statusLabel;

            // Main 3-col grid
            var grid = new WGrid { Margin = new Thickness(10) };
            grid.ColumnDefinitions.Add(new WColDef { Width = new WGLen(320), MinWidth = 260 });
            grid.ColumnDefinitions.Add(new WColDef { Width = new WGLen(5) });
            grid.ColumnDefinitions.Add(new WColDef { Width = new WGLen(1, WGUnit.Star), MinWidth = 380 });
            root.Children.Add(grid);

            // Left panel
            var left = new WDock();
            WGrid.SetColumn(left, 0);
            grid.Children.Add(left);
            BuildLeftPanel(left);

            // Splitter
            var gs = new WGSplit
            {
                Width = 5,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = new WSolid(WColor.FromRgb(210, 210, 210)),
            };
            WGrid.SetColumn(gs, 1);
            grid.Children.Add(gs);

            // Right panel
            var right = new WDock { Margin = new Thickness(8, 0, 0, 0) };
            WGrid.SetColumn(right, 2);
            grid.Children.Add(right);
            BuildRightPanel(right);
        }

        // ── Left panel ───────────────────────────────────────────────────────

        private void BuildLeftPanel(WDock panel)
        {
            // Title label
            var lblTitle = new WTB
            {
                Text = "Danh sách Filter",
                FontWeight = FontWeights.SemiBold,
                Foreground = new WSolid(WColor.FromRgb(40, 40, 40)),
                Margin = new Thickness(0, 0, 0, 6),
            };
            WDock.SetDock(lblTitle, Dock.Top);
            panel.Children.Add(lblTitle);

            // Search box
            var searchBorder = new WBorder
            {
                Background = WBrushes.White,
                BorderBrush = new WSolid(WColor.FromRgb(180, 180, 180)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Margin = new Thickness(0, 0, 0, 6),
                Padding = new Thickness(6, 0, 6, 0),
            };
            WDock.SetDock(searchBorder, Dock.Top);
            panel.Children.Add(searchBorder);

            var searchRow = new WDock();
            searchBorder.Child = searchRow;

            var searchIcon = new WTB
            {
                Text = "🔍",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                Foreground = new WSolid(WColor.FromRgb(130, 130, 130)),
            };
            searchRow.Children.Add(searchIcon);

            _searchBox = new WTextBox
            {
                BorderThickness = new Thickness(0),
                Background = System.Windows.Media.Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                Height = 30,
            };
            _searchBox.TextChanged += OnSearchChanged;
            searchRow.Children.Add(_searchBox);

            // ListBox
            _filterList = new WListBox
            {
                Background = WBrushes.White,
                BorderBrush = new WSolid(WColor.FromRgb(180, 180, 180)),
                BorderThickness = new Thickness(1),
            };
            // Tắt scrollbar ngang: mặc định ScrollViewer của ListBox cấp "chiều rộng
            // vô hạn" khi đo item, nên TextWrapping của tên filter (bên dưới) sẽ
            // không bao giờ xuống dòng — tên dài sẽ bị cắt/lệch khỏi khung 320px.
            WSV.SetHorizontalScrollBarVisibility(_filterList, WSBVis.Disabled);
            _filterList.SelectionChanged += OnFilterSelected;

            // Item template
            var itemDT = new WDT();
            var outer = new WFEF(typeof(WDock));
            outer.SetValue(WDock.MarginProperty, new Thickness(6, 5, 6, 5));

            var nameF = new WFEF(typeof(WTB));
            nameF.SetBinding(WTB.TextProperty, new WBinding("Name"));
            nameF.SetValue(WTB.FontWeightProperty, FontWeights.SemiBold);
            nameF.SetValue(WTB.TextWrappingProperty, TextWrapping.Wrap);
            // QUAN TRỌNG: phải set Dock=Top tường minh. DockPanel mặc định Dock=Left
            // cho phần tử không khai báo, nên nếu thiếu dòng này, tên filter sẽ nằm
            // NGANG hàng với dòng usage summary (lệch) thay vì XẾP CHỒNG lên nhau.
            nameF.SetValue(WDock.DockProperty, Dock.Top);
            outer.AppendChild(nameF);

            var subF = new WFEF(typeof(WTB));
            subF.SetBinding(WTB.TextProperty, new WBinding("UsageSummary"));
            subF.SetValue(WTB.ForegroundProperty, new WSolid(WColor.FromRgb(100, 100, 100)));
            subF.SetValue(WTB.FontSizeProperty, 11.0);
            subF.SetValue(WDock.DockProperty, Dock.Bottom);
            outer.AppendChild(subF);

            itemDT.VisualTree = outer;
            _filterList.ItemTemplate = itemDT;
            panel.Children.Add(_filterList);

            RefreshList();
        }

        // ── Right panel ──────────────────────────────────────────────────────

        private void BuildRightPanel(WDock panel)
        {
            var lblTitle = new WTB
            {
                Text = "Nơi sử dụng filter",
                FontWeight = FontWeights.SemiBold,
                Foreground = new WSolid(WColor.FromRgb(40, 40, 40)),
                Margin = new Thickness(0, 0, 0, 6),
            };
            WDock.SetDock(lblTitle, Dock.Top);
            panel.Children.Add(lblTitle);

            var hint = new WTB
            {
                Text = "💡 Click vào tên ViewTemplate (màu xanh) để mở bảng Manage View Templates.",
                FontSize = 11,
                Foreground = new WSolid(WColor.FromRgb(60, 100, 180)),
                Margin = new Thickness(0, 0, 0, 6),
            };
            WDock.SetDock(hint, Dock.Top);
            panel.Children.Add(hint);

            _usageGrid = new WDG
            {
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                CanUserReorderColumns = false,
                CanUserSortColumns = true,
                SelectionMode = WDGSel.Single,
                Background = WBrushes.White,
                RowBackground = WBrushes.White,
                AlternatingRowBackground = new WSolid(WColor.FromRgb(246, 250, 255)),
                BorderBrush = new WSolid(WColor.FromRgb(180, 180, 180)),
                BorderThickness = new Thickness(1),
                GridLinesVisibility = WDGLines.Horizontal,
                HorizontalGridLinesBrush = new WSolid(WColor.FromRgb(218, 218, 218)),
                HeadersVisibility = WDGHdrVis.Column,
            };

            _usageGrid.Columns.Add(BuildTemplateColumn());
            _usageGrid.Columns.Add(BuildViewColumn());
            _usageGrid.Loaded += (s, e) => ApplyHeaderStyle();

            panel.Children.Add(_usageGrid);
        }

        private WDGTmpl BuildTemplateColumn()
        {
            var col = new WDGTmpl
            {
                Header = "ViewTemplate",
                Width = new WDGLen(1, WDGLUnit.Star),
                SortMemberPath = "TemplateName",
            };

            var dt = new WDT();
            var fef = new WFEF(typeof(WTB));
            fef.SetBinding(WTB.TextProperty, new WBinding("TemplateName"));
            fef.SetValue(WTB.CursorProperty, Cursors.Hand);
            fef.SetValue(WTB.ForegroundProperty, new WSolid(WColor.FromRgb(24, 90, 189)));
            fef.SetValue(WTB.TextDecorationsProperty, System.Windows.TextDecorations.Underline);
            fef.SetValue(WTB.PaddingProperty, new Thickness(8, 4, 8, 4));
            fef.SetValue(WTB.VerticalAlignmentProperty, VerticalAlignment.Center);
            fef.AddHandler(WTB.MouseLeftButtonUpEvent,
                new MouseButtonEventHandler(OnTemplateClicked));
            dt.VisualTree = fef;
            col.CellTemplate = dt;
            return col;
        }

        private WDGText BuildViewColumn()
        {
            var rowStyle = new WStyle(typeof(WTB));
            rowStyle.Setters.Add(new WSetter(WTB.PaddingProperty, new Thickness(8, 4, 8, 4)));
            rowStyle.Setters.Add(new WSetter(WTB.VerticalAlignmentProperty, VerticalAlignment.Center));

            return new WDGText
            {
                Header = "View",
                Binding = new WBinding("ViewName"),
                Width = new WDGLen(1, WDGLUnit.Star),
                ElementStyle = rowStyle,
            };
        }

        private void ApplyHeaderStyle()
        {
            var s = new WStyle(typeof(WDGHdr));
            s.Setters.Add(new WSetter(WDGHdr.BackgroundProperty, new WSolid(WColor.FromRgb(24, 59, 107))));
            s.Setters.Add(new WSetter(WDGHdr.ForegroundProperty, WBrushes.White));
            s.Setters.Add(new WSetter(WDGHdr.FontWeightProperty, FontWeights.SemiBold));
            s.Setters.Add(new WSetter(WDGHdr.PaddingProperty, new Thickness(8, 6, 8, 6)));
            _usageGrid.ColumnHeaderStyle = s;
        }

        // ── Event handlers ───────────────────────────────────────────────────

        private void RefreshList()
        {
            _filterList.ItemsSource = null;
            _filterList.ItemsSource = _filtered;
        }

        private void OnSearchChanged(object sender, WTxtChg e)
        {
            string q = _searchBox.Text.Trim().ToLower();
            _filtered = string.IsNullOrEmpty(q)
                ? new List<FilterItem>(_allItems)
                : _allItems.Where(f => f.Name.ToLower().Contains(q)).ToList();
            RefreshList();
            _statusLabel.Text = $"Hiển thị {_filtered.Count}/{_allItems.Count} filter.";
        }

        private void OnFilterSelected(object sender, WSelChg e)
        {
            var sel = _filterList.SelectedItem as FilterItem;
            if (sel == null) { _usageGrid.ItemsSource = null; return; }

            var info = _usageMap[sel.Filter.Id];
            var rows = new List<UsageRow>();
            int max = Math.Max(info.Templates.Count, info.Views.Count);

            if (max == 0)
            {
                rows.Add(new UsageRow
                {
                    TemplateName = "— không dùng ở template nào —",
                    ViewName = "— không dùng ở view nào —",
                });
            }
            else
            {
                for (int i = 0; i < max; i++)
                {
                    var t = i < info.Templates.Count ? info.Templates[i] : null;
                    var v = i < info.Views.Count ? info.Views[i] : null;
                    rows.Add(new UsageRow
                    {
                        TemplateName = t?.Name ?? "",
                        ViewName = v?.Name ?? "",
                        TemplateElement = t,
                    });
                }
            }

            _usageGrid.ItemsSource = rows;
            _statusLabel.Text =
                $"Filter \"{sel.Name}\"  —  " +
                $"{info.Templates.Count} ViewTemplate  •  {info.Views.Count} View.";
        }

        private void OnTemplateClicked(object sender, MouseButtonEventArgs e)
        {
            var row = (sender as WTB)?.DataContext as UsageRow;
            if (row?.TemplateElement == null) return;

            var ok = MessageBox.Show(
                $"Mở bảng \"Manage View Templates\" để chỉnh sửa ViewTemplate:\n\"{row.TemplateElement.Name}\"?\n\n" +
                "Dialog này sẽ đóng, sau đó Revit sẽ mở bảng quản lý View Template.",
                "Mở ViewTemplate",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question);

            if (ok != MessageBoxResult.OK) return;
            _pendingTemplate = row.TemplateElement;
            Close();
        }

        // ── OnClosed: mở bảng Manage View Templates + tự động chọn đúng dòng ────

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            if (_pendingTemplate == null) return;

            try
            {
                // PostableCommand chính thức của Revit API, tương đương
                // View tab → View Templates → Manage View Templates.
                RevitCommandId cmdId = RevitCommandId.LookupPostableCommandId(
                    PostableCommand.ManageViewTemplates);

                if (cmdId != null && _uiApp.CanPostCommand(cmdId))
                {
                    // Chụp lại các cửa sổ top-level hiện có của process Revit TRƯỚC khi
                    // post lệnh, để sau đó phát hiện cửa sổ MỚI xuất hiện (chính là dialog
                    // "View Templates") mà không cần đoán tiêu đề dialog theo từng ngôn ngữ UI.
                    var existingHandles = new HashSet<IntPtr>(GetTopLevelRevitWindows());
                    string templateName = _pendingTemplate.Name;
                    string viewTypeLabel = GetViewTypeLabel(_pendingTemplate.ViewType);

                    _uiApp.PostCommand(cmdId);

                    // Giới hạn của Revit API: PostCommand() không cho tham số, nên add-in
                    // không thể "truyền" sẵn lựa chọn cho dialog gốc của Revit qua API.
                    // Thay vào đó: chờ dialog xuất hiện rồi dùng UI Automation (thao tác ở
                    // tầng Windows, ngoài Revit API) để tự click chọn đúng dòng ViewTemplate.
                    // Chạy trên thread nền để không block Revit — thread này KHÔNG được đụng
                    // vào Revit API/Document, chỉ thao tác window handle + UI Automation.
                    var thread = new Thread(() =>
                        TrySelectTemplateInDialog(existingHandles, templateName, viewTypeLabel));
                    thread.IsBackground = true;
                    thread.SetApartmentState(ApartmentState.STA); // UI Automation cần STA
                    thread.Start();
                }
                else
                {
                    TaskDialog.Show("Filter Usage Checker",
                        "Không thể tự động mở bảng Manage View Templates trên bản Revit này.\n\n" +
                        "Cách mở thủ công:\nView tab → View Templates → Manage View Templates\n" +
                        $"→ Chọn \"{_pendingTemplate.Name}\" ({GetViewTypeLabel(_pendingTemplate.ViewType)}) → tab Filters.");
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Filter Usage Checker",
                    $"Lỗi khi mở bảng Manage View Templates: {ex.Message}\n\n" +
                    "Vào View → View Templates → Manage View Templates để chỉnh sửa thủ công.");
            }
        }

        // ── Auto-select ViewTemplate trong dialog "Manage View Templates" ───────
        // Kỹ thuật: UI Automation (System.Windows.Automation) ở tầng Windows, KHÔNG
        // phải Revit API — vì Revit không cấp API để chọn sẵn item trong dialog này.
        // Có thể cần chỉnh lại nếu Revit đổi cấu trúc control của dialog ở version khác
        // (dùng công cụ như Inspect.exe trong Windows SDK để xem lại cây control thật).

        private void TrySelectTemplateInDialog(HashSet<IntPtr> existingHandles,
            string templateName, string viewTypeLabel)
        {
            const int windowTimeoutMs = 6000;
            const int pollIntervalMs = 150;

            IntPtr targetHwnd = IntPtr.Zero;
            int waited = 0;
            while (waited < windowTimeoutMs)
            {
                Thread.Sleep(pollIntervalMs);
                waited += pollIntervalMs;

                foreach (var h in GetTopLevelRevitWindows())
                {
                    if (!existingHandles.Contains(h)) { targetHwnd = h; break; }
                }
                if (targetHwnd != IntPtr.Zero) break;
            }

            if (targetHwnd == IntPtr.Zero)
            {
                ShowFallback(templateName, viewTypeLabel,
                    "Không phát hiện được cửa sổ Manage View Templates mở ra (quá thời gian chờ).");
                return;
            }

            // Chờ thêm chút để control tree của dialog dựng xong trước khi query UI Automation.
            Thread.Sleep(400);

            try
            {
                AutomationElement dialogEl = AutomationElement.FromHandle(targetHwnd);
                if (dialogEl == null)
                {
                    ShowFallback(templateName, viewTypeLabel, "Không lấy được UI Automation element của dialog.");
                    return;
                }

                AutomationElement item = FindItemByName(dialogEl, templateName);
                if (item == null)
                {
                    ShowFallback(templateName, viewTypeLabel,
                        "Không tìm thấy dòng ViewTemplate tương ứng trong danh sách (có thể Revit đổi cấu trúc dialog).");
                    return;
                }

                // Expand các node cha (nếu dialog dùng dạng tree theo nhóm loại view)
                // để item hiện ra trước khi chọn/scroll.
                ExpandAncestors(item, dialogEl);
                Thread.Sleep(150);

                if (item.TryGetCurrentPattern(ScrollItemPattern.Pattern, out object scrollObj))
                {
                    try { ((ScrollItemPattern)scrollObj).ScrollIntoView(); } catch { }
                }

                // SelectionItemPattern.Select() chỉ set trạng thái "được chọn" ở mức UI
                // Automation (highlight) — dialog chỉ thật sự chuyển sang hiển thị
                // ViewTemplate đó (cập nhật panel bên phải / tab Filters) khi nhận một
                // CLICK CHUỘT THẬT. Thay vì giả lập bằng cách di chuyển con trỏ chuột thật
                // của người dùng (không an toàn — cướp chuột đang dùng, có thể click nhầm
                // chỗ khác nếu người dùng đang thao tác), gửi thẳng message
                // WM_LBUTTONDOWN/WM_LBUTTONUP tới đúng HWND của control chứa item, với
                // toạ độ CLIENT riêng của control đó. Cách này không đụng tới con trỏ
                // chuột thật hay cửa sổ đang active của người dùng.
                var rect = item.Current.BoundingRectangle;
                IntPtr ctrlHwnd = FindNativeWindowHandle(item);

                if (!rect.IsEmpty && ctrlHwnd != IntPtr.Zero)
                {
                    var pt = new Win32.POINT
                    {
                        X = (int)(rect.X + rect.Width / 2),
                        Y = (int)(rect.Y + rect.Height / 2),
                    };
                    Win32.ScreenToClient(ctrlHwnd, ref pt);
                    SimulateLocalClick(ctrlHwnd, pt.X, pt.Y);
                }
                else if (item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj))
                {
                    // Không xác định được control/toạ độ — fallback về Select() qua
                    // Automation, dù có thể chưa kích hoạt được panel bên phải.
                    ((SelectionItemPattern)selObj).Select();
                }

                try { item.SetFocus(); } catch { }
            }
            catch (Exception ex)
            {
                ShowFallback(templateName, viewTypeLabel, $"Lỗi UI Automation: {ex.Message}");
            }
        }

        private void ShowFallback(string templateName, string viewTypeLabel, string reason)
        {
            // TaskDialog.Show là API của Revit nên bắt buộc gọi trên main thread —
            // dùng ExternalEvent để "nhờ" main thread hiển thị hộ, an toàn khi Raise()
            // từ thread bất kỳ (đây là cơ chế chính thức của Revit API cho việc này).
            _fallbackHandler.Title = "Filter Usage Checker";
            _fallbackHandler.Message =
                "Đã mở bảng Manage View Templates nhưng KHÔNG tự động chọn được ViewTemplate.\n" +
                $"({reason})\n\n" +
                $"Vui lòng tự chọn thủ công:\n\n      \"{templateName}\"\n      (loại view: {viewTypeLabel})";
            _fallbackEvent.Raise();
        }

        private static void ExpandAncestors(AutomationElement item, AutomationElement root)
        {
            try
            {
                var walker = TreeWalker.ControlViewWalker;
                var parent = walker.GetParent(item);
                while (parent != null && !Automation.Compare(parent, root))
                {
                    if (parent.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object p))
                    {
                        var ecp = (ExpandCollapsePattern)p;
                        if (ecp.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                        {
                            try { ecp.Expand(); } catch { }
                        }
                    }
                    parent = walker.GetParent(parent);
                }
            }
            catch { }
        }

        private static AutomationElement FindItemByName(AutomationElement root, string name)
        {
            // Khớp chính xác trước (nhanh, dùng property condition native của UI Automation).
            var exact = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.NameProperty, name));
            if (exact != null) return exact;

            // Fallback: một số control hiển thị thêm hậu tố (số lượng, icon-text, ...),
            // nên duyệt toàn bộ item và so khớp gần đúng (không lọc theo ControlType vì
            // dialog có thể dùng TreeItem, ListItem hoặc DataItem tuỳ version Revit).
            AutomationElementCollection all;
            try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
            catch { return null; }

            foreach (AutomationElement el in all)
            {
                string n;
                try { n = el.Current.Name; } catch { continue; }
                if (string.IsNullOrEmpty(n)) continue;
                if (n.Trim().Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    n.Trim().StartsWith(name, StringComparison.OrdinalIgnoreCase))
                    return el;
            }
            return null;
        }

        // Đi ngược lên cây UI Automation từ item để tìm ancestor gần nhất có HWND
        // riêng (control Win32 gốc như SysListView32/SysTreeView32). Với dialog kiểu
        // WPF (không có control con dạng HWND riêng), hàm này sẽ trả về HWND của
        // chính cửa sổ dialog — vẫn đúng, vì WPF xử lý mouse message trên HWND gốc đó.
        private static IntPtr FindNativeWindowHandle(AutomationElement start)
        {
            try
            {
                var walker = TreeWalker.RawViewWalker;
                var el = start;
                int guard = 0;
                while (el != null && guard++ < 25)
                {
                    int h = el.Current.NativeWindowHandle;
                    if (h != 0) return (IntPtr)h;
                    el = walker.GetParent(el);
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        // Gửi thẳng WM_LBUTTONDOWN/UP tới control chứa item, theo toạ độ CLIENT của
        // chính control đó — KHÔNG dùng SetCursorPos/mouse_event nên không đụng tới
        // con trỏ chuột thật hay cửa sổ đang active của người dùng.
        private static void SimulateLocalClick(IntPtr hwnd, int clientX, int clientY)
        {
            IntPtr lParam = (IntPtr)(((clientY & 0xFFFF) << 16) | (clientX & 0xFFFF));
            Win32.PostMessage(hwnd, Win32.WM_MOUSEMOVE, IntPtr.Zero, lParam);
            Win32.PostMessage(hwnd, Win32.WM_LBUTTONDOWN, (IntPtr)Win32.MK_LBUTTON, lParam);
            Thread.Sleep(30);
            Win32.PostMessage(hwnd, Win32.WM_LBUTTONUP, IntPtr.Zero, lParam);
        }

        // Liệt kê cửa sổ top-level của chính process Revit (bỏ qua cửa sổ ẩn/không
        // tiêu đề/quá nhỏ như tooltip, toolbar... để giảm nguy cơ nhận nhầm).
        private static List<IntPtr> GetTopLevelRevitWindows()
        {
            var result = new List<IntPtr>();
            int pid = Process.GetCurrentProcess().Id;

            Win32.EnumWindows((hWnd, _) =>
            {
                Win32.GetWindowThreadProcessId(hWnd, out uint windowPid);
                if (windowPid != (uint)pid) return true;
                if (!Win32.IsWindowVisible(hWnd)) return true;
                if (Win32.GetWindowTextLength(hWnd) == 0) return true;

                if (Win32.GetWindowRect(hWnd, out Win32.RECT r))
                {
                    int w = r.Right - r.Left, h = r.Bottom - r.Top;
                    if (w < 250 || h < 150) return true; // quá nhỏ để là dialog quản lý template
                }

                result.Add(hWnd);
                return true;
            }, IntPtr.Zero);

            return result;
        }

        // Đổi ViewType sang tên hiển thị giống UI của Revit, giúp người dùng
        // tìm nhanh đúng nhóm/loại view trong bảng Manage View Templates.
        private static string GetViewTypeLabel(ViewType vt)
        {
            switch (vt)
            {
                case ViewType.FloorPlan: return "Floor Plan";
                case ViewType.CeilingPlan: return "Reflected Ceiling Plan";
                case ViewType.Elevation: return "Elevation";
                case ViewType.Section: return "Section";
                case ViewType.ThreeD: return "3D View";
                case ViewType.DraftingView: return "Drafting View";
                case ViewType.Legend: return "Legend";
                case ViewType.EngineeringPlan: return "Structural Plan";
                case ViewType.AreaPlan: return "Area Plan";
                case ViewType.Detail: return "Detail View";
                case ViewType.Walkthrough: return "Walkthrough";
                case ViewType.Rendering: return "Rendering";
                case ViewType.Schedule: return "Schedule";
                case ViewType.DrawingSheet: return "Sheet";
                default: return vt.ToString();
            }
        }

        // ── Nested: hiển thị TaskDialog fallback từ background thread ──────────
        // TaskDialog.Show() là API của Revit nên bắt buộc phải chạy trên main thread.
        // Background thread chỉ set Message rồi gọi ExternalEvent.Raise().
        private class FallbackMessageHandler : IExternalEventHandler
        {
            public string Title = "Filter Usage Checker";
            public string Message = "";

            public void Execute(UIApplication app)
            {
                if (!string.IsNullOrEmpty(Message))
                    TaskDialog.Show(Title, Message);
            }

            public string GetName() => "ALADIN_FilterUsageChecker_FallbackMessageHandler";
        }

        // ── Nested: Win32 interop cho phần dò cửa sổ + giả lập click chuột ──────
        private static class Win32
        {
            public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

            [DllImport("user32.dll")]
            public static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);

            [DllImport("user32.dll")]
            public static extern bool IsWindowVisible(IntPtr hWnd);

            [DllImport("user32.dll")]
            public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

            [DllImport("user32.dll")]
            public static extern int GetWindowTextLength(IntPtr hWnd);

            [DllImport("user32.dll")]
            public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

            [DllImport("user32.dll")]
            public static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

            [DllImport("user32.dll")]
            public static extern IntPtr PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

            public const uint WM_MOUSEMOVE = 0x0200;
            public const uint WM_LBUTTONDOWN = 0x0201;
            public const uint WM_LBUTTONUP = 0x0202;
            public const int MK_LBUTTON = 0x0001;

            [StructLayout(LayoutKind.Sequential)]
            public struct RECT { public int Left, Top, Right, Bottom; }

            [StructLayout(LayoutKind.Sequential)]
            public struct POINT { public int X, Y; }
        }
    }
}