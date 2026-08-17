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
    internal class RestoreLinkedTagsCommand : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDoc =
                commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;

            List<TextNote> backups = uiDoc.Selection
                .GetElementIds()
                .Select(doc.GetElement)
                .OfType<TextNote>()
                .Where(HasSnapshot)
                .GroupBy(x => x.Id)
                .Select(x => x.First())
                .ToList();

            if (backups.Count == 0)
            {
                try
                {
                    IList<Reference> picked =
                        uiDoc.Selection.PickObjects(
                            ObjectType.Element,
                            new SnapshotTextSelectionFilter(),
                            "Chọn các Text backup cần Restore Tag → Finish");

                    backups = picked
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

            if (backups.Count == 0)
            {
                TaskDialog.Show(
                    "Restore Linked Tags",
                    "Không có Text backup do ALADIN tạo được chọn.");
                return Result.Cancelled;
            }

            var matcher = new LinkedTagMatcher(doc);
            int restoredCount = 0;
            int existingTagCount = 0;
            var unresolvedIds = new List<ElementId>();
            var details = new List<string>();

            using (Transaction transaction =
                   new Transaction(doc, "Restore Linked Tags"))
            {
                transaction.Start();

                foreach (TextNote backup in backups)
                {
                    LinkedTagSnapshotData snapshot;
                    if (!LinkedTagSnapshotStorage.TryLoad(
                        backup,
                        out snapshot))
                    {
                        unresolvedIds.Add(backup.Id);
                        details.Add(
                            "Text " + backup.Id +
                            ": metadata không hợp lệ.");
                        continue;
                    }

                    // Nếu tag gốc vẫn còn và không orphaned thì nó đã là
                    // tag động. Chỉ cần bỏ Text backup.
                    IndependentTag originalTag =
                        doc.GetElement(
                            snapshot.OriginalTagUniqueId)
                        as IndependentTag;

                    if (originalTag != null &&
                        !originalTag.IsOrphaned)
                    {
                        doc.Delete(backup.Id);
                        existingTagCount++;
                        continue;
                    }

                    LinkedElementMatch match =
                        matcher.Find(snapshot);

                    if (match == null)
                    {
                        unresolvedIds.Add(backup.Id);
                        details.Add(
                            "Text " + backup.Id + ": " +
                            matcher.LastReason);
                        continue;
                    }

                    using (var itemTransaction =
                           new SubTransaction(doc))
                    {
                        try
                        {
                            itemTransaction.Start();

                            IndependentTag restoredTag =
                                CreateTag(
                                    doc,
                                    backup,
                                    snapshot,
                                    match);

                            if (restoredTag == null)
                            {
                                throw new InvalidOperationException(
                                    "Revit không tạo được Tag.");
                            }

                            // Chỉ xóa tag orphan và Text backup sau khi
                            // tag mới đã được tạo thành công.
                            if (originalTag != null)
                                doc.Delete(originalTag.Id);

                            doc.Delete(backup.Id);
                            itemTransaction.Commit();
                            restoredCount++;
                        }
                        catch (Exception ex)
                        {
                            if (itemTransaction.HasStarted())
                                itemTransaction.RollBack();

                            unresolvedIds.Add(backup.Id);
                            details.Add(
                                "Text " + backup.Id + ": " +
                                ex.Message);
                        }
                    }
                }

                transaction.Commit();
            }

            if (unresolvedIds.Count > 0)
            {
                uiDoc.Selection.SetElementIds(unresolvedIds);
            }

            string result =
                "Đã xử lý: " + backups.Count + " Text backup.\n\n" +
                "• Tạo lại Tag: " + restoredCount + "\n" +
                "• Tag gốc vẫn hợp lệ: " + existingTagCount + "\n" +
                "• Chưa khôi phục, vẫn giữ Text: " +
                unresolvedIds.Count;

            if (details.Count > 0)
            {
                result += "\n\nChi tiết:\n• " +
                          string.Join(
                              "\n• ",
                              details.Take(15));

                if (details.Count > 15)
                {
                    result += "\n• ... và " +
                              (details.Count - 15) +
                              " trường hợp khác.";
                }
            }

            TaskDialog.Show("Restore Linked Tags", result);

            return restoredCount + existingTagCount > 0
                ? Result.Succeeded
                : Result.Failed;
        }

        private static bool HasSnapshot(TextNote text)
        {
            LinkedTagSnapshotData ignored;
            return LinkedTagSnapshotStorage.TryLoad(
                text,
                out ignored);
        }

        private static IndependentTag CreateTag(
            Document doc,
            TextNote backup,
            LinkedTagSnapshotData snapshot,
            LinkedElementMatch match)
        {
            FamilySymbol tagType =
                FindTagType(doc, snapshot);

            if (tagType == null)
            {
                throw new InvalidOperationException(
                    "Không tìm thấy Tag Type '" +
                    snapshot.TagFamilyName + " : " +
                    snapshot.TagTypeName + "'.");
            }

            View ownerView =
                doc.GetElement(backup.OwnerViewId) as View;

            if (ownerView == null &&
                !string.IsNullOrWhiteSpace(
                    snapshot.OwnerViewUniqueId))
            {
                ownerView = doc.GetElement(
                    snapshot.OwnerViewUniqueId) as View;
            }

            if (ownerView == null || ownerView.IsTemplate)
            {
                throw new InvalidOperationException(
                    "Không tìm thấy View gốc của Tag.");
            }

            Reference linkedReference =
                new Reference(match.LinkedElement)
                    .CreateLinkReference(match.LinkInstance);

            TagOrientation orientation =
                Enum.IsDefined(
                    typeof(TagOrientation),
                    snapshot.TagOrientation)
                    ? (TagOrientation)snapshot.TagOrientation
                    : TagOrientation.Horizontal;

            XYZ createPoint =
                snapshot.HasLeader &&
                snapshot.HasLeaderEnd &&
                snapshot.LeaderEnd != null
                    ? snapshot.LeaderEnd
                    : snapshot.TagHeadPosition;

            if (createPoint == null)
                createPoint = backup.Coord;

            IndependentTag tag = IndependentTag.Create(
                doc,
                tagType.Id,
                ownerView.Id,
                linkedReference,
                snapshot.HasLeader,
                orientation,
                createPoint);

            if (snapshot.TagHeadPosition != null)
                tag.TagHeadPosition = snapshot.TagHeadPosition;

            tag.TagOrientation = orientation;

            try
            {
                tag.RotationAngle = snapshot.RotationAngle;
            }
            catch
            {
                // Một số orientation không cho đặt rotation.
            }

            RestoreLeader(tag, snapshot);
            return tag;
        }

        private static void RestoreLeader(
            IndependentTag tag,
            LinkedTagSnapshotData snapshot)
        {
            if (!snapshot.HasLeader || !tag.HasLeader)
                return;

            Reference reference =
                tag.GetTaggedReferences().FirstOrDefault();

            if (reference == null)
                return;

            LeaderEndCondition condition =
                Enum.IsDefined(
                    typeof(LeaderEndCondition),
                    snapshot.LeaderEndCondition)
                    ? (LeaderEndCondition)
                        snapshot.LeaderEndCondition
                    : tag.LeaderEndCondition;

            try
            {
                if (tag.CanLeaderEndConditionBeAssigned(
                    condition))
                {
                    tag.LeaderEndCondition = condition;
                }
            }
            catch
            {
                // Giữ condition mặc định nếu family không hỗ trợ.
            }

            if (snapshot.HasLeaderEnd &&
                snapshot.LeaderEnd != null)
            {
                try
                {
                    tag.SetLeaderEnd(
                        reference,
                        snapshot.LeaderEnd);
                }
                catch
                {
                    // Attached leader không cho đặt end thủ công.
                }
            }

            if (snapshot.HasLeaderElbow &&
                snapshot.LeaderElbow != null)
            {
                try
                {
                    tag.SetLeaderElbow(
                        reference,
                        snapshot.LeaderElbow);
                }
                catch
                {
                    // Leader thẳng hoặc family không hỗ trợ elbow.
                }
            }
        }

        private static FamilySymbol FindTagType(
            Document doc,
            LinkedTagSnapshotData snapshot)
        {
            if (!string.IsNullOrWhiteSpace(
                snapshot.TagTypeUniqueId))
            {
                var byUniqueId = doc.GetElement(
                    snapshot.TagTypeUniqueId) as FamilySymbol;

                if (byUniqueId != null)
                    return byUniqueId;
            }

            return new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(x =>
                    string.Equals(
                        x.Family?.Name,
                        snapshot.TagFamilyName,
                        StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(
                        x.Name,
                        snapshot.TagTypeName,
                        StringComparison.OrdinalIgnoreCase));
        }

        private sealed class SnapshotTextSelectionFilter
            : ISelectionFilter
        {
            public bool AllowElement(Element element)
            {
                var text = element as TextNote;
                return text != null && HasSnapshot(text);
            }

            public bool AllowReference(
                Reference reference,
                XYZ position)
            {
                return true;
            }
        }
    }

    internal sealed class LinkedElementMatch
    {
        public RevitLinkInstance LinkInstance { get; set; }
        public Element LinkedElement { get; set; }
        public string MatchMethod { get; set; }
    }

    internal sealed class LinkedTagMatcher
    {
        private const double GeometryTolerance =
            20.0 / 304.8; // 20 mm

        private const double AmbiguityTolerance =
            2.0 / 304.8; // 2 mm

        private readonly Document _hostDocument;
        private readonly List<RevitLinkInstance> _loadedLinks;
        private readonly Dictionary<string, List<Element>>
            _elementCache =
                new Dictionary<string, List<Element>>();

        public string LastReason { get; private set; }

        public LinkedTagMatcher(Document hostDocument)
        {
            _hostDocument = hostDocument;
            _loadedLinks =
                new FilteredElementCollector(hostDocument)
                    .OfClass(typeof(RevitLinkInstance))
                    .Cast<RevitLinkInstance>()
                    .Where(x => x.GetLinkDocument() != null)
                    .ToList();
        }

        public LinkedElementMatch Find(
            LinkedTagSnapshotData snapshot)
        {
            LastReason = string.Empty;

            List<RevitLinkInstance> links =
                GetCandidateLinks(snapshot);

            if (links.Count == 0)
            {
                LastReason =
                    "Không tìm thấy Revit Link đang Loaded.";
                return null;
            }

            // 1. Cùng Link Instance + cùng UniqueId.
            RevitLinkInstance exactLink = links.FirstOrDefault(
                x => string.Equals(
                    x.UniqueId,
                    snapshot.LinkInstanceUniqueId,
                    StringComparison.Ordinal));

            if (exactLink != null &&
                !string.IsNullOrWhiteSpace(
                    snapshot.LinkedElementUniqueId))
            {
                Element byUniqueId = exactLink
                    .GetLinkDocument()
                    .GetElement(snapshot.LinkedElementUniqueId);

                if (IsCorrectCategory(
                    byUniqueId,
                    snapshot.LinkedCategoryId))
                {
                    return CreateResult(
                        exactLink,
                        byUniqueId,
                        "UniqueId");
                }
            }

            // Nếu Link Instance bị tạo lại nhưng linked document vẫn giữ
            // UniqueId, chọn instance đúng bằng hình học.
            var uniqueIdCandidates =
                new List<MatchCandidate>();

            if (!string.IsNullOrWhiteSpace(
                snapshot.LinkedElementUniqueId))
            {
                foreach (RevitLinkInstance link in links)
                {
                    Element element = link
                        .GetLinkDocument()
                        .GetElement(snapshot.LinkedElementUniqueId);

                    if (IsCorrectCategory(
                        element,
                        snapshot.LinkedCategoryId))
                    {
                        uniqueIdCandidates.Add(
                            new MatchCandidate(link, element));
                    }
                }
            }

            if (uniqueIdCandidates.Count == 1)
            {
                return CreateResult(
                    uniqueIdCandidates[0].Link,
                    uniqueIdCandidates[0].Element,
                    "UniqueId + Link mới");
            }

            if (uniqueIdCandidates.Count > 1)
            {
                LinkedElementMatch uniqueGeometry =
                    ChooseByGeometry(
                        uniqueIdCandidates,
                        snapshot,
                        "UniqueId + Geometry");

                if (uniqueGeometry != null)
                    return uniqueGeometry;
            }

            // 2. Shared parameter/Mark ổn định.
            var allCandidates =
                GetAllCandidates(
                    links,
                    snapshot.LinkedCategoryId);

            if (!string.IsNullOrWhiteSpace(
                    snapshot.StableParameterValue))
            {
                List<MatchCandidate> stableCandidates =
                    allCandidates
                        .Where(x =>
                            string.Equals(
                                GetStableValue(
                                    x.Element,
                                    snapshot),
                                snapshot.StableParameterValue,
                                StringComparison.Ordinal))
                        .ToList();

                if (stableCandidates.Count == 1)
                {
                    return CreateResult(
                        stableCandidates[0].Link,
                        stableCandidates[0].Element,
                        "Stable Parameter");
                }

                if (stableCandidates.Count > 1)
                {
                    LinkedElementMatch stableGeometry =
                        ChooseByGeometry(
                            stableCandidates,
                            snapshot,
                            "Stable Parameter + Geometry");

                    if (stableGeometry != null)
                        return stableGeometry;

                    LastReason =
                        "Có nhiều phần tử trùng Stable ID/Mark.";
                    return null;
                }
            }

            // 3. Geometry trong shared/host coordinates, không dùng Type.
            LinkedElementMatch geometryMatch =
                ChooseByGeometry(
                    allCandidates,
                    snapshot,
                    "Geometry");

            if (geometryMatch != null)
                return geometryMatch;

            if (string.IsNullOrWhiteSpace(LastReason))
            {
                LastReason =
                    "Không tìm thấy phần tử cùng vị trí trong link mới.";
            }

            return null;
        }

        private List<RevitLinkInstance> GetCandidateLinks(
            LinkedTagSnapshotData snapshot)
        {
            var result = new List<RevitLinkInstance>();
            var ids = new HashSet<long>();

            Action<RevitLinkInstance> add = link =>
            {
                if (link == null)
                    return;

                long id =
                    LinkedTagSnapshotStorage.IdValue(link.Id);
                if (ids.Add(id))
                    result.Add(link);
            };

            add(_loadedLinks.FirstOrDefault(x =>
                string.Equals(
                    x.UniqueId,
                    snapshot.LinkInstanceUniqueId,
                    StringComparison.Ordinal)));

            foreach (RevitLinkInstance link in _loadedLinks)
            {
                Document linkDocument =
                    link.GetLinkDocument();

                if (string.Equals(
                        link.Name,
                        snapshot.LinkInstanceName,
                        StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(
                        linkDocument?.Title,
                        snapshot.LinkDocumentTitle,
                        StringComparison.OrdinalIgnoreCase))
                {
                    add(link);
                }
            }

            // Chỉ mở rộng sang tất cả link khi không còn nhận diện được
            // instance/tên file gốc; geometry và kiểm tra ambiguity sẽ quyết định.
            if (result.Count == 0)
            {
                foreach (RevitLinkInstance link in _loadedLinks)
                    add(link);
            }

            return result;
        }

        private List<MatchCandidate> GetAllCandidates(
            IEnumerable<RevitLinkInstance> links,
            long categoryId)
        {
            var result = new List<MatchCandidate>();

            foreach (RevitLinkInstance link in links)
            {
                foreach (Element element in GetElements(
                    link,
                    categoryId))
                {
                    result.Add(
                        new MatchCandidate(link, element));
                }
            }

            return result;
        }

        private List<Element> GetElements(
            RevitLinkInstance link,
            long categoryId)
        {
            string key =
                LinkedTagSnapshotStorage.IdValue(link.Id) +
                "|" + categoryId;

            List<Element> cached;
            if (_elementCache.TryGetValue(key, out cached))
                return cached;

            Document linkDocument =
                link.GetLinkDocument();

            if (linkDocument == null)
                return new List<Element>();

            try
            {
                var categoryFilter =
                    new ElementCategoryFilter(
                        LinkedTagSnapshotStorage.ToElementId(
                            categoryId));

                cached =
                    new FilteredElementCollector(linkDocument)
                        .WhereElementIsNotElementType()
                        .WherePasses(categoryFilter)
                        .ToElements()
                        .ToList();
            }
            catch
            {
                cached =
                    new FilteredElementCollector(linkDocument)
                        .WhereElementIsNotElementType()
                        .Where(x =>
                            LinkedTagSnapshotStorage.IdValue(
                                x.Category?.Id) ==
                            categoryId)
                        .ToList();
            }

            _elementCache[key] = cached;
            return cached;
        }

        private LinkedElementMatch ChooseByGeometry(
            IList<MatchCandidate> candidates,
            LinkedTagSnapshotData snapshot,
            string method)
        {
            if (candidates.Count == 0 ||
                string.IsNullOrWhiteSpace(
                    snapshot.GeometryKind))
            {
                return null;
            }

            var scored = candidates
                .Select(x => new
                {
                    Candidate = x,
                    Score = GeometryScore(x, snapshot)
                })
                .Where(x =>
                    !double.IsInfinity(x.Score) &&
                    !double.IsNaN(x.Score))
                .OrderBy(x => x.Score)
                .ToList();

            if (scored.Count == 0 ||
                scored[0].Score > GeometryTolerance)
            {
                return null;
            }

            if (scored.Count > 1 &&
                scored[1].Score <= GeometryTolerance &&
                Math.Abs(
                    scored[1].Score -
                    scored[0].Score) <=
                AmbiguityTolerance)
            {
                LastReason =
                    "Có nhiều phần tử trùng/khớp cùng vị trí.";
                return null;
            }

            return CreateResult(
                scored[0].Candidate.Link,
                scored[0].Candidate.Element,
                method);
        }

        private double GeometryScore(
            MatchCandidate candidate,
            LinkedTagSnapshotData snapshot)
        {
            GeometrySignature current =
                LinkedTagSnapshotStorage.GetGeometrySignature(
                    candidate.Link,
                    candidate.Element);

            if (current == null ||
                !string.Equals(
                    current.Kind,
                    snapshot.GeometryKind,
                    StringComparison.Ordinal))
            {
                return double.PositiveInfinity;
            }

            if (current.Kind == "Curve")
            {
                if (current.Start == null ||
                    current.End == null ||
                    snapshot.GeometryStart == null ||
                    snapshot.GeometryEnd == null)
                {
                    return double.PositiveInfinity;
                }

                double direct = Math.Max(
                    current.Start.DistanceTo(
                        snapshot.GeometryStart),
                    current.End.DistanceTo(
                        snapshot.GeometryEnd));

                double reverse = Math.Max(
                    current.Start.DistanceTo(
                        snapshot.GeometryEnd),
                    current.End.DistanceTo(
                        snapshot.GeometryStart));

                double endpointScore =
                    Math.Min(direct, reverse);
                double lengthDifference = Math.Abs(
                    current.Length -
                    snapshot.GeometryLength);

                return Math.Max(
                    endpointScore,
                    lengthDifference);
            }

            if (current.Center == null ||
                snapshot.GeometryCenter == null)
            {
                return double.PositiveInfinity;
            }

            return current.Center.DistanceTo(
                snapshot.GeometryCenter);
        }

        private static string GetStableValue(
            Element element,
            LinkedTagSnapshotData snapshot)
        {
            Parameter parameter = null;

            Guid parameterGuid;
            if (!string.IsNullOrWhiteSpace(
                    snapshot.StableParameterGuid) &&
                Guid.TryParse(
                    snapshot.StableParameterGuid,
                    out parameterGuid))
            {
                parameter = element.get_Parameter(
                    parameterGuid);
            }

            if (parameter == null)
            {
                if (snapshot.StableParameterName ==
                    "__MARK__")
                {
                    parameter = element.get_Parameter(
                        BuiltInParameter.ALL_MODEL_MARK);
                }
                else if (!string.IsNullOrWhiteSpace(
                    snapshot.StableParameterName))
                {
                    parameter = element.LookupParameter(
                        snapshot.StableParameterName);
                }
            }

            return LinkedTagSnapshotStorage
                .GetParameterText(parameter);
        }

        private static bool IsCorrectCategory(
            Element element,
            long categoryId)
        {
            return element != null &&
                   LinkedTagSnapshotStorage.IdValue(
                       element.Category?.Id) ==
                   categoryId;
        }

        private static LinkedElementMatch CreateResult(
            RevitLinkInstance link,
            Element element,
            string method)
        {
            return new LinkedElementMatch
            {
                LinkInstance = link,
                LinkedElement = element,
                MatchMethod = method
            };
        }

        private sealed class MatchCandidate
        {
            public RevitLinkInstance Link { get; }
            public Element Element { get; }

            public MatchCandidate(
                RevitLinkInstance link,
                Element element)
            {
                Link = link;
                Element = element;
            }
        }
    }
}
