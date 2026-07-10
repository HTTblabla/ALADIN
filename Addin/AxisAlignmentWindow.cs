using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
// Giải quyết trùng tên giữa WPF và Revit API (ưu tiên type WPF trong file này).
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;

namespace ALADIN
{
    /// <summary>
    /// Cửa sổ MODELESS: tick loại cấu kiện, nhập độ chính xác + bội số, quét & AutoFix
    /// vị trí cấu kiện lệch so với 2 trục tham chiếu. Quét/Fix đi qua ExternalEvent;
    /// cột Fix đồng bộ 2 chiều với lựa chọn trên model qua sự kiện Idling.
    /// </summary>
    public class AxisAlignmentWindow : Window
    {
        private readonly ExternalEvent _event;
        private readonly AxisAlignmentHandler _handler;
        private readonly AxisRef _axisX;
        private readonly AxisRef _axisY;

        private CheckBox _cbBeam = null!;
        private CheckBox _cbWall = null!;
        private CheckBox _cbColumn = null!;
        private TextBox _txtDecimals = null!;
        private TextBox _txtStep = null!;
        private DataGrid _grid = null!;
        private TextBlock _status = null!;

        private bool _suppressSync;

        // Baseline để phát hiện phía nào (model / bảng) vừa thay đổi.
        private HashSet<ElementId> _lastModelSel = new HashSet<ElementId>();
        private HashSet<ElementId> _lastTickSet = new HashSet<ElementId>();

        private readonly ObservableCollection<AlignmentRow> _rows = new ObservableCollection<AlignmentRow>();

        public AxisAlignmentWindow(
            ExternalEvent extEvent,
            AxisAlignmentHandler handler,
            AxisRef axisX,
            AxisRef axisY)
        {
            _event = extEvent;
            _handler = handler;
            _axisX = axisX;
            _axisY = axisY;

            Title = "Check & AutoFix vị trí theo trục";
            Width = 760;
            Height = 540;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            BuildUi();
        }

        private void BuildUi()
        {
            var root = new Grid { Margin = new Thickness(12) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // tuỳ chọn
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // ghi chú
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // bảng
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // nút
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // status

            // ---- Hàng tuỳ chọn ----
            var options = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };

            options.Children.Add(new TextBlock
            {
                Text = $"Trục X: {_axisX.Name}  |  Trục Y: {_axisY.Name}",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 20, 0),
                FontWeight = FontWeights.Bold
            });

