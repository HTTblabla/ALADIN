using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using TaskDialog = Autodesk.Revit.UI.TaskDialog;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class WallOffCenterCheckCommand : IExternalCommand
    {
        private const double TOL = 1.0 / 304.8; // 1mm

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            Autodesk.Revit.DB.View view = doc.ActiveView;

            // 1. Pick line / group line
            IList<Reference> picked;
            try
            {
                picked = uidoc.Selection.PickObjects(
                    ObjectType.Element,
                    new LineOrGroupSelectionFilter(),
                    "Chọn line hoặc group line – Enter xác nhận");
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }

            var refLines = CollectLines(doc, picked);
            if (refLines.Count == 0)
            {
                TaskDialog.Show("Thông báo", "Không tìm thấy line nào trong selection.");
                return Result.Cancelled;
            }

            // 2. Lấy tất cả Basic wall type trong document
            var wallTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(WallType))
                .Cast<WallType>()
                .Where(wt => wt.Kind == WallKind.Basic)
                .OrderBy(wt => wt.Name)
                .ToList();

            if (wallTypes.Count == 0)
            {
                TaskDialog.Show("Thông báo", "Không có Basic wall type nào trong document.");
                return Result.Failed;
            }

            // 3. Dialog chọn wall type
            var dialog = new WallTypeSelectDialog(wallTypes);
            if (dialog.ShowDialog() != DialogResult.OK) return Result.Cancelled;

            var selectedTypeIds = dialog.SelectedTypeIds;
            if (selectedTypeIds.Count == 0)
            {
                TaskDialog.Show("Thông báo", "Chưa chọn wall type nào.");
                return Result.Cancelled;
            }

            // 4. Collect walls thuộc type đã chọn trong view
            var walls = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Wall))
                .Cast<Wall>()
                .Where(w => selectedTypeIds.Contains(w.WallType.Id))
                .ToList();

            if (walls.Count == 0)
            {
                TaskDialog.Show("Thông báo", "Không có tường nào thuộc type đã chọn trong view.");
                return Result.Cancelled;
            }

            // 5. Check từng tường
            var offCenter = new List<(Wall wall, double coreCenterMm, string reason)>();

            foreach (var wall in walls)
            {
                if (!(wall.Location is LocationCurve lc) || !(lc.Curve is Line wallLine))
                    continue;

                // Tâm core tính thẳng từ CompoundStructure
                if (!TryGetCoreCenterOffset(wall, out double coreCenter))
                    continue;

                XYZ wallDir = new XYZ(wallLine.Direction.X, wallLine.Direction.Y, 0).Normalize();
                XYZ wallNormal = new XYZ(-wallDir.Y, wallDir.X, 0);
                XYZ wallOrigin = wallLine.GetEndPoint(0);

                bool found = false;
                bool anyParallel = false;
                double closestDeltaFt = double.MaxValue;

                foreach (var refLine in refLines)
                {
                    if (!(refLine.GeometryCurve is Line rl)) continue;

                    // Song song với tường trong mặt bằng?
                    XYZ rlDir = new XYZ(rl.Direction.X, rl.Direction.Y, 0).Normalize();
                    if (Math.Abs(rlDir.DotProduct(wallDir)) < 1.0 - TOL) continue;

                    anyParallel = true;

                    // Khoảng cách signed từ location line tường → ref line
                    XYZ v = rl.GetEndPoint(0) - wallOrigin;
                    double d = v.X * wallNormal.X + v.Y * wallNormal.Y;
                    double delta = Math.Abs(d - coreCenter);
                    if (delta < closestDeltaFt) closestDeltaFt = delta;

                    // Line phải trùng đúng tâm core (±1mm)
                    if (delta <= TOL) { found = true; break; }
                }

                if (!found)
                {
                    // Lý do fail cụ thể để debug, thay vì chỉ hiện coreCenter (target cố định)
                    string reason = !anyParallel
                        ? "không tìm thấy line nào song song với tường này"
                        : $"line song song gần nhất lệch tâm core {closestDeltaFt * 304.8:F2}mm (cho phép ≤ {TOL * 304.8:F1}mm)";
                    offCenter.Add((wall, coreCenter * 304.8, reason));
                }
            }

            // 6. Kết quả
            if (offCenter.Count == 0)
            {
                TaskDialog.Show("ALADIN – Check Tường Lệch Tâm",
                    $"✓ Tất cả {walls.Count} tường đều có line trùng tâm core.");
                return Result.Succeeded;
            }

            uidoc.Selection.SetElementIds(offCenter.Select(x => x.wall.Id).ToList());

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Tìm thấy {offCenter.Count}/{walls.Count} tường LỆCH TÂM:\n");
            foreach (var (w, ccMm, reason) in offCenter)
                sb.AppendLine($"• Id={w.Id}  [{w.WallType.Name}]\n" +
                              $"  Tâm core cách location line (target): {ccMm:F1}mm\n" +
                              $"  Lý do: {reason}");

            TaskDialog.Show("ALADIN – Check Tường Lệch Tâm", sb.ToString());
            return Result.Succeeded;
        }

        // ── Tính thẳng offset tâm core từ location line ──────────────────────────
        private bool TryGetCoreCenterOffset(Wall wall, out double coreCenter)
        {
            coreCenter = 0;
            try
            {
                CompoundStructure cs = wall.WallType.GetCompoundStructure();
                if (cs == null) return false;

                var layers = cs.GetLayers();
                int firstCore = cs.GetFirstCoreLayerIndex();
                int lastCore = cs.GetLastCoreLayerIndex();

                double totalWidth = cs.GetWidth();

                // Bề dày từ mặt exterior đến đầu core
                double preCore = 0;
                for (int i = 0; i < firstCore; i++)
                    preCore += layers[i].Width;

                // Bề dày core
                double coreW = 0;
                for (int i = firstCore; i <= lastCore; i++)
                    coreW += layers[i].Width;

                // Tâm core tính từ mặt exterior
                double coreCenterFromExt = preCore + coreW / 2.0;

                // Offset location line tính từ mặt exterior
                double locFromExt = GetLocationLineOffset(wall, totalWidth, preCore, coreW);

                // Tâm core tính từ location line
                coreCenter = coreCenterFromExt - locFromExt;
                return true;
            }
            catch { return false; }
        }

        private double GetLocationLineOffset(Wall wall, double total, double preCore, double coreW)
        {
            // Dùng parameter thay vì wall.WallLocationLine để tương thích Revit 2022-2025
            Parameter param = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
            int locLine = param?.AsInteger() ?? 0;

            switch (locLine)
            {
                case 0: return total / 2.0;           // WallCenterline
                case 1: return preCore + coreW / 2.0; // CoreCenterline
                case 2: return 0;                      // FinishFaceExterior
                case 3: return total;                  // FinishFaceInterior
                case 4: return preCore;                // CoreFaceExterior
                case 5: return preCore + coreW;        // CoreFaceInterior
                default: return total / 2.0;
            }
        }

        // ── Thu thập lines từ selection, kể cả trong group ───────────────────────
        private List<CurveElement> CollectLines(Document doc, IList<Reference> refs)
        {
            var result = new List<CurveElement>();
            var visited = new HashSet<ElementId>();

            void Visit(ElementId id)
            {
                if (!visited.Add(id)) return;
                Element elem = doc.GetElement(id);
                if (elem is CurveElement ce && ce.GeometryCurve is Line)
                    result.Add(ce);
                else if (elem is Group g)
                    foreach (var mid in g.GetMemberIds())
                        Visit(mid);
            }

            foreach (var r in refs) Visit(r.ElementId);
            return result;
        }
    }

    // ── Selection filter ──────────────────────────────────────────────────────────
    public class LineOrGroupSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
            => (elem is CurveElement ce && ce.GeometryCurve is Line) || elem is Group;
        public bool AllowReference(Reference r, XYZ p) => false;
    }

    // ── Dialog chọn wall type ─────────────────────────────────────────────────────
    public class WallTypeSelectDialog : System.Windows.Forms.Form
    {
        private readonly System.Windows.Forms.CheckedListBox _list;
        private readonly List<WallType> _wallTypes;

        public HashSet<ElementId> SelectedTypeIds { get; private set; } = new HashSet<ElementId>();

        public WallTypeSelectDialog(List<WallType> wallTypes)
        {
            _wallTypes = wallTypes;
            Text = "ALADIN – Chọn Wall Type cần check";
            Width = 420; Height = 520;
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            Font = new System.Drawing.Font("Tahoma", 9f);

            var lbl = new System.Windows.Forms.Label
            {
                Text = "Chọn wall type cần kiểm tra lệch tâm:",
                Left = 12,
                Top = 12,
                Width = 380,
                Height = 20,
                Font = new System.Drawing.Font("Tahoma", 9f, System.Drawing.FontStyle.Bold)
            };

            _list = new System.Windows.Forms.CheckedListBox
            {
                Left = 12,
                Top = 38,
                Width = 380,
                Height = 370,
                CheckOnClick = true
            };
            foreach (var wt in wallTypes)
                _list.Items.Add(wt.Name, false);

            var btnAll = new System.Windows.Forms.Button
            { Text = "Chọn tất cả", Left = 12, Top = 418, Width = 100, Height = 28 };
            btnAll.Click += (s, e) =>
            {
                for (int i = 0; i < _list.Items.Count; i++)
                    _list.SetItemChecked(i, true);
            };

            var btnNone = new System.Windows.Forms.Button
            { Text = "Bỏ tất cả", Left = 120, Top = 418, Width = 90, Height = 28 };
            btnNone.Click += (s, e) =>
            {
                for (int i = 0; i < _list.Items.Count; i++)
                    _list.SetItemChecked(i, false);
            };

            var btnRun = new System.Windows.Forms.Button
            { Text = "Run", Left = 222, Top = 418, Width = 80, Height = 28 };
            btnRun.Click += (s, e) =>
            {
                SelectedTypeIds = new HashSet<ElementId>(
                    _list.CheckedIndices.Cast<int>().Select(i => _wallTypes[i].Id));
                DialogResult = System.Windows.Forms.DialogResult.OK;
            };

            var btnCancel = new System.Windows.Forms.Button
            {
                Text = "Cancel",
                Left = 310,
                Top = 418,
                Width = 80,
                Height = 28,
                DialogResult = System.Windows.Forms.DialogResult.Cancel
            };

            AcceptButton = btnRun; CancelButton = btnCancel;
            Controls.AddRange(new System.Windows.Forms.Control[]
                { lbl, _list, btnAll, btnNone, btnRun, btnCancel });
        }
    }
}