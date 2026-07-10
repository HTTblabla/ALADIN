using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using WinForms = System.Windows.Forms;

namespace ALADIN
{
    /// <summary>
    /// External event handler dùng để set selection trong Revit từ Form modeless.
    /// Bắt buộc phải đi qua ExternalEvent vì Form chạy ngoài ngữ cảnh lệnh gốc (IExternalCommand),
    /// không được gọi trực tiếp API có thể đụng tới document/UI state của Revit.
    /// </summary>
    public class SetSelectionEventHandler : IExternalEventHandler
    {
        public ICollection<ElementId> IdsToSelect { get; set; } = new List<ElementId>();

        public void Execute(UIApplication app)
        {
            try
            {
                app.ActiveUIDocument.Selection.SetElementIds(IdsToSelect);
            }
            catch
            {
                // best-effort — bỏ qua nếu element đã bị xóa hoặc không còn hợp lệ
            }
        }

        public string GetName() => "ALADIN_SetSelectionEventHandler";
    }

    /// <summary>
    /// External event handler cho nút "Cập nhật": quét lại toàn bộ void/cửa trong view (dùng
    /// DoorVoidChecker.ComputeResults) và trả kết quả mới về cho Form thông qua OnCompleted.
    /// Bắt buộc đi qua ExternalEvent vì đây là thao tác đọc Document, không được gọi trực tiếp
    /// từ click handler của Form (form chạy ngoài ngữ cảnh lệnh gốc).
    /// </summary>
    public class UpdateResultsEventHandler : IExternalEventHandler
    {
        public HashSet<ElementId> SelectedSymbolIds { get; set; }
        public ElementId ViewId { get; set; }

        public List<DoorVoidCheckResult> LatestResults { get; private set; } = new List<DoorVoidCheckResult>();
        public int LatestSkippedNoDoor { get; private set; }

        /// <summary>Được gọi sau khi Execute chạy xong (vẫn trên cùng thread UI của Revit).</summary>
        public Action OnCompleted { get; set; }

        public void Execute(UIApplication app)
        {
            try
            {
                Document doc = app.ActiveUIDocument.Document;
                View view = doc.GetElement(ViewId) as View;
                if (view == null || SelectedSymbolIds == null)
                {
                    LatestResults = new List<DoorVoidCheckResult>();
                    LatestSkippedNoDoor = 0;
                    return;
                }

                int skipped;
                LatestResults = DoorVoidChecker.ComputeResults(doc, view, SelectedSymbolIds, out skipped);
                LatestSkippedNoDoor = skipped;
            }
            catch
            {
                LatestResults = new List<DoorVoidCheckResult>();
                LatestSkippedNoDoor = 0;
            }
            finally
            {
                OnCompleted?.Invoke();
            }
        }

        public string GetName() => "ALADIN_UpdateResultsEventHandler";
    }

    /// <summary>
    /// Dòng dữ liệu hiển thị trong bảng — implement INotifyPropertyChanged để khi code set
    /// IsChecked (đồng bộ từ Revit selection) thì DataGridView tự cập nhật checkbox trên UI.
    /// </summary>
    public class DoorVoidRowViewModel : INotifyPropertyChanged
    {
        public ElementId VoidId { get; }
        public ElementId DoorId { get; }
        public double OffsetMm { get; }

        public string VoidIdDisplay => VoidId.IntegerValue.ToString();
        public string DoorIdDisplay => DoorId.IntegerValue.ToString();
        public string OffsetDisplay => OffsetMm.ToString("0.0");

        private bool _isChecked;
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public DoorVoidRowViewModel(DoorVoidCheckResult src)
        {
            VoidId = src.VoidInstance.Id;
            DoorId = src.DoorInstance.Id;
            OffsetMm = src.OffsetMm;
        }
    }

