using System.Collections.Generic;
using Autodesk.Revit.DB;
using WinForms = System.Windows.Forms;

namespace ALADIN
{
    /// <summary>
    /// Form modal đơn giản: liệt kê các FamilySymbol thuộc category Generic Model trong dự án,
    /// cho người dùng tick chọn 1 hoặc nhiều type để dùng làm "void cắt lỗ mở cửa" khi kiểm tra.
    ///
    /// LƯU Ý: dùng alias "WinForms" (= System.Windows.Forms) thay vì "using System.Windows.Forms;"
    /// trực tiếp, vì Autodesk.Revit.DB CŨNG có sẵn class tên "Form" và "Panel" (Family API / Curtain Panel),
    /// nếu import cả 2 namespace theo kiểu wildcard sẽ bị lỗi CS0104 "ambiguous reference".
    /// </summary>
    public class GenericModelTypePickerForm : WinForms.Form
    {
        private readonly List<FamilySymbol> _symbols;
        private WinForms.CheckedListBox _checkList;
        private WinForms.Button _btnOk;
        private WinForms.Button _btnCancel;
        private WinForms.Button _btnCheckAll;
        private WinForms.Button _btnUncheckAll;

        public HashSet<ElementId> SelectedSymbolIds { get; private set; } = new HashSet<ElementId>();

        public GenericModelTypePickerForm(List<FamilySymbol> symbols)
        {
            _symbols = symbols;
            BuildUi();
        }

        private void BuildUi()
        {
            this.Text = "Chọn Family Generic Model (void cắt lỗ mở cửa)";
            this.Width = 460;
            this.Height = 500;
            this.StartPosition = WinForms.FormStartPosition.CenterScreen;
            this.MinimizeBox = false;
            this.MaximizeBox = false;
            this.FormBorderStyle = WinForms.FormBorderStyle.FixedDialog;

            var lbl = new WinForms.Label
            {
                Text = "Tick chọn (các) type Generic Model dùng làm void cắt lỗ mở cửa:",
                Left = 12,
                Top = 10,
                Width = 420,
                Height = 20
            };

            _checkList = new WinForms.CheckedListBox
            {
                Left = 12,
                Top = 35,
                Width = 420,
                Height = 370,
                CheckOnClick = true
            };
            foreach (FamilySymbol fs in _symbols)
                _checkList.Items.Add($"{fs.Family.Name} : {fs.Name}");

            _btnCheckAll = new WinForms.Button { Text = "Chọn tất cả", Left = 12, Top = 415, Width = 100 };
            _btnCheckAll.Click += (s, e) => SetAllChecked(true);

            _btnUncheckAll = new WinForms.Button { Text = "Bỏ chọn tất cả", Left = 120, Top = 415, Width = 110 };
            _btnUncheckAll.Click += (s, e) => SetAllChecked(false);

            _btnOk = new WinForms.Button
            {
                Text = "Đồng ý",
                Left = 250,
                Top = 415,
                Width = 85,
                DialogResult = WinForms.DialogResult.OK
            };
            _btnOk.Click += BtnOk_Click;

            _btnCancel = new WinForms.Button
            {
                Text = "Hủy",
                Left = 342,
                Top = 415,
                Width = 90,
                DialogResult = WinForms.DialogResult.Cancel
            };

            this.Controls.Add(lbl);
            this.Controls.Add(_checkList);
            this.Controls.Add(_btnCheckAll);
            this.Controls.Add(_btnUncheckAll);
            this.Controls.Add(_btnOk);
            this.Controls.Add(_btnCancel);

            this.AcceptButton = _btnOk;
            this.CancelButton = _btnCancel;
        }

        private void SetAllChecked(bool value)
        {
            for (int i = 0; i < _checkList.Items.Count; i++)
                _checkList.SetItemChecked(i, value);
        }

        private void BtnOk_Click(object sender, System.EventArgs e)
        {
            SelectedSymbolIds.Clear();
            for (int i = 0; i < _checkList.Items.Count; i++)
            {
                if (_checkList.GetItemChecked(i))
                    SelectedSymbolIds.Add(_symbols[i].Id);
            }

            if (SelectedSymbolIds.Count == 0)
            {
                WinForms.MessageBox.Show("Vui lòng chọn ít nhất 1 type.", "Thiếu lựa chọn",
                    WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
                this.DialogResult = WinForms.DialogResult.None; // giữ form mở lại
            }
        }
    }
}