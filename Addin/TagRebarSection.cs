using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using TextBox = System.Windows.Controls.TextBox;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class TagRebarSectionCommand : IExternalCommand
    {
        private static TagRebarSectionWindow _window;
        private static ExternalEvent _runEvent;
        private static TagRebarSectionHandler _handler;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                if (_window != null && _window.IsLoaded)
                {
                    _window.Activate();
                    return Result.Succeeded;
                }

                _handler = new TagRebarSectionHandler();
                _runEvent = ExternalEvent.Create(_handler);

                _window = new TagRebarSectionWindow(_runEvent);
                new System.Windows.Interop.WindowInteropHelper(_window)
                {
                    Owner = commandData.Application.MainWindowHandle
                };
                _window.Closed += (s, e) =>
                {
                    _runEvent?.Dispose();
                    _runEvent = null;
                    _handler = null;
                    _window = null;
                };
                _window.Show();

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog.Show("Exception", ex.ToString());
                return Result.Failed;
            }
        }
    }

    internal static class TagRebarSectionSettings
    {
        public static double OffsetX = 300.0;
        public static double RowStepUp = 40.0;
        public static double RowToleranceMm = 15.0;
        public static double TagAngle = 90.0;
        public static bool UseSelectionOnly = true;
        public static string TagTypeNames = "";   // danh sách TÊN loại thép (RebarBarType) cần tag (ngăn bởi |); trống = tất cả

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ALADIN", "TagRebarSection.txt");

        public static void Load()
        {
            try
            {
                string path = FilePath;
                if (!File.Exists(path)) return;
                foreach (string line in File.ReadAllLines(path))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim();
                    string v = line.Substring(i + 1).Trim();
                    switch (k)
                    {
                        case "OffsetX":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double ox)) OffsetX = ox; break;
                        case "RowStepUp":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double rs)) RowStepUp = rs; break;
                        case "RowToleranceMm":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double rt)) RowToleranceMm = rt; break;
                        case "TagAngle":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double ta)) TagAngle = ta; break;
                        case "UseSelectionOnly":
                            UseSelectionOnly = v == "1"; break;
                        case "TagTypes":
                            TagTypeNames = v; break;
                    }
                }
            }
            catch { }
        }

        public static void Save()
        {
            try
            {
                string path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllLines(path, new[]
                {
                    "OffsetX="          + OffsetX.ToString(CultureInfo.InvariantCulture),
                    "RowStepUp="        + RowStepUp.ToString(CultureInfo.InvariantCulture),
                    "RowToleranceMm="   + RowToleranceMm.ToString(CultureInfo.InvariantCulture),
                    "TagAngle="         + TagAngle.ToString(CultureInfo.InvariantCulture),
                    "UseSelectionOnly=" + (UseSelectionOnly ? "1" : "0"),
                    "TagTypes="         + TagTypeNames,
                });
            }
            catch { }
        }
    }

    internal class RebarHit
    {
        public Rebar Rebar;
        public Reference RebarRef;
        public XYZ Point;
        public double Right;
        public double Up;
        public double Depth;
        public string RebarNumber;
        public int RowIndex;
    }

    public class TagRebarSectionHandler : IExternalEventHandler
    {
        public string GetName() => "Tag Rebar Section Handler";

        public void Execute(UIApplication app)
        {
            UIDocument uidoc = app?.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("Tag Rebar Section", "Không có document đang mở.");
                return;
            }
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            try
            {
                ForgeTypeId lengthUnit = doc.GetUnits().GetFormatOptions(SpecTypeId.Length).GetUnitTypeId();
                double offsetXInt = UnitUtils.ConvertToInternalUnits(TagRebarSectionSettings.OffsetX, lengthUnit);
                double rowStepInt = UnitUtils.ConvertToInternalUnits(TagRebarSectionSettings.RowStepUp, lengthUnit);
                double rowTolInt = UnitUtils.ConvertToInternalUnits(TagRebarSectionSettings.RowToleranceMm, lengthUnit);
                double angleDeg = TagRebarSectionSettings.TagAngle;

                XYZ rightDir = view.RightDirection.Normalize();
                XYZ upDir = view.UpDirection.Normalize();
                XYZ viewDir = view.ViewDirection.Normalize();
                XYZ planeOrigin = view.Origin;

                // 1) Lấy danh sách rebar
                List<Rebar> rebars = TagRebarSectionSettings.UseSelectionOnly
                    ? CollectFromSelection(doc, uidoc)
                    : CollectFromView(doc, view);

                // Lọc theo LOẠI THÉP đã tick (nếu có chọn). Trống = tag tất cả.
                var wantTypes = ParseTypeNames(TagRebarSectionSettings.TagTypeNames);
                if (wantTypes.Count > 0)
                    rebars = rebars.Where(r => wantTypes.Contains(GetRebarTypeName(doc, r))).ToList();

                if (rebars.Count == 0)
                {
                    TaskDialog.Show("Tag Rebar Section",
                        TagRebarSectionSettings.UseSelectionOnly
                        ? "Chưa chọn rebar nào (Selection trống)."
                        : "Không tìm thấy rebar nào trong view hiện tại.");
                    return;
                }

                // 2) Tìm điểm giao centerline ∩ mặt phẳng view
                List<RebarHit> hits = new List<RebarHit>();
                foreach (Rebar rebar in rebars)
                {
                    RebarHit hit = TryGetSectionHit(rebar, planeOrigin, viewDir, rightDir, upDir);
                    if (hit != null) hits.Add(hit);
                }

                if (hits.Count == 0)
                {
                    TaskDialog.Show("Tag Rebar Section",
                        "Không cây rebar nào cắt qua mặt phẳng của view hiện tại.\n" +
                        "Hãy mở đúng mặt cắt ngang dầm rồi chọn lại rebar.");
                    return;
                }

                // 3) Nhóm hàng theo cao độ (Up)
                AssignRows(hits, rowTolInt);

                double midUp = (hits.Min(h => h.Up) + hits.Max(h => h.Up)) / 2.0;

                // rowsOrdered: Up giảm dần (hàng trên cùng trước)
                var rowsOrdered = hits
                    .GroupBy(h => h.RowIndex)
                    .Select(g => new { RowIndex = g.Key, Up = g.Average(h => h.Up) })
                    .OrderByDescending(r => r.Up)
                    .ToList();

                // 4) Nhóm tag: 1 hàng × 1 REBAR_NUMBER = 1 tag
                var tagGroups = hits
                    .GroupBy(h => new { h.RowIndex, h.RebarNumber })
                    .ToList();

                // 5) Gán slotIndex cho mỗi tag-group.
                //
                //    Quy tắc: đếm slot liên tục từ 1, riêng phía trên và phía dưới tâm.
                //    Thứ tự duyệt: từ GẦN TÂM → XA TÂM.
                //      • Phía trên: hàng có Up nhỏ nhất (gần midUp nhất) duyệt trước.
                //      • Phía dưới: hàng có Up lớn nhất (gần midUp nhất) duyệt trước.
                //    Trong mỗi hàng: các sub-group sắp theo Right, mỗi sub-group +1 slot.
                //    Kết quả: gần tâm = slot nhỏ = offset nhỏ; xa tâm = slot lớn = offset lớn.
                //    offset = slotIndex × rowStepInt × ±1
                //
                var slotByGroup = new Dictionary<(int RowIndex, string RebarNumber), int>();

                // Phía TRÊN: gần tâm trước → Up tăng dần trong [midUp, +∞)
                //   rowsOrdered đã sắp Up giảm dần → đảo lại rồi lọc >= midUp
                var aboveRows = rowsOrdered
                    .Where(r => r.Up >= midUp)
                    .OrderBy(r => r.Up)          // Up nhỏ nhất = gần midUp = gần tâm → slot 1
                    .ToList();

                int slotCounter = 1;
                foreach (var row in aboveRows)
                {
                    // sub-groups trong hàng, sắp theo Right
                    var subGroups = tagGroups
                        .Where(g => g.Key.RowIndex == row.RowIndex)
                        .OrderBy(g => g.Average(h => h.Right))
                        .ToList();
                    foreach (var sg in subGroups)
                        slotByGroup[(sg.Key.RowIndex, sg.Key.RebarNumber)] = slotCounter++;
                }

                // Phía DƯỚI: gần tâm trước → Up giảm dần trong (-∞, midUp)
                var belowRows = rowsOrdered
                    .Where(r => r.Up < midUp)
                    .OrderByDescending(r => r.Up) // Up lớn nhất = gần midUp = gần tâm → slot 1
                    .ToList();

                slotCounter = 1;
                foreach (var row in belowRows)
                {
                    var subGroups = tagGroups
                        .Where(g => g.Key.RowIndex == row.RowIndex)
                        .OrderBy(g => g.Average(h => h.Right))
                        .ToList();
                    foreach (var sg in subGroups)
                        slotByGroup[(sg.Key.RowIndex, sg.Key.RebarNumber)] = slotCounter++;
                }

                // X cố định cho tất cả tag = cạnh phải xa nhất của tiết diện + offsetX
                double fixedHeadRight = hits.Max(h => h.Right) + offsetXInt;

                using (var tx = new Transaction(doc, "ALADIN - Tag rebar mặt cắt"))
                {
                    tx.Start();

                    int created = 0, failed = 0;
                    foreach (var grp in tagGroups)
                    {
                        List<RebarHit> groupHits = grp.ToList();

                        int rowRank = rowsOrdered.FindIndex(r => r.RowIndex == grp.Key.RowIndex);
                        double rowUpAvg = rowsOrdered[rowRank].Up;
                        bool above = rowUpAvg >= midUp;

                        int slot = slotByGroup[(grp.Key.RowIndex, grp.Key.RebarNumber)];
                        double rowOffsetUp = slot * rowStepInt * (above ? 1.0 : -1.0);

                        try
                        {
                            CreateTagForGroup(doc, view, groupHits, rightDir, upDir, viewDir,
                                fixedHeadRight, rowOffsetUp, angleDeg);
                            created++;
                        }
                        catch { failed++; }
                    }

                    doc.Regenerate();
                    tx.Commit();

                    TaskDialog.Show("Tag Rebar Section",
                        $"Đã tạo {created} tag.\nSố hàng phát hiện: {rowsOrdered.Count}." +
                        (failed > 0 ? $"\nLỗi {failed} nhóm." : string.Empty));
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Exception", ex.ToString());
            }
        }

        // ── helpers ──────────────────────────────────────────────────────────

        internal static List<Rebar> CollectFromSelection(Document doc, UIDocument uidoc)
        {
            var visited = new HashSet<ElementId>();
            var byId = new Dictionary<ElementId, Rebar>();
            foreach (ElementId id in uidoc.Selection.GetElementIds())
                CollectRebarsFromElement(doc, id, visited, byId);
            return byId.Values.ToList();
        }

        private static void CollectRebarsFromElement(Document doc, ElementId id,
            ISet<ElementId> visited, IDictionary<ElementId, Rebar> byId)
        {
            if (!visited.Add(id)) return;
            Element el = doc.GetElement(id);
            if (el == null) return;
            if (el is Rebar rb) { byId[rb.Id] = rb; return; }
            if (el is Group g)
                foreach (ElementId memberId in g.GetMemberIds())
                    CollectRebarsFromElement(doc, memberId, visited, byId);
        }

        internal static List<Rebar> CollectFromView(Document doc, View view)
            => new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Rebar))
                .Cast<Rebar>()
                .ToList();

        /// <summary>Tên loại thép (RebarBarType) của 1 rebar.</summary>
        internal static string GetRebarTypeName(Document doc, Rebar rebar)
        {
            Element t = doc.GetElement(rebar.GetTypeId());
            return t?.Name ?? string.Empty;
        }

        /// <summary>Parse danh sách tên loại thép đã chọn (ngăn bởi |).</summary>
        internal static HashSet<string> ParseTypeNames(string s)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(s)) return set;
            foreach (string part in s.Split('|'))
                if (!string.IsNullOrWhiteSpace(part)) set.Add(part.Trim());
            return set;
        }

        internal static string FormatTypeNames(IEnumerable<string> names) => string.Join("|", names);

        private static RebarHit TryGetSectionHit(Rebar rebar, XYZ planeOrigin,
            XYZ viewDir, XYZ rightDir, XYZ upDir)
        {
            IList<Curve> curves;
            try { curves = rebar.GetCenterlineCurves(false, false, false, MultiplanarOption.IncludeAllMultiplanarCurves, 0); }
            catch { return null; }
            if (curves == null || curves.Count == 0) return null;

            string rebarNumber = GetRebarNumber(rebar);

            foreach (Curve curve in curves)
            {
                XYZ p0 = curve.GetEndPoint(0);
                XYZ p1 = curve.GetEndPoint(1);
                double d0 = (p0 - planeOrigin).DotProduct(viewDir);
                double d1 = (p1 - planeOrigin).DotProduct(viewDir);

                if ((d0 > 1e-9 && d1 > 1e-9) || (d0 < -1e-9 && d1 < -1e-9)) continue;

                XYZ hitPoint;
                if (Math.Abs(d0 - d1) < 1e-12)
                {
                    hitPoint = curve.Evaluate(0.5, true);
                }
                else
                {
                    double t = d0 / (d0 - d1);
                    if (t < -1e-6 || t > 1 + 1e-6) continue;
                    t = Math.Max(0.0, Math.Min(1.0, t));
                    hitPoint = p0 + (p1 - p0) * t;
                }

                Reference rf;
                try { rf = new Reference(rebar); }
                catch { return null; }

                return new RebarHit
                {
                    Rebar = rebar,
                    RebarRef = rf,
                    Point = hitPoint,
                    Right = hitPoint.DotProduct(rightDir),
                    Up = hitPoint.DotProduct(upDir),
                    Depth = hitPoint.DotProduct(viewDir),
                    RebarNumber = rebarNumber
                };
            }
            return null;
        }

        private static void AssignRows(List<RebarHit> hits, double tolerance)
        {
            var sorted = hits.OrderBy(h => h.Up).ToList();
            int row = 0;
            sorted[0].RowIndex = row;
            for (int i = 1; i < sorted.Count; i++)
            {
                if (sorted[i].Up - sorted[i - 1].Up > tolerance) row++;
                sorted[i].RowIndex = row;
            }
        }

        private static void CreateTagForGroup(Document doc, View view, List<RebarHit> groupHits,
            XYZ rightDir, XYZ upDir, XYZ viewDir,
            double fixedHeadRight, double rowOffsetUp, double angleDeg)
        {
            RebarHit first = groupHits.OrderBy(h => h.Right).First();

            IndependentTag tag = IndependentTag.Create(doc, view.Id, first.RebarRef, true,
                TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, first.Point);
            if (tag == null) throw new InvalidOperationException("IndependentTag.Create trả về null.");

            if (groupHits.Count > 1)
            {
                var extraRefs = groupHits.Where(h => h != first).Select(h => h.RebarRef).ToList();
                try { tag.AddReferences(extraRefs); } catch { }
            }

            try { tag.LeaderEndCondition = LeaderEndCondition.Attached; } catch { }

            double avgDepth = groupHits.Average(h => h.Depth);
            double headRight = fixedHeadRight;   // X cố định cho tất cả tag
            double headUp = groupHits.Average(h => h.Up) + rowOffsetUp;

            tag.TagHeadPosition = rightDir * headRight + upDir * headUp + viewDir * avgDepth;
            doc.Regenerate();

            double textCenterUp = MultiTagMoveHandler.GetTextCenterUp(doc, view, tag, upDir);
            double angleRad = angleDeg * Math.PI / 180.0;
            double tanAngle = Math.Tan(angleRad);
            double curHeadRight = tag.TagHeadPosition.DotProduct(rightDir);

            foreach (RebarHit hit in groupHits)
            {
                double rise = Math.Abs(textCenterUp - hit.Up);
                double run = Math.Abs(tanAngle) > 1e-9 ? rise / tanAngle : 0.0;
                int dir = Math.Sign(curHeadRight - hit.Right);
                if (dir == 0) dir = 1;
                double elbowRight = hit.Right + dir * run;
                XYZ elbow = rightDir * elbowRight + upDir * textCenterUp + viewDir * hit.Depth;
                try { tag.SetLeaderElbow(hit.RebarRef, elbow); } catch { }
            }
        }

        private static string GetRebarNumber(Rebar rebar)
        {
            Parameter p = rebar.get_Parameter(BuiltInParameter.REBAR_NUMBER);
            if (p == null) return string.Empty;
            string s = p.AsString();
            if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
            s = p.AsValueString();
            return s == null ? string.Empty : s.Trim();
        }
    }

    /// <summary>
    /// Lấy DANH SÁCH tên loại thép (RebarBarType) CÓ MẶT trong nguồn rebar sẽ tag
    /// (rebar đang chọn nếu bật, ngược lại rebar trong view hiện tại), rồi trả về cho
    /// cửa sổ qua callback <see cref="OnResult"/>.
    /// </summary>
    public class TagRebarTypeScanHandler : IExternalEventHandler
    {
        public Action<List<string>> OnResult;

        public string GetName() => "Tag Rebar Type Scan";

        public void Execute(UIApplication app)
        {
            var result = new List<string>();
            try
            {
                UIDocument uidoc = app?.ActiveUIDocument;
                if (uidoc != null)
                {
                    Document doc = uidoc.Document;
                    View view = doc.ActiveView;
                    List<Rebar> rebars = TagRebarSectionSettings.UseSelectionOnly
                        ? TagRebarSectionHandler.CollectFromSelection(doc, uidoc)
                        : TagRebarSectionHandler.CollectFromView(doc, view);

                    result = rebars
                        .Select(r => TagRebarSectionHandler.GetRebarTypeName(doc, r))
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
            }
            catch { }
            OnResult?.Invoke(result);
        }
    }

    public class TagRebarSectionWindow : Window
    {
        private readonly ExternalEvent _runEvent;
        private readonly TextBox _txtOffsetX;
        private readonly TextBox _txtRowStep;
        private readonly TextBox _txtTolerance;
        private readonly TextBox _txtAngle;
        private readonly CheckBox _chkUseSelection;

        public TagRebarSectionWindow(ExternalEvent runEvent)
        {
            _runEvent = runEvent;
            TagRebarSectionSettings.Load();

            Title = "Tag Rebar trên mặt cắt ngang dầm";
            Width = 380;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            TextBlock Lbl(string t) => new TextBlock
            {
                Text = t,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Width = 180
            };
            StackPanel Row(params UIElement[] kids)
            {
                var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
                foreach (var k in kids) p.Children.Add(k);
                return p;
            }

            var root = new StackPanel { Margin = new Thickness(16) };

            root.Children.Add(new TextBlock
            {
                Text = "Mở mặt cắt ngang dầm, chọn các rebar cần tag (hoặc bật quét toàn view), rồi bấm Run.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 10)
            });

            _chkUseSelection = new CheckBox
            {
                Content = "Chỉ dùng rebar đang Selection (tắt = quét toàn bộ rebar trong view)",
                IsChecked = TagRebarSectionSettings.UseSelectionOnly,
                Margin = new Thickness(0, 0, 0, 10)
            };
            root.Children.Add(_chkUseSelection);

            _txtOffsetX = new TextBox { Width = 80, Text = TagRebarSectionSettings.OffsetX.ToString(CultureInfo.InvariantCulture) };
            _txtRowStep = new TextBox { Width = 80, Text = TagRebarSectionSettings.RowStepUp.ToString(CultureInfo.InvariantCulture) };
            _txtTolerance = new TextBox { Width = 80, Text = TagRebarSectionSettings.RowToleranceMm.ToString(CultureInfo.InvariantCulture) };
            _txtAngle = new TextBox { Width = 80, Text = TagRebarSectionSettings.TagAngle.ToString(CultureInfo.InvariantCulture) };

            root.Children.Add(Row(Lbl("Offset X (dịch phải, mm):"), _txtOffsetX));
            root.Children.Add(Row(Lbl("Offset Z mỗi slot (mm):"), _txtRowStep));
            root.Children.Add(Row(Lbl("Dung sai cùng hàng (mm):"), _txtTolerance));
            root.Children.Add(Row(Lbl("Góc nghiêng leader (độ):"), _txtAngle));

            root.Children.Add(new TextBlock
            {
                Text = "Slot đếm từ gần tâm dầm → xa tâm (slot 1, 2, 3...). "
                     + "Mỗi REBAR_NUMBER trong 1 hàng chiếm 1 slot. "
                     + "Hàng tiếp theo bắt đầu ngay sau slot cuối hàng trước. "
                     + "Offset = slot × \"Offset Z mỗi slot\", đều tuyệt đối.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 10, 0, 12)
            });

            var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnRun = new Button { Content = "Run", Width = 80, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
            var btnClose = new Button { Content = "Đóng", Width = 80 };
            btnRun.Click += OnRunClick;
            btnClose.Click += (s, e) => Close();
            btnPanel.Children.Add(btnRun);
            btnPanel.Children.Add(btnClose);
            root.Children.Add(btnPanel);

            Content = root;
            Closed += (s, e) => TagRebarSectionSettings.Save();
        }

        private void OnRunClick(object sender, RoutedEventArgs e)
        {
            if (!TryParse(_txtOffsetX.Text, out double offsetX))
            { MessageBox.Show("Offset X không hợp lệ.", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

            if (!TryParse(_txtRowStep.Text, out double rowStep))
            { MessageBox.Show("Offset Z mỗi slot không hợp lệ.", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

            if (!TryParse(_txtTolerance.Text, out double tol) || tol <= 0)
            { MessageBox.Show("Dung sai cùng hàng phải > 0.", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

            if (!TryParse(_txtAngle.Text, out double angle) || angle <= 0 || angle >= 180)
            { MessageBox.Show("Góc nghiêng phải trong khoảng (0, 180).", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

            TagRebarSectionSettings.OffsetX = offsetX;
            TagRebarSectionSettings.RowStepUp = rowStep;
            TagRebarSectionSettings.RowToleranceMm = tol;
            TagRebarSectionSettings.TagAngle = angle;
            TagRebarSectionSettings.UseSelectionOnly = _chkUseSelection.IsChecked == true;
            TagRebarSectionSettings.Save();

            _runEvent?.Raise();
        }

        private static bool TryParse(string text, out double value)
        {
            if (double.TryParse(text, NumberStyles.Any, CultureInfo.CurrentCulture, out value)) return true;
            return double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
        }
    }
}