using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace ALADIN
{
    public class RebarCutDialog : Window
    {
        private const double MmToFeet = 1.0 / 304.8;

        public RebarCutInput Result { get; private set; }

        private TextBox _txtMaxLen;
        private TextBox _txtLap;
        private RadioButton _rbTop;
        private RadioButton _rbBottom;
        private TextBox _txtSpans;

        // Giá trị tự động đọc từ rebar — chỉ dùng nội bộ, không hiển thị
        private readonly double _autoTotalLenFeet;
        private readonly double _autoHookLenFeet;

        public RebarCutDialog(double autoTotalLenFeet, double autoHookLenFeet)
        {
            _autoTotalLenFeet = autoTotalLenFeet;
            _autoHookLenFeet = autoHookLenFeet;

            Title = "Thông số cắt thép";
            Width = 420;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            var grid = new Grid { Margin = new Thickness(16) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int row = 0;

            void AddRow(string label, UIElement control)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var lbl = new TextBlock
                {
                    Text = label,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 10)
                };
                Grid.SetRow(lbl, row); Grid.SetColumn(lbl, 0);
                Grid.SetRow(control, row); Grid.SetColumn(control, 1);
                grid.Children.Add(lbl);
                grid.Children.Add(control);
                row++;
            }

            // Loại thép
            var posPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
            _rbTop = new RadioButton { Content = "Thép trên", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
            _rbBottom = new RadioButton { Content = "Thép dưới" };
            posPanel.Children.Add(_rbTop);
            posPanel.Children.Add(_rbBottom);
            AddRow("Loại thép:", posPanel);

            // Chiều dài tối đa
            _txtMaxLen = new TextBox { Text = "14000" };
            AddRow("Chiều dài tối đa (mm):", _txtMaxLen);

            // Lap length
            _txtLap = new TextBox { Text = "600" };
            AddRow("Chiều dài nối chồng (mm):", _txtLap);

            // Nhịp
            var spansPanel = new StackPanel();
            _txtSpans = new TextBox
            {
                Text = "",
                ToolTip = "Nhập chiều dài các nhịp cách nhau bằng dấu phẩy (mm). Để trống để click trên model."
            };
            var spansNote = new TextBlock
            {
                Text = "Cách nhau bằng dấu phẩy (mm).\nĐể trống → click điểm trên model.",
                FontSize = 10,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 2, 0, 0)
            };
            spansPanel.Children.Add(_txtSpans);
            spansPanel.Children.Add(spansNote);
            AddRow("Chiều dài nhịp (mm):", spansPanel);

            // Info label — hiển thị giá trị tự động đọc được
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            double totalMm = autoTotalLenFeet * 304.8;
            double hookMm = autoHookLenFeet * 304.8;
            var infoLabel = new TextBlock
            {
                Text = $"Tự động đọc từ rebar:  Tổng dài = {totalMm:F0} mm  |  Hook = {hookMm:F0} mm",
                FontSize = 10,
                Foreground = System.Windows.Media.Brushes.DarkBlue,
                Margin = new Thickness(0, 4, 0, 8)
            };
            Grid.SetRow(infoLabel, row);
            Grid.SetColumnSpan(infoLabel, 2);
            grid.Children.Add(infoLabel);
            row++;

            // Buttons
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var btnPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 8, 0, 0)
            };
            var btnOk = new Button { Content = "OK", Width = 80, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
            var btnCancel = new Button { Content = "Hủy", Width = 80, IsCancel = true };
            btnOk.Click += BtnOk_Click;
            btnCancel.Click += (s, e) => { DialogResult = false; Close(); };
            btnPanel.Children.Add(btnOk);
            btnPanel.Children.Add(btnCancel);
            Grid.SetRow(btnPanel, row);
            Grid.SetColumnSpan(btnPanel, 2);
            grid.Children.Add(btnPanel);

            Content = grid;
        }

        private void BtnOk_Click(object sender, RoutedEventArgs e)
        {
            if (!TryParseInputs(out RebarCutInput input, out string error))
            {
                MessageBox.Show(error, "Lỗi nhập liệu", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            Result = input;
            DialogResult = true;
            Close();
        }

        private bool TryParseInputs(out RebarCutInput input, out string error)
        {
            input = null; error = null;

            if (!double.TryParse(_txtMaxLen.Text, out double maxLenMm) || maxLenMm <= 0)
            { error = "Chiều dài tối đa không hợp lệ."; return false; }

            if (!double.TryParse(_txtLap.Text, out double lapMm) || lapMm <= 0)
            { error = "Chiều dài nối chồng không hợp lệ."; return false; }

            var spans = new List<double>();
            if (!string.IsNullOrWhiteSpace(_txtSpans.Text))
            {
                foreach (string s in _txtSpans.Text.Split(','))
                {
                    if (!double.TryParse(s.Trim(), out double spanMm) || spanMm <= 0)
                    { error = $"Nhịp '{s.Trim()}' không hợp lệ."; return false; }
                    spans.Add(spanMm * MmToFeet);
                }
            }

            input = new RebarCutInput
            {
                MaxBarLength = maxLenMm * MmToFeet,
                HookLength = _autoHookLenFeet,          // lấy thẳng từ rebar
                LapLength = lapMm * MmToFeet,
                TotalLength = _autoTotalLenFeet,          // lấy thẳng từ rebar
                Position = _rbTop.IsChecked == true ? RebarPosition.Top : RebarPosition.Bottom,
                SpanLengths = spans
            };

            return true;
        }
    }
}