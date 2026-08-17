using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ALADIN
{
    internal sealed class LinkedTagSnapshotData
    {
        public const int CurrentVersion = 3;

        public int Version { get; set; } = CurrentVersion;
        public string OriginalTagUniqueId { get; set; }
        public string TagTypeUniqueId { get; set; }
        public string TagFamilyName { get; set; }
        public string TagTypeName { get; set; }
        public string OwnerViewUniqueId { get; set; }
        public string SourceKind { get; set; }
        public string LinkInstanceUniqueId { get; set; }
        public string LinkInstanceName { get; set; }
        public string LinkDocumentTitle { get; set; }
        public string BoundGroupInstanceUniqueId { get; set; }
        public string BoundGroupTypeName { get; set; }
        public string LinkedElementUniqueId { get; set; }
        public long LinkedCategoryId { get; set; }
        public string StableParameterGuid { get; set; }
        public string StableParameterName { get; set; }
        public string StableParameterValue { get; set; }
        public string OriginalLinkedTypeName { get; set; }
        public string OriginalText { get; set; }
        public string BackupTextTypeUniqueId { get; set; }
        public string BackupTextTypeName { get; set; }
        public XYZ TagHeadPosition { get; set; }
        public double RotationAngle { get; set; }
        public int TagOrientation { get; set; }
        public bool HasLeader { get; set; }
        public int LeaderEndCondition { get; set; }
        public bool HasLeaderEnd { get; set; }
        public XYZ LeaderEnd { get; set; }
        public bool HasLeaderElbow { get; set; }
        public XYZ LeaderElbow { get; set; }
        public string GeometryKind { get; set; }
        public XYZ GeometryStart { get; set; }
        public XYZ GeometryEnd { get; set; }
        public XYZ GeometryCenter { get; set; }
        public double GeometryLength { get; set; }

        public string Serialize()
        {
            var values = new Dictionary<string, string>
            {
                ["Version"] = Version.ToString(CultureInfo.InvariantCulture),
                ["OriginalTagUniqueId"] = OriginalTagUniqueId,
                ["TagTypeUniqueId"] = TagTypeUniqueId,
                ["TagFamilyName"] = TagFamilyName,
                ["TagTypeName"] = TagTypeName,
                ["OwnerViewUniqueId"] = OwnerViewUniqueId,
                ["SourceKind"] = SourceKind,
                ["LinkInstanceUniqueId"] = LinkInstanceUniqueId,
                ["LinkInstanceName"] = LinkInstanceName,
                ["LinkDocumentTitle"] = LinkDocumentTitle,
                ["BoundGroupInstanceUniqueId"] =
                    BoundGroupInstanceUniqueId,
                ["BoundGroupTypeName"] = BoundGroupTypeName,
                ["LinkedElementUniqueId"] = LinkedElementUniqueId,
                ["LinkedCategoryId"] =
                    LinkedCategoryId.ToString(CultureInfo.InvariantCulture),
                ["StableParameterGuid"] = StableParameterGuid,
                ["StableParameterName"] = StableParameterName,
                ["StableParameterValue"] = StableParameterValue,
                ["OriginalLinkedTypeName"] = OriginalLinkedTypeName,
                ["OriginalText"] = OriginalText,
                ["BackupTextTypeUniqueId"] = BackupTextTypeUniqueId,
                ["BackupTextTypeName"] = BackupTextTypeName,
                ["TagHeadPosition"] = SerializePoint(TagHeadPosition),
                ["RotationAngle"] =
                    RotationAngle.ToString("R", CultureInfo.InvariantCulture),
                ["TagOrientation"] =
                    TagOrientation.ToString(CultureInfo.InvariantCulture),
                ["HasLeader"] = HasLeader ? "1" : "0",
                ["LeaderEndCondition"] =
                    LeaderEndCondition.ToString(CultureInfo.InvariantCulture),
                ["HasLeaderEnd"] = HasLeaderEnd ? "1" : "0",
                ["LeaderEnd"] = SerializePoint(LeaderEnd),
                ["HasLeaderElbow"] = HasLeaderElbow ? "1" : "0",
                ["LeaderElbow"] = SerializePoint(LeaderElbow),
                ["GeometryKind"] = GeometryKind,
                ["GeometryStart"] = SerializePoint(GeometryStart),
                ["GeometryEnd"] = SerializePoint(GeometryEnd),
                ["GeometryCenter"] = SerializePoint(GeometryCenter),
                ["GeometryLength"] =
                    GeometryLength.ToString("R", CultureInfo.InvariantCulture)
            };

            var lines = new List<string>();
            foreach (KeyValuePair<string, string> pair in values)
            {
                string encoded = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(pair.Value ?? string.Empty));
                lines.Add(pair.Key + "=" + encoded);
            }

            return string.Join("\n", lines);
        }

        public static bool TryDeserialize(
            string payload,
            out LinkedTagSnapshotData data)
        {
            data = null;
            if (string.IsNullOrWhiteSpace(payload))
                return false;

            try
            {
                var values = new Dictionary<string, string>(
                    StringComparer.Ordinal);

                foreach (string line in payload.Split(
                    new[] { '\n' },
                    StringSplitOptions.RemoveEmptyEntries))
                {
                    int separator = line.IndexOf('=');
                    if (separator <= 0)
                        continue;

                    string key = line.Substring(0, separator);
                    string encoded = line.Substring(separator + 1);
                    string value = Encoding.UTF8.GetString(
                        Convert.FromBase64String(encoded));
                    values[key] = value;
                }

                var result = new LinkedTagSnapshotData
                {
                    Version = ParseInt(values, "Version"),
                    OriginalTagUniqueId = Get(values, "OriginalTagUniqueId"),
                    TagTypeUniqueId = Get(values, "TagTypeUniqueId"),
                    TagFamilyName = Get(values, "TagFamilyName"),
                    TagTypeName = Get(values, "TagTypeName"),
                    OwnerViewUniqueId = Get(values, "OwnerViewUniqueId"),
                    SourceKind = Get(values, "SourceKind"),
                    LinkInstanceUniqueId = Get(values, "LinkInstanceUniqueId"),
                    LinkInstanceName = Get(values, "LinkInstanceName"),
                    LinkDocumentTitle = Get(values, "LinkDocumentTitle"),
                    BoundGroupInstanceUniqueId =
                        Get(values, "BoundGroupInstanceUniqueId"),
                    BoundGroupTypeName =
                        Get(values, "BoundGroupTypeName"),
                    LinkedElementUniqueId =
                        Get(values, "LinkedElementUniqueId"),
                    LinkedCategoryId =
                        ParseLong(values, "LinkedCategoryId"),
                    StableParameterGuid =
                        Get(values, "StableParameterGuid"),
                    StableParameterName =
                        Get(values, "StableParameterName"),
                    StableParameterValue =
                        Get(values, "StableParameterValue"),
                    OriginalLinkedTypeName =
                        Get(values, "OriginalLinkedTypeName"),
                    OriginalText = Get(values, "OriginalText"),
                    BackupTextTypeUniqueId =
                        Get(values, "BackupTextTypeUniqueId"),
                    BackupTextTypeName =
                        Get(values, "BackupTextTypeName"),
                    TagHeadPosition =
                        ParsePoint(Get(values, "TagHeadPosition")),
                    RotationAngle =
                        ParseDouble(values, "RotationAngle"),
                    TagOrientation =
                        ParseInt(values, "TagOrientation"),
                    HasLeader = Get(values, "HasLeader") == "1",
                    LeaderEndCondition =
                        ParseInt(values, "LeaderEndCondition"),
                    HasLeaderEnd = Get(values, "HasLeaderEnd") == "1",
                    LeaderEnd = ParsePoint(Get(values, "LeaderEnd")),
                    HasLeaderElbow =
                        Get(values, "HasLeaderElbow") == "1",
                    LeaderElbow =
                        ParsePoint(Get(values, "LeaderElbow")),
                    GeometryKind = Get(values, "GeometryKind"),
                    GeometryStart =
                        ParsePoint(Get(values, "GeometryStart")),
                    GeometryEnd =
                        ParsePoint(Get(values, "GeometryEnd")),
                    GeometryCenter =
                        ParsePoint(Get(values, "GeometryCenter")),
                    GeometryLength =
                        ParseDouble(values, "GeometryLength")
                };

                if (result.Version <= 0 ||
                    string.IsNullOrWhiteSpace(
                        result.OriginalTagUniqueId))
                {
                    return false;
                }

                data = result;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string SerializePoint(XYZ point)
        {
            if (point == null)
                return string.Empty;

            return string.Join(
                ";",
                point.X.ToString("R", CultureInfo.InvariantCulture),
                point.Y.ToString("R", CultureInfo.InvariantCulture),
                point.Z.ToString("R", CultureInfo.InvariantCulture));
        }

        private static XYZ ParsePoint(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string[] parts = value.Split(';');
            if (parts.Length != 3)
                return null;

            double x;
            double y;
            double z;

            if (!double.TryParse(
                    parts[0],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out x) ||
                !double.TryParse(
                    parts[1],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out y) ||
                !double.TryParse(
                    parts[2],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out z))
            {
                return null;
            }

            return new XYZ(x, y, z);
        }

        private static string Get(
            IDictionary<string, string> values,
            string key)
        {
            string value;
            return values.TryGetValue(key, out value)
                ? value
                : string.Empty;
        }

        private static int ParseInt(
            IDictionary<string, string> values,
            string key)
        {
            int result;
            return int.TryParse(
                Get(values, key),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out result)
                ? result
                : 0;
        }

        private static long ParseLong(
            IDictionary<string, string> values,
            string key)
        {
            long result;
            return long.TryParse(
                Get(values, key),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out result)
                ? result
                : 0;
        }

        private static double ParseDouble(
            IDictionary<string, string> values,
            string key)
        {
            double result;
            return double.TryParse(
                Get(values, key),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out result)
                ? result
                : 0;
        }
    }

    internal static class LinkedTagSnapshotStorage
    {
        // V2 uses Public write access so the same snapshot works when the
        // command is started from ALADIN's ribbon or from AddinManager.
        private static readonly Guid SnapshotSchemaGuid =
            new Guid("1A08A5B1-7C92-49BA-8205-CBDFF4124A4C");

        // Keep read compatibility with the first build, whose Vendor-level
        // write access prevented AddinManager/MicroTool from saving.
        private static readonly Guid LegacySnapshotSchemaGuid =
            new Guid("F039D744-5C50-4C38-B7BB-46851537D544");

        private const string PayloadFieldName = "Payload";

        public static void Save(
            Element element,
            LinkedTagSnapshotData data)
        {
            Schema schema = GetSchema(true);
            Field field = schema.GetField(PayloadFieldName);
            var entity = new Entity(schema);
            entity.Set<string>(field, data.Serialize());
            element.SetEntity(entity);
        }

        public static bool TryLoad(
            Element element,
            out LinkedTagSnapshotData data)
        {
            data = null;
            if (element == null)
                return false;

            if (TryLoadFromSchema(
                    element,
                    Schema.Lookup(SnapshotSchemaGuid),
                    out data))
            {
                return true;
            }

            return TryLoadFromSchema(
                element,
                Schema.Lookup(LegacySnapshotSchemaGuid),
                out data);
        }

        private static bool TryLoadFromSchema(
            Element element,
            Schema schema,
            out LinkedTagSnapshotData data)
        {
            data = null;
            if (schema == null)
                return false;

            try
            {
                Entity entity = element.GetEntity(schema);
                if (!entity.IsValid())
                    return false;

                string payload = entity.Get<string>(
                    schema.GetField(PayloadFieldName));

                return LinkedTagSnapshotData.TryDeserialize(
                    payload,
                    out data);
            }
            catch
            {
                return false;
            }
        }

        public static bool TryCapture(
            Document hostDocument,
            IndependentTag tag,
            out LinkedTagSnapshotData data,
            out string reason)
        {
            data = null;
            reason = string.Empty;

            try
            {
                IList<Reference> taggedReferences =
                    tag.GetTaggedReferences();

                Reference sourceReference =
                    taggedReferences.FirstOrDefault(
                        IsLinkedReference) ??
                    taggedReferences.FirstOrDefault(x =>
                        x != null &&
                        hostDocument.GetElement(
                            x.ElementId) != null);

                if (sourceReference == null)
                {
                    reason =
                        "Không tìm thấy phần tử được Tag.";
                    return false;
                }

                RevitLinkInstance linkInstance = null;
                Document sourceDocument = hostDocument;
                Element sourceElement = null;
                Group boundGroup = null;
                string sourceKind;

                if (IsLinkedReference(sourceReference))
                {
                    sourceKind = "RevitLink";
                    linkInstance = hostDocument.GetElement(
                        sourceReference.ElementId)
                        as RevitLinkInstance;

                    if (linkInstance == null)
                    {
                        reason =
                            "Không tìm thấy Revit Link Instance.";
                        return false;
                    }

                    sourceDocument =
                        linkInstance.GetLinkDocument();

                    if (sourceDocument == null)
                    {
                        reason =
                            "Revit Link đang Unloaded.";
                        return false;
                    }

                    sourceElement = sourceDocument.GetElement(
                        sourceReference.LinkedElementId);
                }
                else
                {
                    sourceKind = "BoundGroup";
                    sourceElement = hostDocument.GetElement(
                        sourceReference.ElementId);

                    if (sourceElement != null)
                    {
                        boundGroup = hostDocument.GetElement(
                            sourceElement.GroupId) as Group;
                    }

                    if (boundGroup == null)
                    {
                        reason =
                            "Tag local không tham chiếu phần tử " +
                            "nằm trong Bound Group.";
                        return false;
                    }
                }

                if (sourceElement == null)
                {
                    reason =
                        "Không tìm thấy phần tử được Tag.";
                    return false;
                }

                ElementType tagType = hostDocument.GetElement(
                    tag.GetTypeId()) as ElementType;
                var tagSymbol = tagType as FamilySymbol;
                View ownerView =
                    hostDocument.GetElement(tag.OwnerViewId) as View;

                var snapshot = new LinkedTagSnapshotData
                {
                    OriginalTagUniqueId = tag.UniqueId,
                    TagTypeUniqueId = tagType?.UniqueId,
                    TagFamilyName = tagSymbol?.Family?.Name ??
                                    tagType?.FamilyName,
                    TagTypeName = tagType?.Name,
                    OwnerViewUniqueId = ownerView?.UniqueId,
                    SourceKind = sourceKind,
                    LinkInstanceUniqueId =
                        linkInstance?.UniqueId,
                    LinkInstanceName =
                        linkInstance?.Name,
                    LinkDocumentTitle =
                        linkInstance != null
                            ? sourceDocument.Title
                            : null,
                    BoundGroupInstanceUniqueId =
                        boundGroup?.UniqueId,
                    BoundGroupTypeName =
                        GetGroupTypeName(
                            hostDocument,
                            boundGroup),
                    LinkedElementUniqueId =
                        sourceElement.UniqueId,
                    LinkedCategoryId = IdValue(
                        sourceElement.Category?.Id),
                    OriginalLinkedTypeName =
                        GetElementTypeDisplayName(
                            sourceDocument,
                            sourceElement),
                    OriginalText = tag.TagText,
                    TagHeadPosition = tag.TagHeadPosition,
                    RotationAngle = tag.RotationAngle,
                    TagOrientation = (int)tag.TagOrientation,
                    HasLeader = tag.HasLeader,
                    LeaderEndCondition =
                        tag.HasLeader
                            ? (int)tag.LeaderEndCondition
                            : 0
                };

                CaptureStableParameter(
                    sourceElement,
                    snapshot);
                CaptureGeometry(
                    linkInstance,
                    sourceElement,
                    snapshot);
                CaptureLeader(
                    tag,
                    sourceReference,
                    snapshot);

                data = snapshot;
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        public static long IdValue(ElementId id)
        {
            if (id == null || id == ElementId.InvalidElementId)
                return 0;

#if REVIT2025
            return id.Value;
#else
            return id.IntegerValue;
#endif
        }

        public static ElementId ToElementId(long value)
        {
#if REVIT2025
            return new ElementId(value);
#else
            return new ElementId((int)value);
#endif
        }

        public static string GetParameterText(Parameter parameter)
        {
            if (parameter == null)
                return string.Empty;

            try
            {
                if (parameter.StorageType == StorageType.String)
                    return parameter.AsString() ?? string.Empty;

                return parameter.AsValueString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        public static GeometrySignature GetGeometrySignature(
            RevitLinkInstance linkInstance,
            Element linkedElement)
        {
            if (linkedElement == null)
                return null;

            Transform linkTransform =
                linkInstance != null
                    ? linkInstance.GetTotalTransform() ??
                      Transform.Identity
                    : Transform.Identity;

            var locationCurve =
                linkedElement.Location as LocationCurve;

            if (locationCurve?.Curve != null)
            {
                XYZ start = linkTransform.OfPoint(
                    locationCurve.Curve.GetEndPoint(0));
                XYZ end = linkTransform.OfPoint(
                    locationCurve.Curve.GetEndPoint(1));

                SortEndpoints(ref start, ref end);

                return new GeometrySignature
                {
                    Kind = "Curve",
                    Start = start,
                    End = end,
                    Center = (start + end) * 0.5,
                    Length = start.DistanceTo(end)
                };
            }

            var locationPoint =
                linkedElement.Location as LocationPoint;

            if (locationPoint != null)
            {
                XYZ point = linkTransform.OfPoint(
                    locationPoint.Point);

                return new GeometrySignature
                {
                    Kind = "Point",
                    Center = point
                };
            }

            BoundingBoxXYZ box =
                linkedElement.get_BoundingBox(null);

            if (box == null)
                return null;

            XYZ center = GetWorldBoundingBoxCenter(
                linkTransform,
                box);

            return new GeometrySignature
            {
                Kind = "Box",
                Center = center
            };
        }

        private static Schema GetSchema(bool create)
        {
            Schema schema = Schema.Lookup(SnapshotSchemaGuid);
            if (schema != null || !create)
                return schema;

            var builder =
                new SchemaBuilder(SnapshotSchemaGuid);
            builder.SetSchemaName(
                "ALADIN_LinkedTagSnapshot");
            builder.SetDocumentation(
                "Stores baseline data used to check a TextNote " +
                "against an element in a Revit Link or Bound Group.");
            builder.SetReadAccessLevel(AccessLevel.Public);
            builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.AddSimpleField(
                PayloadFieldName,
                typeof(string));
            return builder.Finish();
        }

        private static bool IsLinkedReference(
            Reference reference)
        {
            return reference != null &&
                   reference.LinkedElementId != null &&
                   reference.LinkedElementId !=
                   ElementId.InvalidElementId;
        }

        private static string GetGroupTypeName(
            Document document,
            Group group)
        {
            if (document == null || group == null)
                return string.Empty;

            var groupType = document.GetElement(
                group.GetTypeId()) as GroupType;

            return groupType?.Name ?? group.Name;
        }

        private static void CaptureLeader(
            IndependentTag tag,
            Reference linkedReference,
            LinkedTagSnapshotData snapshot)
        {
            if (!tag.HasLeader)
                return;

            try
            {
                snapshot.LeaderEnd =
                    tag.GetLeaderEnd(linkedReference);
                snapshot.HasLeaderEnd =
                    snapshot.LeaderEnd != null;
            }
            catch
            {
                snapshot.HasLeaderEnd = false;
            }

            try
            {
                snapshot.HasLeaderElbow =
                    tag.HasLeaderElbow(linkedReference);

                if (snapshot.HasLeaderElbow)
                {
                    snapshot.LeaderElbow =
                        tag.GetLeaderElbow(linkedReference);
                }
            }
            catch
            {
                snapshot.HasLeaderElbow = false;
            }
        }

        private static void CaptureGeometry(
            RevitLinkInstance linkInstance,
            Element linkedElement,
            LinkedTagSnapshotData snapshot)
        {
            GeometrySignature signature =
                GetGeometrySignature(
                    linkInstance,
                    linkedElement);

            if (signature == null)
                return;

            snapshot.GeometryKind = signature.Kind;
            snapshot.GeometryStart = signature.Start;
            snapshot.GeometryEnd = signature.End;
            snapshot.GeometryCenter = signature.Center;
            snapshot.GeometryLength = signature.Length;
        }

        private static void CaptureStableParameter(
            Element linkedElement,
            LinkedTagSnapshotData snapshot)
        {
            string[] preferredNames =
            {
                "ALADIN_GUID",
                "ALADIN_ID",
                "ExternalId",
                "External ID",
                "GUID"
            };

            foreach (string name in preferredNames)
            {
                Parameter parameter =
                    linkedElement.LookupParameter(name);
                string value = GetParameterText(parameter);

                if (string.IsNullOrWhiteSpace(value))
                    continue;

                snapshot.StableParameterName = name;
                snapshot.StableParameterValue = value;

                try
                {
                    if (parameter.IsShared)
                    {
                        snapshot.StableParameterGuid =
                            parameter.GUID.ToString("D");
                    }
                }
                catch
                {
                    // Parameter thường: matching theo tên.
                }

                return;
            }

            Parameter mark = linkedElement.get_Parameter(
                BuiltInParameter.ALL_MODEL_MARK);
            string markValue = GetParameterText(mark);

            if (!string.IsNullOrWhiteSpace(markValue))
            {
                snapshot.StableParameterName = "__MARK__";
                snapshot.StableParameterValue = markValue;
            }
        }

        internal static string GetElementTypeDisplayName(
            Document document,
            Element element)
        {
            ElementType type = document.GetElement(
                element.GetTypeId()) as ElementType;

            if (type == null)
                return string.Empty;

            return (type.FamilyName ?? string.Empty) +
                   " : " +
                   (type.Name ?? string.Empty);
        }

        private static XYZ GetWorldBoundingBoxCenter(
            Transform linkTransform,
            BoundingBoxXYZ box)
        {
            Transform boxTransform =
                box.Transform ?? Transform.Identity;
            XYZ min = null;
            XYZ max = null;

            for (int x = 0; x <= 1; x++)
            {
                for (int y = 0; y <= 1; y++)
                {
                    for (int z = 0; z <= 1; z++)
                    {
                        XYZ local = new XYZ(
                            x == 0 ? box.Min.X : box.Max.X,
                            y == 0 ? box.Min.Y : box.Max.Y,
                            z == 0 ? box.Min.Z : box.Max.Z);

                        XYZ point = linkTransform.OfPoint(
                            boxTransform.OfPoint(local));

                        if (min == null)
                        {
                            min = point;
                            max = point;
                        }
                        else
                        {
                            min = new XYZ(
                                Math.Min(min.X, point.X),
                                Math.Min(min.Y, point.Y),
                                Math.Min(min.Z, point.Z));
                            max = new XYZ(
                                Math.Max(max.X, point.X),
                                Math.Max(max.Y, point.Y),
                                Math.Max(max.Z, point.Z));
                        }
                    }
                }
            }

            return (min + max) * 0.5;
        }

        private static void SortEndpoints(
            ref XYZ first,
            ref XYZ second)
        {
            bool swap =
                first.X > second.X ||
                (Math.Abs(first.X - second.X) < 1e-9 &&
                 first.Y > second.Y) ||
                (Math.Abs(first.X - second.X) < 1e-9 &&
                 Math.Abs(first.Y - second.Y) < 1e-9 &&
                 first.Z > second.Z);

            if (!swap)
                return;

            XYZ temporary = first;
            first = second;
            second = temporary;
        }
    }

    internal sealed class GeometrySignature
    {
        public string Kind { get; set; }
        public XYZ Start { get; set; }
        public XYZ End { get; set; }
        public XYZ Center { get; set; }
        public double Length { get; set; }
    }
}