    /// <summary>
    /// Bảng kết quả các cặp (Void - Cửa) bị lệch tâm. Form MODELESS (Show, không ShowDialog)
    /// để người dùng vẫn thao tác được trong Revit song song.
    ///
    /// Đồng bộ 2 chiều với selection Revit:
    /// - Tick trong bảng      -> chọn (Void + Cửa) tương ứng trong Revit (qua ExternalEvent).
    /// - Bỏ chọn trong Revit  -> tự bỏ tick dòng tương ứng trong bảng.
    ///
    /// Nút "Cập nhật": sau khi người dùng đã chỉnh sửa vị trí void/cửa trong Revit, bấm nút này
    /// để quét lại toàn bộ view hiện tại (qua ExternalEvent) và làm mới bảng với kết quả mới nhất —
    /// những cặp đã sửa đúng tâm sẽ tự biến mất khỏi bảng, những cặp còn lệch/mới phát sinh sẽ được
    /// cập nhật lại.
    ///
    /// LƯU Ý: Revit API KHÔNG có event "SelectionChanged" dựng sẵn trên UIApplication/UIDocument.
    /// Cách chuẩn để phát hiện selection vừa đổi từ 1 form modeless là polling qua event Idling
    /// (chỉ fire khi Revit đang rảnh, không tốn tài nguyên đáng kể) — so sánh với snapshot selection
    /// lần trước, có khác thì mới cập nhật lại bảng.
    ///
    /// Dùng 2 cờ _isSyncingFromRevit / _isSyncingFromGrid để tránh vòng lặp vô hạn giữa 2 chiều.
    /// </summary>
    public class DoorVoidCenterResultForm : WinForms.Form
    {
        private readonly UIApplication _uiApp;
        private readonly HashSet<ElementId> _selectedSymbolIds;
        private readonly ElementId _viewId;

        private readonly BindingList<DoorVoidRowViewModel> _rows;
        private readonly WinForms.DataGridView _grid;

        private readonly ExternalEvent _selectEvent;
        private readonly SetSelectionEventHandler _selectHandler;

        private readonly ExternalEvent _updateEvent;
        private readonly UpdateResultsEventHandler _updateHandler;
        private WinForms.Button _btnUpdate;

        private HashSet<ElementId> _lastKnownSelection = new HashSet<ElementId>();
        private bool _isSyncingFromRevit;
        private bool _isSyncingFromGrid;

        public DoorVoidCenterResultForm(
            UIApplication uiApp,
            List<DoorVoidCheckResult> results,
            HashSet<ElementId> selectedSymbolIds,
            ElementId viewId)
        {
            _uiApp = uiApp;
            _selectedSymbolIds = selectedSymbolIds;
            _viewId = viewId;

            _rows = new BindingList<DoorVoidRowViewModel>(
                results.Select(r => new DoorVoidRowViewModel(r)).ToList());

            _selectHandler = new SetSelectionEventHandler();
            _selectEvent = ExternalEvent.Create(_selectHandler);

            _updateHandler = new UpdateResultsEventHandler { OnCompleted = OnUpdateCompleted };
            _updateEvent = ExternalEvent.Create(_updateHandler);

            _grid = new WinForms.DataGridView();
            BuildUi();

            // Polling selection qua Idling (thay thế cho SelectionChanged, vốn không tồn tại trong Revit API).
            _uiApp.Idling += OnIdling;
            this.FormClosed += (s, e) =>
            {
                // Khi form bị đóng bằng nút [X] (WM_CLOSE xử lý qua native window callback),
                // lệnh gọi này KHÔNG nằm trong "API context" hợp lệ của Revit -> Idling -= sẽ ném
                // InvalidOperationException ("Invalid call to Revit API"). Đây là thao tác dọn dẹp
                // best-effort nên chỉ cần nuốt lỗi ở đây; nếu thất bại, OnIdling bên dưới sẽ tự phát
                // hiện form đã Disposed và unsubscribe lại ở lần Idling kế tiếp (lúc đó CHẮC CHẮN
                // đang trong API context vì chính là sự kiện Idling đang chạy).
                try { _uiApp.Idling -= OnIdling; }
                catch { /* bỏ qua, sẽ tự dọn ở OnIdling */ }
            };
        }

