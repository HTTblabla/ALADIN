using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    internal class ConvertTagToText : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;

            ICollection<ElementId> selectedIds =
                uiDoc.Selection.GetElementIds();

            if (selectedIds.Count == 0)
            {
                try
                {
                    IList<Reference> pickedReferences =
                        uiDoc.Selection.PickObjects(
                            ObjectType.Element,
                            new TagSelectionFilter(),
                            "Chọn các Tag cần chuyển thành Text → Finish");

                    selectedIds = pickedReferences
                        .Select(x => x.ElementId)
                        .ToList();
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }
            }

            List<IndependentTag> tags = selectedIds
                .Select(doc.GetElement)
                .OfType<IndependentTag>()
                .GroupBy(x => x.Id)
                .Select(x => x.First())
                .ToList();

            if (tags.Count == 0)
            {
                TaskDialog.Show(
                    "Tag To Text",
                    "Không có Independent Tag hợp lệ được chọn.");
                return Result.Cancelled;
            }

            List<TextNoteType> existingTextTypes =
                new FilteredElementCollector(doc)
                    .OfClass(typeof(TextNoteType))
                    .Cast<TextNoteType>()
                    .ToList();

            // Revit không có API tạo TextNoteType hoàn toàn từ số 0.
            // Chỉ cần dự án có một TextNoteType bất kỳ, tool sẽ duplicate nó
            // để tạo TsWall_符号, TsBeam_符号...
            if (existingTextTypes.Count == 0)
            {
                TaskDialog.Show(
                    "Tag To Text",
                    "Dự án không có bất kỳ Text Type gốc nào để duplicate.\n" +
                    "Hãy tạo một Text Type bất kỳ trong dự án rồi chạy lại.");
                return Result.Failed;
            }

            var textTypes = new Dictionary<string, TextNoteType>(
                StringComparer.OrdinalIgnoreCase);

            foreach (TextNoteType type in existingTextTypes)
            {
                if (!textTypes.ContainsKey(type.Name))
                    textTypes.Add(type.Name, type);
            }

            TextNoteType templateTextType =
                existingTextTypes.FirstOrDefault(
                    x => x.Name == "TsWall_符号")
                ?? existingTextTypes.First();

            int successCount = 0;
            int restorableCount = 0;
            int plainTextCount = 0;
            var errors = new List<string>();

            using (Transaction transaction =
                   new Transaction(doc, "Convert Tag To Text"))
            {
                transaction.Start();

                foreach (IndependentTag tag in tags)
                {
                    try
                    {
                        LinkedTagSnapshotData snapshot;
                        string snapshotReason;
                        bool hasSnapshot =
                            LinkedTagSnapshotStorage.TryCapture(
                                doc,
                                tag,
                                out snapshot,
                                out snapshotReason);

                        string textValue =
                            NormalizeTagText(GetTagText(tag));

                        if (string.IsNullOrWhiteSpace(textValue))
                        {
                            errors.Add(
                                "Tag " + tag.Id +
                                ": không đọc được nội dung.");
                            continue;
                        }

                        string textTypeName = GetTextTypeName(tag);
                        TextNoteType textType = GetOrCreateTextType(
                            templateTextType,
                            textTypeName,
                            textTypes);

                        XYZ position = tag.TagHeadPosition;
                        View activeView = doc.ActiveView;
                        XYZ newPosition =
                            position +
                            activeView.RightDirection *
                            (2.0 / 304.8);

                        double rotation =
                            GetTextRotation(
                                doc,
                                tag,
                                activeView);

                        var options =
                            new TextNoteOptions(textType.Id)
                            {
                                HorizontalAlignment =
                                    HorizontalTextAlignment.Center,
                                VerticalAlignment =
                                    VerticalTextAlignment.Middle,
                                Rotation = rotation
                            };

                        TextNote textNote = TextNote.Create(
                            doc,
                            activeView.Id,
                            newPosition,
                            textValue,
                            options);

                        if (hasSnapshot)
                        {
                            snapshot.BackupTextTypeUniqueId =
                                textType.UniqueId;
                            snapshot.BackupTextTypeName =
                                textType.Name;
                            LinkedTagSnapshotStorage.Save(
                                textNote,
                                snapshot);
                            restorableCount++;
                        }
                        else
                        {
                            // Tag local hoặc link đang unloaded vẫn được
                            // chuyển thành text, nhưng không thể Restore.
                            plainTextCount++;
                        }

                        successCount++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add(
                            "Tag " + tag.Id + ": " + ex.Message);
                    }
                }

                transaction.Commit();
            }

            string result =
                "Đã chuyển thành công: " + successCount +
                "/" + tags.Count + " Tag.\n" +
                "• Text có dữ liệu để Check: " +
                restorableCount + "\n" +
                "• Text thường: " + plainTextCount;

            if (errors.Count > 0)
            {
                result += "\n\nBỏ qua / lỗi:\n• " +
                          string.Join("\n• ", errors.Take(15));

                if (errors.Count > 15)
                    result += "\n• ... và " +
                              (errors.Count - 15) + " lỗi khác.";
            }

            TaskDialog.Show("Tag To Text", result);
            return successCount > 0
                ? Result.Succeeded
                : Result.Failed;
        }

        /// <summary>
        /// Tạo tên TextNoteType từ category của tag:
        /// Wall Tag -> TsWall_符号;
        /// Structural Framing Tag -> TsBeam_符号;
        /// các category khác -> Ts{Category}_符号.
        /// </summary>
        private string GetTextTypeName(IndependentTag tag)
        {
            string tagKind = "Tag";

            try
            {
#if REVIT2025
                long categoryValue = tag.Category.Id.Value;
#else
                long categoryValue = tag.Category.Id.IntegerValue;
#endif
                string categoryName =
                    ((BuiltInCategory)categoryValue).ToString();

                if (categoryName.StartsWith(
                    "OST_",
                    StringComparison.Ordinal))
                {
                    categoryName = categoryName.Substring(4);
                }

                if (categoryName.EndsWith(
                    "Tags",
                    StringComparison.Ordinal))
                {
                    categoryName = categoryName.Substring(
                        0,
                        categoryName.Length - 4);
                }

                switch (categoryName)
                {
                    case "StructuralFraming":
                    case "BeamAnalytical":
                        tagKind = "Beam";
                        break;

                    case "StructuralColumn":
                    case "Column":
                    case "ColumnAnalytical":
                        tagKind = "Column";
                        break;

                    default:
                        string safeName = Regex.Replace(
                            categoryName,
                            @"[^A-Za-z0-9]",
                            string.Empty);

                        if (!string.IsNullOrWhiteSpace(safeName))
                            tagKind = safeName;
                        break;
                }
            }
            catch
            {
                // Category lạ dùng tên dự phòng TsTag_符号.
            }

            return "Ts" + tagKind + "_符号";
        }

        private TextNoteType GetOrCreateTextType(
            TextNoteType template,
            string typeName,
            IDictionary<string, TextNoteType> textTypes)
        {
            TextNoteType existing;
            if (textTypes.TryGetValue(typeName, out existing))
                return existing;

            TextNoteType created =
                template.Duplicate(typeName) as TextNoteType;

            if (created == null)
            {
                throw new InvalidOperationException(
                    "Không thể tạo Text Type '" + typeName + "'.");
            }

            ApplyStandardTextSettings(created);
            textTypes[typeName] = created;
            return created;
        }

        /// <summary>
        /// Setting theo type trong ảnh:
        /// Black, line weight 1, transparent, no border,
        /// offset 2.032 mm, no arrowhead, ＭＳ ゴシック 3 mm,
        /// tab 12 mm, width factor 0.8, không B/I/U.
        /// </summary>
        private void ApplyStandardTextSettings(TextNoteType textType)
        {
            SetInteger(textType, BuiltInParameter.TEXT_COLOR, 0);
            SetInteger(textType, BuiltInParameter.LINE_PEN, 1);
            SetInteger(
                textType,
                BuiltInParameter.TEXT_BACKGROUND,
                (int)TextElementBackground.TBGR_TRANSPARENT);
            SetInteger(
                textType,
                BuiltInParameter.TEXT_BOX_VISIBILITY,
                0);
            SetDouble(
                textType,
                BuiltInParameter.LEADER_OFFSET_SHEET,
                2.032 / 304.8);
            SetElementId(
                textType,
                BuiltInParameter.LEADER_ARROWHEAD,
                ElementId.InvalidElementId);
            SetString(
                textType,
                BuiltInParameter.TEXT_FONT,
                "ＭＳ ゴシック");
            SetDouble(
                textType,
                BuiltInParameter.TEXT_SIZE,
                3.0 / 304.8);
            SetDouble(
                textType,
                BuiltInParameter.TEXT_TAB_SIZE,
                12.0 / 304.8);
            SetInteger(
                textType,
                BuiltInParameter.TEXT_STYLE_BOLD,
                0);
            SetInteger(
                textType,
                BuiltInParameter.TEXT_STYLE_ITALIC,
                0);
            SetInteger(
                textType,
                BuiltInParameter.TEXT_STYLE_UNDERLINE,
                0);
            SetDouble(
                textType,
                BuiltInParameter.TEXT_WIDTH_SCALE,
                0.8);
        }

        private string GetTagText(IndependentTag tag)
        {
            return tag.TagText;
        }

        /// <summary>
        /// 195.0 / 195.00 -> 195; 195.5 vẫn giữ nguyên.
        /// Đồng thời chuẩn hóa line break cho TextNote.
        /// </summary>
        private string NormalizeTagText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            string normalized = text
                .Replace("\r\n", "\r")
                .Replace("\n", "\r");

            return Regex.Replace(
                normalized,
                @"(?<=\d)\.0+(?!\d)",
                string.Empty);
        }

        private double GetTextRotation(
            Document document,
            IndependentTag tag,
            View view)
        {
            double rotation = tag.RotationAngle;
            bool rotatesWithComponent =
                IsRotateWithComponent(
                    document,
                    tag);

            if (rotatesWithComponent &&
                Math.Abs(rotation) < 1e-9)
            {
                double componentAngle;
                if (TryGetTaggedCurveAngle(
                        document,
                        tag,
                        view,
                        out componentAngle))
                {
                    rotation = componentAngle;
                }
            }
            else if (!rotatesWithComponent &&
                     tag.TagOrientation ==
                     TagOrientation.Vertical &&
                     Math.Abs(rotation) < 1e-9)
            {
                rotation = Math.PI / 2.0;
            }

            return GetReadableRotation(rotation);
        }

        private bool IsRotateWithComponent(
            Document document,
            IndependentTag tag)
        {
            var tagType = document.GetElement(
                tag.GetTypeId()) as ElementType;

            Parameter parameter = tagType?.get_Parameter(
                BuiltInParameter
                    .FAMILY_ROTATE_WITH_COMPONENT);

            var symbol = tagType as FamilySymbol;
            if (parameter == null && symbol?.Family != null)
            {
                parameter = symbol.Family.get_Parameter(
                    BuiltInParameter
                        .FAMILY_ROTATE_WITH_COMPONENT);
            }

            return parameter != null &&
                   parameter.StorageType ==
                   StorageType.Integer &&
                   parameter.AsInteger() != 0;
        }

        private bool TryGetTaggedCurveAngle(
            Document hostDocument,
            IndependentTag tag,
            View view,
            out double angle)
        {
            angle = 0.0;

            try
            {
                Reference reference = tag
                    .GetTaggedReferences()
                    .FirstOrDefault();

                if (reference == null)
                    return false;

                Element element;
                Transform transform =
                    Transform.Identity;

                bool isLinked =
                    reference.LinkedElementId != null &&
                    reference.LinkedElementId !=
                    ElementId.InvalidElementId;

                if (isLinked)
                {
                    var link = hostDocument.GetElement(
                        reference.ElementId)
                        as RevitLinkInstance;
                    Document linkDocument =
                        link?.GetLinkDocument();

                    if (linkDocument == null)
                        return false;

                    element = linkDocument.GetElement(
                        reference.LinkedElementId);
                    transform =
                        link.GetTotalTransform() ??
                        Transform.Identity;
                }
                else
                {
                    element = hostDocument.GetElement(
                        reference.ElementId);
                }

                var locationCurve =
                    element?.Location as LocationCurve;

                if (locationCurve?.Curve == null)
                    return false;

                XYZ start = transform.OfPoint(
                    locationCurve.Curve.GetEndPoint(0));
                XYZ end = transform.OfPoint(
                    locationCurve.Curve.GetEndPoint(1));
                XYZ direction = end - start;

                double x = direction.DotProduct(
                    view.RightDirection);
                double y = direction.DotProduct(
                    view.UpDirection);

                if (Math.Sqrt(x * x + y * y) < 1e-9)
                    return false;

                angle = Math.Atan2(y, x);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private double GetReadableRotation(double rotation)
        {
            while (rotation > Math.PI)
                rotation -= 2.0 * Math.PI;

            while (rotation < -Math.PI)
                rotation += 2.0 * Math.PI;

            if (rotation > Math.PI / 2.0)
                rotation -= Math.PI;
            else if (rotation < -Math.PI / 2.0)
                rotation += Math.PI;

            return rotation;
        }

        private void SetInteger(
            Element element,
            BuiltInParameter parameterId,
            int value)
        {
            Parameter parameter = element.get_Parameter(parameterId);
            if (parameter != null &&
                !parameter.IsReadOnly &&
                parameter.StorageType == StorageType.Integer)
            {
                parameter.Set(value);
            }
        }

        private void SetDouble(
            Element element,
            BuiltInParameter parameterId,
            double value)
        {
            Parameter parameter = element.get_Parameter(parameterId);
            if (parameter != null &&
                !parameter.IsReadOnly &&
                parameter.StorageType == StorageType.Double)
            {
                parameter.Set(value);
            }
        }

        private void SetString(
            Element element,
            BuiltInParameter parameterId,
            string value)
        {
            Parameter parameter = element.get_Parameter(parameterId);
            if (parameter != null &&
                !parameter.IsReadOnly &&
                parameter.StorageType == StorageType.String)
            {
                parameter.Set(value);
            }
        }

        private void SetElementId(
            Element element,
            BuiltInParameter parameterId,
            ElementId value)
        {
            Parameter parameter = element.get_Parameter(parameterId);
            if (parameter != null &&
                !parameter.IsReadOnly &&
                parameter.StorageType == StorageType.ElementId)
            {
                parameter.Set(value);
            }
        }

        private sealed class TagSelectionFilter : ISelectionFilter
        {
            public bool AllowElement(Element element)
            {
                return element is IndependentTag;
            }

            public bool AllowReference(
                Reference reference,
                XYZ position)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Command công khai cho Ribbon và AddinManager/MicroTool.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class FreezeLinkedTagsCommand : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            return new ConvertTagToText().Execute(
                commandData,
                ref message,
                elements);
        }
    }
}