            _cbBeam = new CheckBox { Content = "Dầm", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            _cbWall = new CheckBox { Content = "Tường", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            _cbColumn = new CheckBox { Content = "Cột", IsChecked = true, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            options.Children.Add(_cbBeam);
            options.Children.Add(_cbWall);
            options.Children.Add(_cbColumn);

            options.Children.Add(new TextBlock { Text = "Số thập phân:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            _txtDecimals = new TextBox { Text = "1", Width = 40, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            options.Children.Add(_txtDecimals);

            options.Children.Add(new TextBlock { Text = "Bội số (mm):", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            _txtStep = new TextBox { Text = "0", Width = 50, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
            options.Children.Add(_txtStep);

            var btnScan = new Button { Content = "Quét", Width = 90, Height = 26 };
            btnScan.Click += (s, e) => RunScan();
            options.Children.Add(btnScan);

            Grid.SetRow(options, 0);
            root.Children.Add(options);

            // ---- Ghi chú ----
            var note = new TextBlock
            {
                Text = "• Bội số > 0 → làm tròn về bội số gần nhất (vd 10.614, bội số 0.5 → 10.5); "
                     + "Bội số = 0 → làm tròn theo số chữ số thập phân.\n"
                     + "• Cột Fix đồng bộ với lựa chọn trên model: bỏ chọn cấu kiện trong Revit sẽ tự bỏ tick (và ngược lại). AutoFix chỉ nắn dòng đang tick.",
                FontSize = 11,
                Foreground = System.Windows.Media.Brushes.Gray,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(note, 1);
            root.Children.Add(note);

            // ---- Bảng kết quả ----
            _grid = new DataGrid
            {
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                IsReadOnly = false,
                SelectionMode = DataGridSelectionMode.Extended,
                HeadersVisibility = DataGridHeadersVisibility.Column,
                ItemsSource = _rows
            };

            _grid.Columns.Add(new DataGridCheckBoxColumn
            {
                Header = "Fix",
                Binding = new System.Windows.Data.Binding(nameof(AlignmentRow.Fix)) { UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged },
                Width = 40
            });
            _grid.Columns.Add(new DataGridTextColumn { Header = "ID", Binding = new System.Windows.Data.Binding(nameof(AlignmentRow.IdText)), Width = 80, IsReadOnly = true });
            _grid.Columns.Add(new DataGridTextColumn { Header = "Loại", Binding = new System.Windows.Data.Binding(nameof(AlignmentRow.Category)), Width = 130, IsReadOnly = true });
            _grid.Columns.Add(new DataGridTextColumn { Header = "Trục", Binding = new System.Windows.Data.Binding(nameof(AlignmentRow.AxisLabel)), Width = 90, IsReadOnly = true });
            _grid.Columns.Add(new DataGridTextColumn { Header = "Chi tiết (mm)", Binding = new System.Windows.Data.Binding(nameof(AlignmentRow.Detail)), Width = new DataGridLength(1, DataGridLengthUnitType.Star), IsReadOnly = true });
            _grid.Columns.Add(new DataGridTextColumn { Header = "Lệch (mm)", Binding = new System.Windows.Data.Binding(nameof(AlignmentRow.DeltaMm)) { StringFormat = "F4" }, Width = 90, IsReadOnly = true });

            Grid.SetRow(_grid, 2);
            root.Children.Add(_grid);

            // ---- Nút ----
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };

            var btnCheckAll = new Button { Content = "Chọn tất cả", Width = 90, Height = 28, Margin = new Thickness(0, 0, 8, 0) };
            btnCheckAll.Click += (s, e) => SetAllFix(true);
            var btnUncheckAll = new Button { Content = "Bỏ chọn", Width = 80, Height = 28, Margin = new Thickness(0, 0, 8, 0) };
            btnUncheckAll.Click += (s, e) => SetAllFix(false);
            var btnFix = new Button { Content = "AutoFix", Width = 100, Height = 28, Margin = new Thickness(0, 0, 8, 0), FontWeight = FontWeights.Bold };
            btnFix.Click += (s, e) => RunFix();
            var btnClose = new Button { Content = "Đóng", Width = 70, Height = 28, IsCancel = true };
            btnClose.Click += (s, e) => Close();

            buttons.Children.Add(btnCheckAll);
            buttons.Children.Add(btnUncheckAll);
            buttons.Children.Add(btnFix);
            buttons.Children.Add(btnClose);

            Grid.SetRow(buttons, 3);
            root.Children.Add(buttons);

            // ---- Status ----
            _status = new TextBlock
            {
                Text = "Chọn loại cấu kiện và bấm Quét.",
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = System.Windows.Media.Brushes.DarkBlue
            };
            Grid.SetRow(_status, 4);
            root.Children.Add(_status);

            Content = root;
        }

        private List<BuiltInCategory> GetSelectedCategories()
        {
            var cats = new List<BuiltInCategory>();
            if (_cbBeam.IsChecked == true)
                cats.Add(BuiltInCategory.OST_StructuralFraming);
            if (_cbWall.IsChecked == true)
                cats.Add(BuiltInCategory.OST_Walls);
            if (_cbColumn.IsChecked == true)
            {
                cats.Add(BuiltInCategory.OST_StructuralColumns);
                cats.Add(BuiltInCategory.OST_Columns);
            }
            return cats;
        }

        private bool TryReadParams(out List<BuiltInCategory> cats, out int decimals, out double step)
        {
            cats = GetSelectedCategories();
            decimals = 1;
            step = 0;

            if (cats.Count == 0)
            {
                MessageBox.Show("Hãy tick ít nhất 1 loại cấu kiện.", "ALADIN", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            if (!int.TryParse(_txtDecimals.Text, out decimals) || decimals < 0 || decimals > 15)
            {
                MessageBox.Show("Số chữ số thập phân không hợp lệ (0–15).", "ALADIN", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            if (!double.TryParse(_txtStep.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out step) || step < 0)
            {
                MessageBox.Show("Bội số không hợp lệ (>= 0).", "ALADIN", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            return true;
        }

        private void RunScan()
        {
            if (!TryReadParams(out var cats, out int decimals, out double step))
                return;

            _handler.Enqueue(new AxisJob
            {
                Mode = AxisAlignmentMode.Scan,
                Categories = cats,
                Decimals = decimals,
                Step = step
            });
            _event.Raise();
            _status.Text = "Đang quét…";
        }

        private void RunFix()
        {
            var toFix = _rows.Where(r => r.Fix).ToList();
            if (toFix.Count == 0)
            {
                MessageBox.Show("Không có dòng nào được tick để Fix.", "ALADIN", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!TryReadParams(out var cats, out int decimals, out double step))
                return;

            _handler.Enqueue(new AxisJob
            {
                Mode = AxisAlignmentMode.Fix,
                Categories = cats,
                Decimals = decimals,
                Step = step,
                FixRows = toFix
            });
            _event.Raise();
            _status.Text = "Đang fix…";
        }

        private void SetAllFix(bool value)
        {
            foreach (AlignmentRow r in _rows)
                r.Fix = value;
            // Idling sẽ tự đồng bộ lựa chọn trên model theo cột Fix.
        }

        // ---- Đồng bộ 2 chiều (gọi từ Idling, chạy trên main/UI thread) ----

        public void SyncSelection(UIDocument uiDoc)
        {
            if (_suppressSync)
                return;

            var modelSel = new HashSet<ElementId>(uiDoc.Selection.GetElementIds());
            var tickSet = new HashSet<ElementId>(_rows.Where(r => r.Fix).Select(r => r.Id));

            if (!modelSel.SetEquals(_lastModelSel))
            {
                // Model vừa đổi (người dùng chọn/bỏ chọn trong Revit) → cập nhật cột Fix.
                _suppressSync = true;
                foreach (AlignmentRow r in _rows)
                    r.Fix = modelSel.Contains(r.Id);
                _suppressSync = false;

                _lastModelSel = modelSel;
                _lastTickSet = new HashSet<ElementId>(_rows.Where(r => r.Fix).Select(r => r.Id));
            }
            else if (!tickSet.SetEquals(_lastTickSet))
            {
                // Cột Fix vừa đổi (người dùng tick/bỏ tick trong bảng) → cập nhật model.
                uiDoc.Selection.SetElementIds(tickSet.ToList());
                _lastTickSet = tickSet;
                _lastModelSel = new HashSet<ElementId>(uiDoc.Selection.GetElementIds());
            }
        }

        private void ResetSyncBaseline(IEnumerable<AlignmentRow> rows)
        {
            var ids = new HashSet<ElementId>(rows.Select(r => r.Id));
            _lastModelSel = ids;
            _lastTickSet = ids;
        }

        // ---- Callback từ handler (chạy trên UI thread) ----

        public void OnScanDone(List<AlignmentRow> rows)
        {
            _suppressSync = true;
            _rows.Clear();
            foreach (AlignmentRow r in rows)
                _rows.Add(r);
            _suppressSync = false;

            // Handler đã chọn các cấu kiện lệch trên model; đặt baseline khớp để tránh đồng bộ nhầm.
            ResetSyncBaseline(rows);

            _status.Text = rows.Count == 0
                ? "Không tìm thấy cấu kiện lệch trục. 🎉"
                : $"Tìm thấy {rows.Count} cấu kiện lệch trục — đã chọn trên model.";
        }

        public void OnFixDone(int fixedCount, List<AlignmentRow> remaining)
        {
            OnScanDone(remaining);
            _status.Text = remaining.Count == 0
                ? $"Đã fix {fixedCount} cấu kiện. Không còn cấu kiện lệch. 🎉"
                : $"Đã fix {fixedCount} cấu kiện. Còn {remaining.Count} cấu kiện lệch.";
        }
    }
}
