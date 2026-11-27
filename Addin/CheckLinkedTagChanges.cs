using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class CheckLinkedTagChangesCommand : IExternalCommand
    {
        private const double PositionTolerance =
            5.0 / 304.8; // 5 mm

        private const double ElevationTolerance =
            2.0 / 304.8; // 2 mm

        private const double LengthTolerance =
            5.0 / 304.8; // 5 mm

        private const double DirectionTolerance =
            Math.PI / 1800.0; // 0.1 degree

        private const string RedTypeSuffix =
            "__ALADIN_CHECK_RED";

        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDoc =
                commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;

            CheckCriteria criteria;
            using (var dialog =
                   new CheckCriteriaDialog())
            {
                if (dialog.ShowDialog() !=
                    System.Windows.Forms.DialogResult.OK)
                {
                    return Result.Cancelled;
                }

                criteria = dialog.Criteria;
            }

            List<TextNote> notes = uiDoc.Selection
                .GetElementIds()
                .Select(doc.GetElement)
                .OfType<TextNote>()
                .Where(HasSnapshot)
                .GroupBy(x => x.Id)
                .Select(x => x.First())
                .ToList();

            if (notes.Count == 0)
            {
                try
                {
                    IList<Reference> picked =
                        uiDoc.Selection.PickObjects(
                            ObjectType.Element,
                            new SnapshotTextSelectionFilter(),
                            "Chọn TextNote đã tạo bằng Freeze Linked Tags → Finish");

                    notes = picked
                        .Select(x => doc.GetElement(x.ElementId))
                        .OfType<TextNote>()
                        .Where(HasSnapshot)
                        .GroupBy(x => x.Id)
                        .Select(x => x.First())
                        .ToList();
                }
                catch (Autodesk.Revit.Exceptions
                       .OperationCanceledException)
                {
                    return Result.Cancelled;
                }
            }

            if (notes.Count == 0)
            {
                TaskDialog.Show(
                    "Check Linked Tags",
                    "Không có TextNote chứa dữ liệu Freeze được chọn.");
                return Result.Cancelled;
            }

            var matcher = new LinkedTagMatcher(doc);
            var boundGroupChecker =
                new BoundGroupBaselineChecker(doc);
            var changedIds = new List<ElementId>();
            var details = new List<string>();
            int unchangedCount = 0;
            int errorCount = 0;

            using (Transaction transaction =
                   new Transaction(doc, "Check Linked Tag Changes"))
            {
                transaction.Start();

                foreach (TextNote note in notes)
                {
                    try
                    {
                        LinkedTagSnapshotData snapshot;
                        if (!LinkedTagSnapshotStorage.TryLoad(
                                note,
                                out snapshot))
                        {
                            errorCount++;
                            details.Add(
                                "Text " + note.Id +
                                ": không đọc được dữ liệu Freeze.");
                            continue;
                        }

                        CheckResult check;
                        if (string.Equals(
                                snapshot.SourceKind,
                                "BoundGroup",
                                StringComparison.Ordinal))
                        {
                            string reason;
                            check = boundGroupChecker
                                .HasEquivalentElement(
                                    snapshot,
                                    criteria,
                                    out reason)
                                    ? new CheckResult()
                                    : CheckResult.Changed(reason);
                        }
                        else
                        {
                            LinkedElementMatch match =
                                matcher.Find(snapshot);

                            if (match == null)
                            {
                                check = CheckResult.Changed(
                                    string.IsNullOrWhiteSpace(
                                        matcher.LastReason)
                                        ? "không tìm thấy đối tượng trong Link"
                                        : matcher.LastReason);
                            }
                            else
                            {
                                check = Compare(
                                    snapshot,
                                    match,
                                    criteria);
                            }
                        }

                        ApplyTextStatus(
                            doc,
                            note,
                            snapshot,
                            check.HasChanged);

                        if (check.HasChanged)
                        {
                            changedIds.Add(note.Id);
                            details.Add(
                                "Text " + note.Id + ": " +
                                string.Join(
                                    "; ",
                                    check.Reasons));
                        }
                        else
                        {
                            unchangedCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        errorCount++;
                        changedIds.Add(note.Id);

                        try
                        {
                            LinkedTagSnapshotData snapshot;
                            if (LinkedTagSnapshotStorage.TryLoad(
                                    note,
                                    out snapshot))
                            {
                                ApplyTextStatus(
                                    doc,
                                    note,
                                    snapshot,
                                    true);
                            }
                        }
                        catch
                        {
                            // Giữ TextNote nếu không thể đổi type.
                        }

                        details.Add(
                            "Text " + note.Id +
                            ": lỗi kiểm tra — " + ex.Message);
                    }
                }

                transaction.Commit();
            }

            uiDoc.Selection.SetElementIds(changedIds);

            string result =
                "Đã kiểm tra: " + notes.Count + " TextNote.\n" +
                "• Tiêu chí: " +
                criteria.GetSelectedNames() + "\n" +
                "• Không thay đổi: " + unchangedCount + "\n" +
                "• Báo đỏ: " + changedIds.Count + "\n" +
                "• Lỗi xử lý: " + errorCount;

            if (details.Count > 0)
            {
                result += "\n\nChi tiết:\n• " +
                          string.Join(
                              "\n• ",
                              details.Take(20));

                if (details.Count > 20)
                {
                    result += "\n• ... và " +
                              (details.Count - 20) +
                              " mục khác.";
                }
            }

            TaskDialog.Show(
                "Check Linked Tags",
                result);

            return Result.Succeeded;
        }

        private static CheckResult Compare(
            LinkedTagSnapshotData snapshot,
            LinkedElementMatch match,
            CheckCriteria criteria)
        {
            var result = new CheckResult();

            if (criteria.CheckType)
            {
                string currentType =
                    LinkedTagSnapshotStorage
                        .GetElementTypeDisplayName(
                            match.LinkedElement.Document,
                            match.LinkedElement);

                if (!string.Equals(
                        currentType,
                        snapshot.OriginalLinkedTypeName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    result.Reasons.Add(
                        "Type đổi từ '" +
                        snapshot.OriginalLinkedTypeName +
                        "' thành '" + currentType + "'");
                }
            }

            if (!criteria.HasGeometryCheck)
                return result;

            GeometrySignature current =
                LinkedTagSnapshotStorage.GetGeometrySignature(
                    match.LinkInstance,
                    match.LinkedElement);

            if (current == null)
            {
                result.Reasons.Add(
                    "không đọc được hình học hiện tại");
                return result;
            }

            double horizontalDifference;
            double elevationDifference;
            double lengthDifference;
            double directionDifference;

            if (!TryGetGeometryDifferences(
                    snapshot,
                    current,
                    out horizontalDifference,
                    out elevationDifference,
                    out lengthDifference,
                    out directionDifference))
            {
                result.Reasons.Add(
                    "hình học không còn cùng dạng");
                return result;
            }

            if (criteria.CheckPosition &&
                (horizontalDifference > PositionTolerance ||
                 directionDifference > DirectionTolerance))
            {
                string positionReason =
                    "vị trí lệch " +
                    ToMillimetres(horizontalDifference) +
                    " mm";

                if (directionDifference >
                    DirectionTolerance)
                {
                    positionReason +=
                        ", hướng lệch " +
                        (directionDifference *
                         180.0 / Math.PI)
                        .ToString("0.#") + "°";
                }

                result.Reasons.Add(positionReason);
            }

            if (criteria.CheckElevation &&
                elevationDifference > ElevationTolerance)
            {
                result.Reasons.Add(
                    "cao độ lệch " +
                    ToMillimetres(elevationDifference) +
                    " mm");
            }

            if (criteria.CheckLength &&
                lengthDifference > LengthTolerance)
            {
                result.Reasons.Add(
                    "chiều dài lệch " +
                    ToMillimetres(lengthDifference) +
                    " mm");
            }

            return result;
        }

        private static bool TryGetGeometryDifferences(
            LinkedTagSnapshotData snapshot,
            GeometrySignature current,
            out double horizontalDifference,
            out double elevationDifference,
            out double lengthDifference,
            out double directionDifference)
        {
            horizontalDifference = 0.0;
            elevationDifference = 0.0;
            lengthDifference = 0.0;
            directionDifference = 0.0;

            if (!string.Equals(
                    snapshot.GeometryKind,
                    current.Kind,
                    StringComparison.Ordinal))
            {
                return false;
            }

            if (current.Kind == "Curve")
            {
                if (snapshot.GeometryStart == null ||
                    snapshot.GeometryEnd == null ||
                    snapshot.GeometryCenter == null ||
                    current.Start == null ||
                    current.End == null ||
                    current.Center == null)
                {
                    return false;
                }

                bool reverse =
                    current.Start.DistanceTo(
                        snapshot.GeometryEnd) +
                    current.End.DistanceTo(
                        snapshot.GeometryStart) <
                    current.Start.DistanceTo(
                        snapshot.GeometryStart) +
                    current.End.DistanceTo(
                        snapshot.GeometryEnd);

                XYZ oldStart = reverse
                    ? snapshot.GeometryEnd
                    : snapshot.GeometryStart;
                XYZ oldEnd = reverse
                    ? snapshot.GeometryStart
                    : snapshot.GeometryEnd;

                horizontalDifference =
                    HorizontalDistance(
                        current.Center,
                        snapshot.GeometryCenter);
                elevationDifference = Math.Max(
                    Math.Abs(current.Start.Z - oldStart.Z),
                    Math.Abs(current.End.Z - oldEnd.Z));
                lengthDifference = Math.Abs(
                    current.Length -
                    snapshot.GeometryLength);
                directionDifference =
                    PlanDirectionDifference(
                        current.Start,
                        current.End,
                        oldStart,
                        oldEnd);
                return true;
            }

            if (snapshot.GeometryCenter == null ||
                current.Center == null)
            {
                return false;
            }

            horizontalDifference =
                HorizontalDistance(
                    current.Center,
                    snapshot.GeometryCenter);
            elevationDifference = Math.Abs(
                current.Center.Z -
                snapshot.GeometryCenter.Z);
            return true;
        }

        private static double PlanDirectionDifference(
            XYZ currentStart,
            XYZ currentEnd,
            XYZ oldStart,
            XYZ oldEnd)
        {
            double currentX =
                currentEnd.X - currentStart.X;
            double currentY =
                currentEnd.Y - currentStart.Y;
            double oldX = oldEnd.X - oldStart.X;
            double oldY = oldEnd.Y - oldStart.Y;

            double currentLength = Math.Sqrt(
                currentX * currentX +
                currentY * currentY);
            double oldLength = Math.Sqrt(
                oldX * oldX +
                oldY * oldY);

            if (currentLength < 1e-9 ||
                oldLength < 1e-9)
            {
                return 0.0;
            }

            double dot =
                (currentX * oldX +
                 currentY * oldY) /
                (currentLength * oldLength);

            dot = Math.Max(
                -1.0,
                Math.Min(1.0, Math.Abs(dot)));

            return Math.Acos(dot);
        }

        private static double HorizontalDistance(
            XYZ first,
            XYZ second)
        {
            double x = first.X - second.X;
            double y = first.Y - second.Y;
            return Math.Sqrt(x * x + y * y);
        }

        private static string ToMillimetres(double feet)
        {
            return (feet * 304.8).ToString("0.#");
        }

        private static void ApplyTextStatus(
            Document doc,
            TextNote note,
            LinkedTagSnapshotData snapshot,
            bool changed)
        {
            TextNoteType original =
                FindOriginalTextType(
                    doc,
                    note,
                    snapshot);

            if (original == null)
            {
                throw new InvalidOperationException(
                    "không tìm thấy Text Type gốc");
            }

            TextNoteType target = changed
                ? GetOrCreateRedType(doc, original)
                : original;

            if (note.GetTypeId() != target.Id)
                note.ChangeTypeId(target.Id);
        }

        private static TextNoteType FindOriginalTextType(
            Document doc,
            TextNote note,
            LinkedTagSnapshotData snapshot)
        {
            if (!string.IsNullOrWhiteSpace(
                    snapshot.BackupTextTypeUniqueId))
            {
                var byUniqueId = doc.GetElement(
                    snapshot.BackupTextTypeUniqueId)
                    as TextNoteType;

                if (byUniqueId != null)
                    return byUniqueId;
            }

            List<TextNoteType> types =
                new FilteredElementCollector(doc)
                    .OfClass(typeof(TextNoteType))
                    .Cast<TextNoteType>()
                    .ToList();

            if (!string.IsNullOrWhiteSpace(
                    snapshot.BackupTextTypeName))
            {
                TextNoteType byName = types.FirstOrDefault(
                    x => string.Equals(
                        x.Name,
                        snapshot.BackupTextTypeName,
                        StringComparison.OrdinalIgnoreCase));

                if (byName != null)
                    return byName;
            }

            var current = doc.GetElement(
                note.GetTypeId()) as TextNoteType;

            if (current == null)
                return null;

            if (!current.Name.EndsWith(
                    RedTypeSuffix,
                    StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }

            string baseName = current.Name.Substring(
                0,
                current.Name.Length -
                RedTypeSuffix.Length);

            return types.FirstOrDefault(x =>
                string.Equals(
                    x.Name,
                    baseName,
                    StringComparison.OrdinalIgnoreCase));
        }

        private static TextNoteType GetOrCreateRedType(
            Document doc,
            TextNoteType original)
        {
            string redName =
                original.Name + RedTypeSuffix;

            TextNoteType red =
                new FilteredElementCollector(doc)
                    .OfClass(typeof(TextNoteType))
                    .Cast<TextNoteType>()
                    .FirstOrDefault(x =>
                        string.Equals(
                            x.Name,
                            redName,
                            StringComparison.OrdinalIgnoreCase));

            if (red == null)
            {
                red = original.Duplicate(
                    redName) as TextNoteType;
            }

            if (red == null)
            {
                throw new InvalidOperationException(
                    "không tạo được Text Type báo đỏ");
            }

            // Revit uses Windows COLORREF: low byte is Red.
            // TextNoteType versions/templates may expose LINE_COLOR,
            // TEXT_COLOR, or both, so set both when writable.
            SetColorParameter(
                red,
                BuiltInParameter.LINE_COLOR,
                255);
            SetColorParameter(
                red,
                BuiltInParameter.TEXT_COLOR,
                255);

            return red;
        }

        private static void SetColorParameter(
            Element element,
            BuiltInParameter parameterId,
            int colorValue)
        {
            Parameter parameter =
                element.get_Parameter(parameterId);

            if (parameter != null &&
                !parameter.IsReadOnly &&
                parameter.StorageType ==
                StorageType.Integer)
            {
                parameter.Set(colorValue);
            }
        }

        private static bool HasSnapshot(
            TextNote note)
        {
            LinkedTagSnapshotData ignored;
            return LinkedTagSnapshotStorage.TryLoad(
                note,
                out ignored);
        }

        private sealed class BoundGroupBaselineChecker
        {
            private readonly Document _document;
            private readonly Dictionary<long, List<Element>>
                _candidateCache =
                    new Dictionary<long, List<Element>>();

            public BoundGroupBaselineChecker(
                Document document)
            {
                _document = document;
            }

            public bool HasEquivalentElement(
                LinkedTagSnapshotData snapshot,
                CheckCriteria criteria,
                out string reason)
            {
                reason = string.Empty;

                List<Element> candidates =
                    GetCandidates(
                        snapshot.LinkedCategoryId);

                if (candidates.Count == 0)
                {
                    reason =
                        "không tìm thấy dầm cùng Category " +
                        "trong Bound Group mới";
                    return false;
                }

                bool found = candidates.Any(x =>
                    MatchesSelectedCriteria(
                        snapshot,
                        x,
                        criteria));

                if (found)
                    return true;

                reason =
                    "không có dầm thỏa điều kiện: " +
                    criteria.GetSelectedNames();
                return false;
            }

            private List<Element> GetCandidates(
                long categoryId)
            {
                List<Element> cached;
                if (_candidateCache.TryGetValue(
                        categoryId,
                        out cached))
                {
                    return cached;
                }

                try
                {
                    var categoryFilter =
                        new ElementCategoryFilter(
                            LinkedTagSnapshotStorage
                                .ToElementId(categoryId));

                    cached =
                        new FilteredElementCollector(
                            _document)
                            .WhereElementIsNotElementType()
                            .WherePasses(categoryFilter)
                            .ToElements()
                            .Where(IsGroupMember)
                            .ToList();
                }
                catch
                {
                    cached =
                        new FilteredElementCollector(
                            _document)
                            .WhereElementIsNotElementType()
                            .Where(x =>
                                LinkedTagSnapshotStorage
                                    .IdValue(
                                        x.Category?.Id) ==
                                categoryId)
                            .Where(IsGroupMember)
                            .ToList();
                }

                _candidateCache[categoryId] = cached;
                return cached;
            }

            private static bool IsGroupMember(
                Element element)
            {
                return element != null &&
                       element.GroupId != null &&
                       element.GroupId !=
                       ElementId.InvalidElementId;
            }

            private bool MatchesSelectedCriteria(
                LinkedTagSnapshotData snapshot,
                Element candidate,
                CheckCriteria criteria)
            {
                if (criteria.CheckType &&
                    !string.Equals(
                        LinkedTagSnapshotStorage
                            .GetElementTypeDisplayName(
                                _document,
                                candidate),
                        snapshot.OriginalLinkedTypeName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (!criteria.HasGeometryCheck)
                    return true;

                GeometrySignature current =
                    LinkedTagSnapshotStorage
                        .GetGeometrySignature(
                            null,
                            candidate);

                if (current == null)
                {
                    return false;
                }

                double horizontalDifference;
                double elevationDifference;
                double lengthDifference;
                double directionDifference;

                if (!TryGetGeometryDifferences(
                        snapshot,
                        current,
                        out horizontalDifference,
                        out elevationDifference,
                        out lengthDifference,
                        out directionDifference))
                {
                    return false;
                }

                if (criteria.CheckPosition &&
                    (horizontalDifference >
                     PositionTolerance ||
                     directionDifference >
                     DirectionTolerance))
                {
                    return false;
                }

                if (criteria.CheckElevation &&
                    elevationDifference >
                    ElevationTolerance)
                {
                    return false;
                }

                if (criteria.CheckLength &&
                    lengthDifference >
                    LengthTolerance)
                {
                    return false;
                }

                return true;
            }
        }

        private sealed class CheckCriteria
        {
            public bool CheckLength { get; set; }
            public bool CheckType { get; set; }
            public bool CheckElevation { get; set; }
            public bool CheckPosition { get; set; }

            public bool HasGeometryCheck =>
                CheckLength ||
                CheckElevation ||
                CheckPosition;

            public bool HasAnyCheck =>
                CheckLength ||
                CheckType ||
                CheckElevation ||
                CheckPosition;

            public string GetSelectedNames()
            {
                var names = new List<string>();

                if (CheckLength)
                    names.Add("Chiều dài");
                if (CheckType)
                    names.Add("Type");
                if (CheckElevation)
                    names.Add("Cao độ");
                if (CheckPosition)
                    names.Add("Vị trí");

                return string.Join(", ", names);
            }
        }

        private sealed class CheckCriteriaDialog
            : System.Windows.Forms.Form
        {
            private readonly System.Windows.Forms.CheckBox
                _checkLength;
            private readonly System.Windows.Forms.CheckBox
                _checkType;
            private readonly System.Windows.Forms.CheckBox
                _checkElevation;
            private readonly System.Windows.Forms.CheckBox
                _checkPosition;

            public CheckCriteria Criteria =>
                new CheckCriteria
                {
                    CheckLength =
                        _checkLength.Checked,
                    CheckType =
                        _checkType.Checked,
                    CheckElevation =
                        _checkElevation.Checked,
                    CheckPosition =
                        _checkPosition.Checked
                };

            public CheckCriteriaDialog()
            {
                Text = "Check Linked Tags — Tùy chọn";
                Width = 365;
                Height = 295;
                FormBorderStyle =
                    System.Windows.Forms
                        .FormBorderStyle.FixedDialog;
                StartPosition =
                    System.Windows.Forms
                        .FormStartPosition.CenterScreen;
                MaximizeBox = false;
                MinimizeBox = false;
                ShowInTaskbar = false;
                Font = new System.Drawing.Font(
                    "Segoe UI",
                    9.0f);

                var title =
                    new System.Windows.Forms.Label
                    {
                        Text =
                            "Chọn nội dung cần so sánh:",
                        AutoSize = true,
                        Location =
                            new System.Drawing.Point(
                                20,
                                18)
                    };

                _checkLength =
                    CreateCheckBox(
                        "Chiều dài",
                        52);
                _checkType =
                    CreateCheckBox(
                        "Family / Type",
                        80);
                _checkElevation =
                    CreateCheckBox(
                        "Cao độ",
                        108);
                _checkPosition =
                    CreateCheckBox(
                        "Vị trí mặt bằng và phương dầm",
                        136);

                var note =
                    new System.Windows.Forms.Label
                    {
                        Text =
                            "Bỏ chọn Vị trí có thể làm một dầm " +
                            "khác cùng thông số được xem là khớp.",
                        AutoSize = false,
                        Width = 315,
                        Height = 38,
                        Location =
                            new System.Drawing.Point(
                                20,
                                169),
                        ForeColor =
                            System.Drawing.Color.DimGray
                    };

                var ok =
                    new System.Windows.Forms.Button
                    {
                        Text = "Check",
                        Width = 88,
                        Height = 29,
                        Location =
                            new System.Drawing.Point(
                                160,
                                217)
                    };

                var cancel =
                    new System.Windows.Forms.Button
                    {
                        Text = "Cancel",
                        Width = 88,
                        Height = 29,
                        Location =
                            new System.Drawing.Point(
                                254,
                                217),
                        DialogResult =
                            System.Windows.Forms
                                .DialogResult.Cancel
                    };

                ok.Click += OnCheckClicked;

                Controls.AddRange(
                    new System.Windows.Forms.Control[]
                    {
                        title,
                        _checkLength,
                        _checkType,
                        _checkElevation,
                        _checkPosition,
                        note,
                        ok,
                        cancel
                    });

                AcceptButton = ok;
                CancelButton = cancel;
            }

            private static System.Windows.Forms.CheckBox
                CreateCheckBox(
                    string text,
                    int y)
            {
                return new System.Windows.Forms.CheckBox
                {
                    Text = text,
                    Checked = true,
                    AutoSize = true,
                    Location =
                        new System.Drawing.Point(
                            32,
                            y)
                };
            }

            private void OnCheckClicked(
                object sender,
                EventArgs args)
            {
                if (!Criteria.HasAnyCheck)
                {
                    System.Windows.Forms.MessageBox.Show(
                        this,
                        "Hãy chọn ít nhất một nội dung cần Check.",
                        "Check Linked Tags",
                        System.Windows.Forms
                            .MessageBoxButtons.OK,
                        System.Windows.Forms
                            .MessageBoxIcon.Warning);
                    return;
                }

                DialogResult =
                    System.Windows.Forms.DialogResult.OK;
                Close();
            }
        }

        private sealed class SnapshotTextSelectionFilter
            : ISelectionFilter
        {
            public bool AllowElement(Element element)
            {
                var note = element as TextNote;
                return note != null && HasSnapshot(note);
            }

            public bool AllowReference(
                Reference reference,
                XYZ position)
            {
                return true;
            }
        }

        private sealed class CheckResult
        {
            public List<string> Reasons { get; } =
                new List<string>();

            public bool HasChanged =>
                Reasons.Count > 0;

            public static CheckResult Changed(
                string reason)
            {
                var result = new CheckResult();
                result.Reasons.Add(reason);
                return result;
            }
        }
    }
}