        private void BuildUi()
        {
            this.Text = $"Kiểm tra tâm cửa — {_rows.Count} vị trí lệch tâm";
            this.Width = 560;
            this.Height = 480;
            this.StartPosition = WinForms.FormStartPosition.CenterScreen;

            _grid.Dock = WinForms.DockStyle.Fill;
            _grid.AutoGenerateColumns = false;
            _grid.AllowUserToAddRows = false;
            _grid.AllowUserToDeleteRows = false;
            _grid.SelectionMode = WinForms.DataGridViewSelectionMode.FullRowSelect;
            _grid.MultiSelect = false;
            _grid.ReadOnly = false;

            _grid.Columns.Add(new WinForms.DataGridViewCheckBoxColumn
            {
                DataPropertyName = nameof(DoorVoidRowViewModel.IsChecked),
                HeaderText = "Chọn",
                Width = 50
            });
            _grid.Columns.Add(new WinForms.DataGridViewTextBoxColumn
            {
                DataPropertyName = nameof(DoorVoidRowViewModel.VoidIdDisplay),
                HeaderText = "Void Id",
                Width = 100,
                ReadOnly = true
            });
            _grid.Columns.Add(new WinForms.DataGridViewTextBoxColumn
            {
                DataPropertyName = nameof(DoorVoidRowViewModel.DoorIdDisplay),
                HeaderText = "Cửa Id",
                Width = 100,
                ReadOnly = true
            });
            _grid.Columns.Add(new WinForms.DataGridViewTextBoxColumn
            {
                DataPropertyName = nameof(DoorVoidRowViewModel.OffsetDisplay),
                HeaderText = "Lệch tâm (mm)",
                Width = 130,
                ReadOnly = true
            });

            _grid.DataSource = _rows;

            // Commit ngay khi checkbox đổi giá trị (mặc định WinForms cần rời cell mới commit).
            _grid.CurrentCellDirtyStateChanged += (s, e) =>
            {
                if (_grid.IsCurrentCellDirty)
                    _grid.CommitEdit(WinForms.DataGridViewDataErrorContexts.Commit);
            };
            _grid.CellValueChanged += Grid_CellValueChanged;

            var panelBottom = new WinForms.Panel { Dock = WinForms.DockStyle.Bottom, Height = 40 };
            var btnCheckAll = new WinForms.Button { Text = "Chọn tất cả", Left = 10, Top = 6, Width = 100 };
            btnCheckAll.Click += (s, e) => SetAllChecked(true);
            var btnUncheckAll = new WinForms.Button { Text = "Bỏ chọn tất cả", Left = 120, Top = 6, Width = 110 };
            btnUncheckAll.Click += (s, e) => SetAllChecked(false);

            _btnUpdate = new WinForms.Button { Text = "Cập nhật", Left = 240, Top = 6, Width = 90 };
            _btnUpdate.Click += BtnUpdate_Click;

            var btnClose = new WinForms.Button { Text = "Đóng", Left = 460, Top = 6, Width = 80 };
            btnClose.Click += (s, e) => this.Close();

            panelBottom.Controls.Add(btnCheckAll);
            panelBottom.Controls.Add(btnUncheckAll);
            panelBottom.Controls.Add(_btnUpdate);
            panelBottom.Controls.Add(btnClose);

            this.Controls.Add(_grid);
            this.Controls.Add(panelBottom);
        }

        private void SetAllChecked(bool value)
        {
            _isSyncingFromGrid = true;
            foreach (var row in _rows) row.IsChecked = value;
            _isSyncingFromGrid = false;
            PushCheckedRowsToRevitSelection();
        }

        /// <summary>
        /// Người dùng tick/bỏ tick trực tiếp trên bảng -> đẩy selection tương ứng qua Revit.
        /// </summary>
        private void Grid_CellValueChanged(object sender, WinForms.DataGridViewCellEventArgs e)
        {
            if (_isSyncingFromRevit) return; // đang đồng bộ từ Revit sang, không đẩy ngược lại
            if (e.RowIndex < 0 || e.ColumnIndex != 0) return; // chỉ quan tâm cột checkbox

            PushCheckedRowsToRevitSelection();
        }

        /// <summary>
        /// Gom toàn bộ Void Id + Door Id của các dòng đang tick, gửi qua ExternalEvent để Revit
        /// set làm selection hiện tại (thay thế toàn bộ selection cũ bằng tập các dòng đang tick).
        /// </summary>
        private void PushCheckedRowsToRevitSelection()
        {
            if (_isSyncingFromGrid) return; // tránh double-raise khi SetAllChecked đang chạy

            var idsToSelect = new List<ElementId>();
            foreach (var row in _rows)
            {
                if (!row.IsChecked) continue;
                idsToSelect.Add(row.VoidId);
            }

            // Cập nhật luôn snapshot để lần Idling kế tiếp không coi đây là "thay đổi từ Revit"
            // và vô tình chạy lại vòng đồng bộ ngược không cần thiết.
            _lastKnownSelection = new HashSet<ElementId>(idsToSelect);

            _selectHandler.IdsToSelect = idsToSelect;
            _selectEvent.Raise();
        }

        /// <summary>
        /// Chạy mỗi khi Revit rảnh (Idling). So sánh selection hiện tại với snapshot lần trước;
        /// nếu có thay đổi (người dùng tự click chọn/bỏ chọn trong model) thì đồng bộ lại tick
        /// trong bảng: 1 dòng được tick khi CẢ Void lẫn Cửa của dòng đó đều đang trong selection.
        /// </summary>
        private void OnIdling(object sender, IdlingEventArgs e)
        {
            // Lưới an toàn: nếu form đã bị đóng/Disposed nhưng lần unsubscribe trong FormClosed
            // trước đó thất bại (do không ở trong API context lúc đó), thì unsubscribe lại ở đây —
            // sự kiện Idling đang chạy nghĩa là chắc chắn đang trong API context hợp lệ.
            if (this.IsDisposed)
            {
                try { _uiApp.Idling -= OnIdling; } catch { /* ignore */ }
                return;
            }

            if (_isSyncingFromGrid) return;

            ICollection<ElementId> currentSel;
            try { currentSel = _uiApp.ActiveUIDocument.Selection.GetElementIds(); }
            catch { return; }

            var currentSet = new HashSet<ElementId>(currentSel);
            if (currentSet.SetEquals(_lastKnownSelection)) return; // không đổi, khỏi làm gì

            // Click ra khoảng trống (hoặc Esc) làm selection về HOÀN TOÀN RỖNG -> KHÔNG coi đây là
            // "người dùng chủ động bỏ chọn", nên bỏ qua, giữ nguyên tick trong bảng. Mọi trường hợp
            // khác (chọn đối tượng khác, hoặc Ctrl+click bớt 1 phần tử ra khỏi nhóm đang chọn khiến
            // selection còn lại KHÔNG rỗng) vẫn đồng bộ bình thường như cũ.
            if (currentSet.Count == 0)
            {
                _lastKnownSelection = currentSet;
                return;
            }

            _lastKnownSelection = currentSet;

            _isSyncingFromRevit = true;
            try
            {
                foreach (var row in _rows)
                {
                    bool shouldCheck = currentSet.Contains(row.VoidId) && currentSet.Contains(row.DoorId);
                    row.IsChecked = shouldCheck;
                }
            }
            finally
            {
                _isSyncingFromRevit = false;
            }
        }

        /// <summary>
        /// Bấm "Cập nhật": khoá nút lại, raise ExternalEvent để quét lại document. Kết quả sẽ về
        /// qua OnUpdateCompleted khi Revit rảnh và chạy Execute của UpdateResultsEventHandler.
        /// </summary>
        private void BtnUpdate_Click(object sender, EventArgs e)
        {
            _btnUpdate.Enabled = false;
            _btnUpdate.Text = "Đang cập nhật...";

            _updateHandler.SelectedSymbolIds = _selectedSymbolIds;
            _updateHandler.ViewId = _viewId;
            _updateEvent.Raise();
        }

        /// <summary>
        /// Callback sau khi UpdateResultsEventHandler.Execute chạy xong (cùng thread UI với form).
        /// Thay toàn bộ nội dung bảng bằng kết quả mới nhất.
        /// </summary>
        private void OnUpdateCompleted()
        {
            // Người dùng có thể đã đóng form trong lúc chờ ExternalEvent trả kết quả về —
            // không được đụng vào control của 1 form đã Dispose.
            if (this.IsDisposed) return;

            void Apply()
            {
                if (this.IsDisposed) return;

                _isSyncingFromGrid = true;
                try
                {
                    _rows.Clear();
                    foreach (var r in _updateHandler.LatestResults)
                        _rows.Add(new DoorVoidRowViewModel(r));
                }
                finally
                {
                    _isSyncingFromGrid = false;
                }

                this.Text = $"Kiểm tra tâm cửa — {_rows.Count} vị trí lệch tâm";
                _btnUpdate.Enabled = true;
                _btnUpdate.Text = "Cập nhật";

                if (_rows.Count == 0)
                {
                    string msg = "✅ Không còn cặp nào lệch tâm.";
                    if (_updateHandler.LatestSkippedNoDoor > 0)
                        msg += $"\n\n⚠ {_updateHandler.LatestSkippedNoDoor} family không tìm thấy cửa tương ứng (đã bỏ qua).";
                    WinForms.MessageBox.Show(msg, "Cập nhật",
                        WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Information);
                }
            }

            // Execute của ExternalEvent chạy trên cùng thread UI với form (đều là main thread của Revit),
            // nhưng vẫn kiểm tra InvokeRequired cho an toàn.
            if (this.IsHandleCreated && this.InvokeRequired)
                this.BeginInvoke((Action)Apply);
            else
                Apply();
        }
    }
}