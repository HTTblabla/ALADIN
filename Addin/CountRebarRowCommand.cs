using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using TaskDialog = Autodesk.Revit.UI.TaskDialog;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class CountRebarRowCommand : IExternalCommand
    {
        private const double GeometryTolerance = 0.00328084*3; // 3 mm in feet
        private const string CountParameterName = "count";

        // --- Tham số gom nhóm đồng trục (port từ SelectCoaxialRebars.cs) ---
        private const double CoaxialToleranceFeet = 5.0 / 304.8;  // 5 mm — khoảng cách 2 trục
        private const double CoaxialAngleTolerance = 0.001;       // ~0.06° — song song
        private const double MinSegmentLen = 1.0 / 304.8;         // 1 mm — lọc nhiễu
        private const double HookInLapTol = 5.0 / 304.8;          // 5 mm — hook coi như "nằm trong đoạn lap"

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uiDocument = commandData.Application.ActiveUIDocument;
            Document document = uiDocument.Document;

            // ----------------------------------------------------------------
            // Bước 1: Chọn chế độ lấy rebar
            // ----------------------------------------------------------------
            SelectionModeDialog modeDialog = new SelectionModeDialog();
            if (modeDialog.ShowDialog() != DialogResult.OK)
                return Result.Cancelled;

            List<Rebar> allRebars;
            if (modeDialog.UseByView)
                allRebars = CollectRebarsByView(document);
            else
                allRebars = CollectTargetRebars(document, uiDocument);

            if (allRebars.Count == 0)
            {
                string hint = modeDialog.UseByView
                    ? "Không tìm thấy rebar nào trong view hiện tại."
                    : "Select one or more rebar elements before running Count Rebar Row.";
                TaskDialog.Show("ALADIN", hint);
                return Result.Cancelled;
            }

            List<DiameterEntry> availableDiameters = GetAvailableDiameters(document, allRebars);

            RebarRoleDialog dialog = new RebarRoleDialog(availableDiameters);
            if (dialog.ShowDialog() != DialogResult.OK)
                return Result.Cancelled;

            HashSet<string> excludeKeys = dialog.ExcludeDiameterKeys;
            HashSet<string> supportKeys = dialog.SupportDiameterKeys;

            List<Rebar> mainRebars = new List<Rebar>();
            List<Rebar> supportRebars = new List<Rebar>();

            foreach (Rebar rebar in allRebars)
            {
                string dKey = GetDiameterKey(rebar);
                if (excludeKeys.Contains(dKey)) continue;
                if (supportKeys.Contains(dKey)) supportRebars.Add(rebar);
                else mainRebars.Add(rebar);
            }

            // --- Main rebar ---
            // Gom các cây liên tục (đồng trục + lap) thành chuỗi, rồi tính chữ ký cho
            // cả chuỗi. Một cây chỉ được đếm chung với cây khác khi CẢ CHUỖI giống nhau.
            Dictionary<ElementId, string> mainChainSignatures = BuildMainChainSignatures(mainRebars);
            List<RebarDescriptor> mainDescriptors = BuildMainDescriptors(mainRebars, mainChainSignatures);
            Dictionary<string, int> mainCounts = mainDescriptors
                .GroupBy(x => x.RowKey)
                .ToDictionary(g => g.Key, g => g.Count());

            // --- Support rebar ---
            List<RebarDescriptor> supportDescriptors = BuildSupportDescriptors(supportRebars);
            Dictionary<string, int> supportCounts = supportDescriptors
                .GroupBy(x => x.RowKey)
                .ToDictionary(g => g.Key, g => g.Count());

            int updatedCount = 0;
            int skippedCount = 0;

            using (Transaction transaction = new Transaction(document, "ALADIN - Count rebar rows"))
            {
                transaction.Start();

                foreach (RebarDescriptor descriptor in mainDescriptors)
                {
                    if (!mainCounts.TryGetValue(descriptor.RowKey, out int count))
                    { skippedCount++; continue; }
                    if (TryWriteCount(descriptor.Rebar, count)) updatedCount++;
                    else skippedCount++;
                }

                foreach (RebarDescriptor descriptor in supportDescriptors)
                {
                    if (!supportCounts.TryGetValue(descriptor.RowKey, out int count))
                    { skippedCount++; continue; }
                    if (TryWriteCount(descriptor.Rebar, count)) updatedCount++;
                    else skippedCount++;
                }

                transaction.Commit();
            }

            TaskDialog.Show("ALADIN",
                $"Updated parameter '{CountParameterName}' for {updatedCount} rebar(s)." +
                $"\nMain rebar groups: {mainCounts.Count}" +
                $"\nSupport bar groups: {supportCounts.Count}" +
                (skippedCount > 0 ? $"\nSkipped {skippedCount} rebar(s)." : string.Empty));

            // --- Build debug entries ---
            List<RebarDebugEntry> mainDebugEntries = new List<RebarDebugEntry>();
            foreach (RebarDescriptor d in mainDescriptors)
            {
                mainCounts.TryGetValue(d.RowKey, out int cnt);
                mainDebugEntries.Add(new RebarDebugEntry
                {
                    RebarNumber = GetRebarNumber(d.Rebar),
                    ElementId = d.Rebar.Id.IntegerValue.ToString(),
                    RowKey = d.RowKey,
                    MinLocalX = Math.Round(d.MinLocalX * 304.8, 1).ToString("F1") + " mm",
                    MaxLocalX = Math.Round(d.MaxLocalX * 304.8, 1).ToString("F1") + " mm",
                    StartXYZ = FormatXYZ(d.StartXYZ),
                    EndXYZ = FormatXYZ(d.EndXYZ),
                    Count = cnt
                });
            }

            List<RebarDebugEntry> supportDebugEntries = new List<RebarDebugEntry>();
            foreach (RebarDescriptor d in supportDescriptors)
            {
                supportCounts.TryGetValue(d.RowKey, out int cnt);
                supportDebugEntries.Add(new RebarDebugEntry
                {
                    RebarNumber = GetRebarNumber(d.Rebar),
                    ElementId = d.Rebar.Id.IntegerValue.ToString(),
                    RowKey = d.RowKey,
                    MinLocalX = Math.Round(d.MinLocalX * 304.8, 1).ToString("F1") + " mm",
                    MaxLocalX = Math.Round(d.MaxLocalX * 304.8, 1).ToString("F1") + " mm",
                    StartXYZ = FormatXYZ(d.StartXYZ),
                    EndXYZ = FormatXYZ(d.EndXYZ),
                    Count = cnt
                });
            }

            if (mainDebugEntries.Count > 0 || supportDebugEntries.Count > 0)
            {
                RebarDebugDialog debugDialog = new RebarDebugDialog(mainDebugEntries, supportDebugEntries);
                debugDialog.ShowDialog();
            }

            return updatedCount > 0 ? Result.Succeeded : Result.Cancelled;
        }

        private static string FormatXYZ(XYZ pt)
        {
            if (pt == null) return "-";
            return $"({Math.Round(pt.X * 304.8, 0)}, {Math.Round(pt.Y * 304.8, 0)}, {Math.Round(pt.Z * 304.8, 0)})";
        }

        private static List<Rebar> CollectRebarsByView(Document document)
        {
            Autodesk.Revit.DB.View activeView = document.ActiveView;
            FilteredElementCollector collector = new FilteredElementCollector(document, activeView.Id);
            return collector
                .OfClass(typeof(Rebar))
                .Cast<Rebar>()
                .ToList();
        }

        private static List<DiameterEntry> GetAvailableDiameters(Document document, IEnumerable<Rebar> rebars)
        {
            Dictionary<string, DiameterEntry> map = new Dictionary<string, DiameterEntry>();
            foreach (Rebar rebar in rebars)
            {
                string key = GetDiameterKey(rebar);
                string label = GetDiameterLabel(document, rebar);
                if (!string.IsNullOrWhiteSpace(key) && !map.ContainsKey(key))
                    map[key] = new DiameterEntry(key, label);
            }
            List<DiameterEntry> list = map.Values.ToList();
            list.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        private static string GetDiameterKey(Rebar rebar)
        {
            ElementId typeId = rebar.GetTypeId();
            if (typeId == null || typeId == ElementId.InvalidElementId) return string.Empty;
            return typeId.IntegerValue.ToString(CultureInfo.InvariantCulture);
        }

        private static string GetDiameterLabel(Document document, Rebar rebar)
        {
            ElementId typeId = rebar.GetTypeId();
            if (typeId == null || typeId == ElementId.InvalidElementId) return "Unknown";
            RebarBarType barType = document.GetElement(typeId) as RebarBarType;
            if (barType == null) return typeId.IntegerValue.ToString(CultureInfo.InvariantCulture);
            Parameter diamParam = barType.get_Parameter(BuiltInParameter.REBAR_BAR_DIAMETER);
            if (diamParam != null)
            {
                double diamMm = Math.Round(diamParam.AsDouble() * 304.8);
                return $"D{diamMm}  ({barType.Name})";
            }
            return barType.Name;
        }

        private static List<Rebar> CollectTargetRebars(Document document, UIDocument uiDocument)
        {
            HashSet<ElementId> visitedElementIds = new HashSet<ElementId>();
            Dictionary<ElementId, Rebar> rebarsById = new Dictionary<ElementId, Rebar>();
            foreach (ElementId elementId in uiDocument.Selection.GetElementIds())
                CollectRebarsFromElement(document, elementId, visitedElementIds, rebarsById);
            return rebarsById.Values.ToList();
        }

        private static void CollectRebarsFromElement(
            Document document, ElementId elementId,
            ISet<ElementId> visitedElementIds, IDictionary<ElementId, Rebar> rebarsById)
        {
            if (!visitedElementIds.Add(elementId)) return;
            Element element = document.GetElement(elementId);
            if (element == null) return;
            if (element is Rebar rebar) { rebarsById[rebar.Id] = rebar; return; }
            if (element is Group group)
                foreach (ElementId memberId in group.GetMemberIds())
                    CollectRebarsFromElement(document, memberId, visitedElementIds, rebarsById);
        }

        private static List<RebarDescriptor> BuildMainDescriptors(
            IEnumerable<Rebar> rebars, Dictionary<ElementId, string> chainSignatures)
        {
            List<RebarDescriptor> descriptors = new List<RebarDescriptor>();
            foreach (Rebar rebar in rebars)
            {
                string chainSignature;
                if (chainSignatures == null || !chainSignatures.TryGetValue(rebar.Id, out chainSignature))
                    chainSignature = string.Empty;

                RebarDescriptor descriptor = TryCreateMainDescriptor(rebar, chainSignature);
                if (descriptor != null) descriptors.Add(descriptor);
            }
            return descriptors;
        }

        private static RebarDescriptor TryCreateMainDescriptor(Rebar rebar, string chainSignature)
        {
            string rebarNumber = GetRebarNumber(rebar);
            if (string.IsNullOrWhiteSpace(rebarNumber)) return null;

            IList<Curve> curves = rebar.GetCenterlineCurves(
                false, false, false, MultiplanarOption.IncludeAllMultiplanarCurves, 0);
            if (curves.Count == 0) return null;

            List<XYZ> endpoints = new List<XYZ>();
            foreach (Curve curve in curves)
            {
                endpoints.Add(curve.GetEndPoint(0));
                endpoints.Add(curve.GetEndPoint(1));
            }

            XYZ startPoint, endPoint;
            if (!TryGetPrimaryEndpoints(endpoints, out startPoint, out endPoint)) return null;

            XYZ axis = endPoint - startPoint;
            XYZ planAxis = new XYZ(axis.X, axis.Y, 0.0);
            if (planAxis.GetLength() < GeometryTolerance) return null;

            XYZ direction = planAxis.Normalize();
            if (ShouldFlip(direction))
            {
                direction = direction.Negate();
                XYZ swap = startPoint; startPoint = endPoint; endPoint = swap;
            }

            XYZ startPlan = ProjectToPlan(startPoint);
            XYZ endPlan = ProjectToPlan(endPoint);
            XYZ vector = endPlan - startPlan;
            double vLen = vector.GetLength();
            vector = vLen < GeometryTolerance ? XYZ.Zero : vector.Normalize();

            Curve mainBodyCurve = null;
            double maxBodyPlanLen = 0.0;
            foreach (Curve c in curves)
            {
                double pLen = ProjectToPlan(c.GetEndPoint(1) - c.GetEndPoint(0)).GetLength();
                if (pLen > maxBodyPlanLen) { maxBodyPlanLen = pLen; mainBodyCurve = c; }
            }
            double keyZ = mainBodyCurve != null
                ? (mainBodyCurve.GetEndPoint(0).Z + mainBodyCurve.GetEndPoint(1).Z) / 2.0
                : startPoint.Z;

            // Tọa độ vuông góc với trục rebar — phân biệt các hàng song song:
            // Rebar trục Y (vector.X ≈ 0):
            //   → copy sang trái/phải theo X là bình thường (X khác = vẫn cùng hàng)
            //   → Y_start khác nhau mới là hàng khác → dùng startPlan.Y
            // Rebar trục X (vector.Y ≈ 0):
            //   → copy lên/xuống theo Y là bình thường (Y khác = vẫn cùng hàng)
            //   → X_start khác nhau mới là hàng khác → dùng startPlan.X
            double perpCoord = Math.Abs(vector.X) < 0.01
                ? startPlan.Y   // trục Y → hàng khác khi Y khác
                : startPlan.X;  // trục X → hàng khác khi X khác

            string rowKey = string.Join("|",
                rebarNumber,
                Quantize(startPlan.DistanceTo(endPlan)),
                Quantize(vector.X),
                Quantize(vector.Y),
                Quantize(keyZ),
                Quantize(perpCoord),
                BuildGeometrySignature(curves),
                chainSignature);   // cả chuỗi phải giống nhau mới được đếm chung

            return new RebarDescriptor(rebar, rowKey,
                minLocalX: startPlan.DistanceTo(endPlan),
                maxLocalX: 0,
                startXYZ: startPoint,
                endXYZ: endPoint);
        }

        // ================================================================
        // Gom nhóm chuỗi đồng trục (main rebar) + chữ ký cả chuỗi
        // ================================================================

        /// <summary>
        /// Gom các main rebar thành những chuỗi "liên tục" (đồng trục + lap nhau),
        /// rồi tính 1 chữ ký bất biến tịnh tiến cho cả chuỗi. Mọi cây trong cùng
        /// chuỗi nhận cùng chữ ký. Nhờ vậy 2 cây giống nhau nhưng nằm ở 2 chuỗi
        /// khác nhau (cả chuỗi khác) sẽ KHÔNG được đếm chung.
        /// </summary>
        private static Dictionary<ElementId, string> BuildMainChainSignatures(List<Rebar> rebars)
        {
            Dictionary<ElementId, string> result = new Dictionary<ElementId, string>();
            if (rebars == null || rebars.Count == 0) return result;

            // Cache segment thẳng (BOUND) + toạ độ đầu-hook của từng cây
            Dictionary<ElementId, List<Line>> segCache = new Dictionary<ElementId, List<Line>>();
            Dictionary<ElementId, List<XYZ>> hookCache = new Dictionary<ElementId, List<XYZ>>();
            foreach (Rebar r in rebars)
                if (!segCache.ContainsKey(r.Id))
                {
                    segCache[r.Id] = GetAllStraightSegments(r);
                    hookCache[r.Id] = GetHookPoints(r);
                }

            // Union-Find để gom chuỗi
            Dictionary<ElementId, ElementId> parent = new Dictionary<ElementId, ElementId>();
            foreach (Rebar r in rebars)
                if (!parent.ContainsKey(r.Id)) parent[r.Id] = r.Id;

            Func<ElementId, ElementId> find = null;
            find = id =>
            {
                ElementId p = parent[id];
                if (p.Equals(id)) return id;
                ElementId root = find(p);
                parent[id] = root;
                return root;
            };
            Action<ElementId, ElementId> union = (a, b) =>
            {
                ElementId ra = find(a), rb = find(b);
                if (!ra.Equals(rb)) parent[ra] = rb;
            };

            List<Rebar> list = rebars;
            for (int i = 0; i < list.Count; i++)
            {
                List<Line> segI = segCache[list[i].Id];
                if (segI.Count == 0) continue;
                List<XYZ> hookI = hookCache[list[i].Id];
                for (int j = i + 1; j < list.Count; j++)
                {
                    List<Line> segJ = segCache[list[j].Id];
                    if (segJ.Count == 0) continue;

                    // Lap THẬT: đồng trục + hình chiếu giao nhau + KHÔNG có hook trong đoạn lap
                    bool connected = IsRealLap(segI, hookI, segJ, hookCache[list[j].Id]);

                    if (connected) union(list[i].Id, list[j].Id);
                }
            }

            // Gom theo root
            Dictionary<ElementId, List<Rebar>> groups = new Dictionary<ElementId, List<Rebar>>();
            foreach (Rebar r in list)
            {
                ElementId root = find(r.Id);
                if (!groups.TryGetValue(root, out List<Rebar> members))
                {
                    members = new List<Rebar>();
                    groups[root] = members;
                }
                members.Add(r);
            }

            foreach (KeyValuePair<ElementId, List<Rebar>> kv in groups)
            {
                string sig = ComputeChainSignature(kv.Value);
                foreach (Rebar r in kv.Value) result[r.Id] = sig;
            }
            return result;
        }

        /// <summary>
        /// Chữ ký bất biến tịnh tiến cho cả chuỗi: mỗi cây góp (số hiệu + offset dọc
        /// trục chuỗi tính từ đầu chuỗi + chữ ký hình học của cây). Sắp xếp để 2 chuỗi
        /// giống hệt (kể cả khi copy sang hàng song song khác) cho cùng chuỗi ký tự.
        /// </summary>
        private static string ComputeChainSignature(List<Rebar> chain)
        {
            // Chuỗi 1 cây: không cần ràng buộc theo nhóm → giữ logic đếm như cũ.
            if (chain == null || chain.Count <= 1) return "single";

            // Trục chung của chuỗi = hướng của segment thẳng dài nhất
            Line longest = null;
            double maxLen = 0.0;
            foreach (Rebar r in chain)
                foreach (Line seg in GetAllStraightSegments(r))
                    if (seg.Length > maxLen) { maxLen = seg.Length; longest = seg; }
            if (longest == null) return "single";

            XYZ axis = longest.Direction;
            if (ShouldFlip(axis)) axis = axis.Negate();

            // Gốc chuỗi = hình chiếu nhỏ nhất lên trục (bất biến tịnh tiến)
            double chainMin = double.MaxValue;
            List<IList<Curve>> curveSets = new List<IList<Curve>>();
            foreach (Rebar r in chain)
            {
                IList<Curve> curves = r.GetCenterlineCurves(
                    false, false, false, MultiplanarOption.IncludeAllMultiplanarCurves, 0);
                curveSets.Add(curves);
                foreach (Curve c in curves)
                {
                    chainMin = Math.Min(chainMin, c.GetEndPoint(0).DotProduct(axis));
                    chainMin = Math.Min(chainMin, c.GetEndPoint(1).DotProduct(axis));
                }
            }

            List<string> parts = new List<string>();
            for (int i = 0; i < chain.Count; i++)
            {
                IList<Curve> curves = curveSets[i];
                if (curves.Count == 0) continue;

                double barMin = double.MaxValue;
                foreach (Curve c in curves)
                {
                    barMin = Math.Min(barMin, c.GetEndPoint(0).DotProduct(axis));
                    barMin = Math.Min(barMin, c.GetEndPoint(1).DotProduct(axis));
                }
                double offset = barMin - chainMin;

                parts.Add(string.Join(",",
                    GetRebarNumber(chain[i]),
                    Quantize(offset),
                    BuildGeometrySignature(curves)));
            }
            parts.Sort(StringComparer.Ordinal);
            return string.Join("#", parts);
        }

        // ---- Helper port từ SelectCoaxialRebars.cs ----

        /// <summary>Tất cả segment THẲNG (BOUND) của rebar, bỏ hook/bend.</summary>
        private static List<Line> GetAllStraightSegments(Rebar rebar)
        {
            List<Line> segs = new List<Line>();
            IList<Curve> curves = rebar.GetCenterlineCurves(
                false, true, true, MultiplanarOption.IncludeAllMultiplanarCurves, 0);
            if (curves == null) return segs;
            foreach (Curve c in curves)
                if (c is Line line && line.Length >= MinSegmentLen)
                    segs.Add(line);
            return segs;
        }

        /// <summary>Song song VÀ khoảng cách giữa 2 trục vô hạn ≤ CoaxialToleranceFeet.</summary>
        private static bool AreCoaxial(Line seg1, Line seg2)
        {
            XYZ dir1 = seg1.Direction;
            XYZ dir2 = seg2.Direction;
            if (1.0 - Math.Abs(dir1.DotProduct(dir2)) > CoaxialAngleTolerance) return false;
            XYZ v = seg2.GetEndPoint(0) - seg1.GetEndPoint(0);
            return v.CrossProduct(dir1).GetLength() <= CoaxialToleranceFeet;
        }

        /// <summary>Hình chiếu 2 segment lên trục seg1 có giao nhau (lap nhau).</summary>
        private static bool DoSegmentsOverlap(Line seg1, Line seg2)
        {
            XYZ dir = seg1.Direction;
            XYZ origin = seg1.GetEndPoint(0);
            double t1min = 0.0;
            double t1max = seg1.Length;
            double t2a = (seg2.GetEndPoint(0) - origin).DotProduct(dir);
            double t2b = (seg2.GetEndPoint(1) - origin).DotProduct(dir);
            double t2min = Math.Min(t2a, t2b);
            double t2max = Math.Max(t2a, t2b);
            return t1min <= t2max && t2min <= t1max;
        }

        /// <summary>
        /// 2 rebar lap THẬT khi tồn tại ÍT NHẤT một cặp segment: đồng trục + hình chiếu
        /// giao nhau, VÀ không có đầu-hook nào (của cả 2 thanh) rơi vào đúng đoạn lap.
        /// Hook trong đoạn lap ⇒ thanh kết thúc bằng hook ngay chỗ chồng ⇒ lap giả (2 cây
        /// ở 2 dầm kế nhau vô tình chạm) ⇒ bỏ.
        /// </summary>
        private static bool IsRealLap(
            List<Line> segsA, List<XYZ> hooksA,
            List<Line> segsB, List<XYZ> hooksB)
        {
            if (segsA == null || segsB == null) return false;

            foreach (Line sa in segsA)
                foreach (Line sb in segsB)
                {
                    if (!AreCoaxial(sa, sb) || !DoSegmentsOverlap(sa, sb)) continue;

                    GetOverlapInterval(sa, sb, out double oMin, out double oMax);

                    // Hook của A HOẶC B nằm trong đoạn lap ⇒ lap giả, bỏ cặp này
                    if (HasHookInInterval(sa, hooksA, oMin, oMax) ||
                        HasHookInInterval(sa, hooksB, oMin, oMax))
                        continue;

                    return true;   // cặp segment lap THẬT
                }

            return false;
        }

        /// <summary>Khoảng giao (đoạn lap) của 2 segment, theo tham số t trên trục seg1.</summary>
        private static void GetOverlapInterval(Line seg1, Line seg2, out double oMin, out double oMax)
        {
            XYZ dir = seg1.Direction;
            XYZ origin = seg1.GetEndPoint(0);
            double t2a = (seg2.GetEndPoint(0) - origin).DotProduct(dir);
            double t2b = (seg2.GetEndPoint(1) - origin).DotProduct(dir);
            oMin = Math.Max(0.0, Math.Min(t2a, t2b));
            oMax = Math.Min(seg1.Length, Math.Max(t2a, t2b));
        }

        /// <summary>Có điểm hook nào chiếu lên trục axisSeg rơi vào [oMin, oMax] (±HookInLapTol)?</summary>
        private static bool HasHookInInterval(Line axisSeg, List<XYZ> hookPoints, double oMin, double oMax)
        {
            if (hookPoints == null || hookPoints.Count == 0) return false;

            XYZ dir = axisSeg.Direction;
            XYZ origin = axisSeg.GetEndPoint(0);
            foreach (XYZ p in hookPoints)
            {
                double t = (p - origin).DotProduct(dir);
                if (t >= oMin - HookInLapTol && t <= oMax + HookInLapTol) return true;
            }
            return false;
        }

        /// <summary>
        /// Toạ độ đầu mút CÓ hook của thanh (0, 1 hoặc 2 điểm). Đầu mút lấy từ driving
        /// curves (end0 ↔ hook idx 0, end1 ↔ hook idx 1); chỉ thêm khi đầu đó có gán hook.
        /// </summary>
        private static List<XYZ> GetHookPoints(Rebar rebar)
        {
            List<XYZ> pts = new List<XYZ>();
            try
            {
                IList<Curve> curves = rebar.GetShapeDrivenAccessor().ComputeDrivingCurves();
                if (curves == null || curves.Count == 0) return pts;

                if (rebar.GetHookTypeId(0) != ElementId.InvalidElementId)
                    pts.Add(curves.First().GetEndPoint(0));
                if (rebar.GetHookTypeId(1) != ElementId.InvalidElementId)
                    pts.Add(curves.Last().GetEndPoint(1));
            }
            catch { /* thanh không shape-driven / không đọc được ⇒ coi như không hook */ }

            return pts;
        }

        private static List<RebarDescriptor> BuildSupportDescriptors(IEnumerable<Rebar> rebars)
        {
            List<RebarDescriptor> descriptors = new List<RebarDescriptor>();
            foreach (Rebar rebar in rebars)
            {
                RebarDescriptor descriptor = TryCreateSupportDescriptor(rebar);
                if (descriptor != null) descriptors.Add(descriptor);
            }
            return descriptors;
        }

        private static RebarDescriptor TryCreateSupportDescriptor(Rebar rebar)
        {
            string rebarNumber = GetRebarNumber(rebar);
            if (string.IsNullOrWhiteSpace(rebarNumber)) return null;

            IList<Curve> curves = rebar.GetCenterlineCurves(
                false, false, false, MultiplanarOption.IncludeAllMultiplanarCurves, 0);
            if (curves.Count == 0) return null;

            Curve mainCurve = null;
            double maxPlanLen = 0.0;
            foreach (Curve curve in curves)
            {
                double pLen = ProjectToPlan(curve.GetEndPoint(1) - curve.GetEndPoint(0)).GetLength();
                if (pLen > maxPlanLen) { maxPlanLen = pLen; mainCurve = curve; }
            }
            if (mainCurve == null) return null;

            XYZ axisDir = ProjectToPlan(mainCurve.GetEndPoint(1) - mainCurve.GetEndPoint(0));
            if (axisDir.GetLength() < GeometryTolerance) return null;
            axisDir = axisDir.Normalize();
            if (ShouldFlip(axisDir)) axisDir = axisDir.Negate();

            double minLocalX = double.MaxValue;
            double maxLocalX = double.MinValue;
            foreach (Curve curve in curves)
            {
                foreach (XYZ pt in new[] { curve.GetEndPoint(0), curve.GetEndPoint(1) })
                {
                    double localX = pt.X * axisDir.X + pt.Y * axisDir.Y;
                    if (localX < minLocalX) minLocalX = localX;
                    if (localX > maxLocalX) maxLocalX = localX;
                }
            }

            double midLocalX = (minLocalX + maxLocalX) / 2.0;
            double span = maxLocalX - minLocalX;

            string rowKey = string.Join("|",
                rebarNumber,
                Quantize(midLocalX),
                Quantize(span),
                BuildSupportGeometrySignature(curves, axisDir, minLocalX));

            return new RebarDescriptor(rebar, rowKey,
                minLocalX: minLocalX,
                maxLocalX: maxLocalX,
                startXYZ: mainCurve.GetEndPoint(0),
                endXYZ: mainCurve.GetEndPoint(1));
        }

        private static string GetRebarNumber(Rebar rebar)
        {
            Parameter parameter = rebar.get_Parameter(BuiltInParameter.REBAR_NUMBER);
            if (parameter == null) return string.Empty;
            string value = parameter.AsString();
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            value = parameter.AsValueString();
            return value == null ? string.Empty : value.Trim();
        }

        private static bool TryGetPrimaryEndpoints(IList<XYZ> points, out XYZ startPoint, out XYZ endPoint)
        {
            startPoint = XYZ.Zero; endPoint = XYZ.Zero;
            if (points.Count < 2) return false;
            double maxDistance = 0.0;
            for (int i = 0; i < points.Count - 1; i++)
            {
                XYZ aPlan = new XYZ(points[i].X, points[i].Y, 0.0);
                for (int j = i + 1; j < points.Count; j++)
                {
                    XYZ bPlan = new XYZ(points[j].X, points[j].Y, 0.0);
                    double dist = aPlan.DistanceTo(bPlan);
                    if (dist > maxDistance)
                    {
                        maxDistance = dist;
                        startPoint = points[i];
                        endPoint = points[j];
                    }
                }
            }
            return maxDistance >= GeometryTolerance;
        }

        private static bool ShouldFlip(XYZ direction)
        {
            if (Math.Abs(direction.X) >= GeometryTolerance) return direction.X < 0.0;
            return direction.Y < 0.0;
        }

        private static XYZ ProjectToPlan(XYZ point) => new XYZ(point.X, point.Y, 0.0);

        private static string BuildGeometrySignature(IEnumerable<Curve> curves)
        {
            List<string> parts = new List<string>();

            Curve mainCurve = null;
            double maxLen = 0;

            foreach (Curve c in curves)
            {
                XYZ v = ProjectToPlan(c.GetEndPoint(1) - c.GetEndPoint(0));
                double len = v.GetLength();

                if (len > maxLen)
                {
                    maxLen = len;
                    mainCurve = c;
                }
            }

            if (mainCurve == null)
                return "";

            XYZ mainStart = mainCurve.GetEndPoint(0);
            XYZ mainEnd = mainCurve.GetEndPoint(1);

            XYZ axis = ProjectToPlan(mainEnd - mainStart).Normalize();

            if (ShouldFlip(axis))
            {
                axis = axis.Negate();

                XYZ tmp = mainStart;
                mainStart = mainEnd;
                mainEnd = tmp;
            }

            double refZ = mainStart.Z;

            foreach (Curve curve in curves)
            {
                XYZ p0 = curve.GetEndPoint(0);
                XYZ p1 = curve.GetEndPoint(1);

                double x0 = (p0 - mainStart).DotProduct(axis);
                double x1 = (p1 - mainStart).DotProduct(axis);

                if (x0 > x1)
                {
                    double tx = x0; x0 = x1; x1 = tx;
                    XYZ tp = p0; p0 = p1; p1 = tp;
                }

                long qx0 = (long)Math.Round(x0 / GeometryTolerance);
                long qx1 = (long)Math.Round(x1 / GeometryTolerance);

                if (qx0 == qx1)
                {
                    long qz0 = (long)Math.Round((p0.Z - refZ) / GeometryTolerance);
                    long qz1 = (long)Math.Round((p1.Z - refZ) / GeometryTolerance);
                    if (qz0 > qz1) { long tmp = qz0; qz0 = qz1; qz1 = tmp; }
                    parts.Add(string.Join(",",
                        curve.GetType().Name,
                        qz0, qz1,
                        Quantize(curve.Length)));
                }
                else
                {
                    parts.Add(string.Join(",",
                        curve.GetType().Name,
                        qx0, qx1,
                        (long)Math.Round((p0.Z - refZ) / GeometryTolerance),
                        (long)Math.Round((p1.Z - refZ) / GeometryTolerance),
                        Quantize(curve.Length)));
                }
            }

            parts.Sort(StringComparer.Ordinal);

            return string.Join(";", parts);
        }

        private static string BuildSupportGeometrySignature(
            IEnumerable<Curve> curves, XYZ axisDir, double minLocalX)
        {
            List<string> parts = new List<string>();
            foreach (Curve curve in curves)
            {
                XYZ mid = curve.Evaluate(0.5, true);
                double localX = mid.X * axisDir.X + mid.Y * axisDir.Y;
                double offset = localX - minLocalX;

                parts.Add(string.Join(",",
                    curve.GetType().Name,
                    Quantize(curve.Length),
                    Quantize(offset)));
            }
            parts.Sort(StringComparer.Ordinal);
            return string.Join(";", parts);
        }

        private static string Quantize(double value) =>
            Math.Round(value / GeometryTolerance).ToString(CultureInfo.InvariantCulture);

        private static bool TryWriteCount(Rebar rebar, int count)
        {
            Parameter parameter = FindWritableCountParameter(rebar);
            if (parameter == null) return false;
            switch (parameter.StorageType)
            {
                case StorageType.Integer: return parameter.Set(count);
                case StorageType.Double: return parameter.Set((double)count);
                case StorageType.String: return parameter.Set(count.ToString(CultureInfo.InvariantCulture));
                default: return false;
            }
        }

        private static Parameter FindWritableCountParameter(Rebar rebar)
        {
            Parameter directMatch = rebar.LookupParameter(CountParameterName);
            if (directMatch != null && !directMatch.IsReadOnly) return directMatch;
            foreach (Parameter parameter in rebar.Parameters)
            {
                Definition definition = parameter.Definition;
                if (definition == null || parameter.IsReadOnly) continue;
                if (string.Equals(definition.Name, CountParameterName, StringComparison.OrdinalIgnoreCase))
                    return parameter;
            }
            return null;
        }

        private class RebarDescriptor
        {
            public RebarDescriptor(Rebar rebar, string rowKey,
                double minLocalX = 0, double maxLocalX = 0,
                XYZ startXYZ = null, XYZ endXYZ = null)
            {
                Rebar = rebar;
                RowKey = rowKey;
                MinLocalX = minLocalX;
                MaxLocalX = maxLocalX;
                StartXYZ = startXYZ ?? XYZ.Zero;
                EndXYZ = endXYZ ?? XYZ.Zero;
            }
            public Rebar Rebar { get; }
            public string RowKey { get; }
            public double MinLocalX { get; }
            public double MaxLocalX { get; }
            public XYZ StartXYZ { get; }
            public XYZ EndXYZ { get; }
        }
    }

    // ====================================================================
    // Dialog chọn chế độ lấy rebar
    // ====================================================================
    public class SelectionModeDialog : System.Windows.Forms.Form
    {
        private System.Windows.Forms.RadioButton _radioSelection;
        private System.Windows.Forms.RadioButton _radioByView;
        private System.Windows.Forms.Button _btnOk;
        private System.Windows.Forms.Button _btnCancel;

        public bool UseByView => _radioByView.Checked;

        public SelectionModeDialog()
        {
            this.Text = "ALADIN – Chọn chế độ";
            this.Width = 340;
            this.Height = 190;
            this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            this.Font = new System.Drawing.Font("Tahoma", 9f);

            var lblTitle = new System.Windows.Forms.Label
            {
                Text = "Lấy rebar từ đâu?",
                Left = 16,
                Top = 14,
                Width = 290,
                Height = 20,
                Font = new System.Drawing.Font("Tahoma", 9f, System.Drawing.FontStyle.Bold)
            };
            _radioSelection = new System.Windows.Forms.RadioButton
            {
                Text = "1. Chọn đối tượng (Selection hiện tại)",
                Left = 16,
                Top = 42,
                Width = 290,
                Height = 22,
                Checked = true
            };
            _radioByView = new System.Windows.Forms.RadioButton
            {
                Text = "2. By View (toàn bộ rebar trong view)",
                Left = 16,
                Top = 68,
                Width = 290,
                Height = 22
            };
            _btnOk = new System.Windows.Forms.Button
            {
                Text = "OK",
                Left = 148,
                Top = 106,
                Width = 80,
                Height = 28,
                DialogResult = System.Windows.Forms.DialogResult.OK
            };
            _btnCancel = new System.Windows.Forms.Button
            {
                Text = "Cancel",
                Left = 238,
                Top = 106,
                Width = 80,
                Height = 28,
                DialogResult = System.Windows.Forms.DialogResult.Cancel
            };
            this.AcceptButton = _btnOk;
            this.CancelButton = _btnCancel;
            this.Controls.AddRange(new System.Windows.Forms.Control[]
                { lblTitle, _radioSelection, _radioByView, _btnOk, _btnCancel });
        }
    }

    // ====================================================================
    // Debug entry
    // ====================================================================
    public class RebarDebugEntry
    {
        public string RebarNumber { get; set; }
        public string ElementId { get; set; }
        public string RowKey { get; set; }
        public string MinLocalX { get; set; }
        public string MaxLocalX { get; set; }
        public string StartXYZ { get; set; }
        public string EndXYZ { get; set; }
        public int Count { get; set; }
    }

    // ====================================================================
    // Diameter data class
    // ====================================================================
    public class DiameterEntry
    {
        public DiameterEntry(string key, string label) { Key = key; Label = label; }
        public string Key { get; }
        public string Label { get; }
        public override string ToString() => Label;
    }

    // ====================================================================
    // Dialog: 2 cột -- Stirrup/Đai | Thép giá
    // ====================================================================
    public class RebarRoleDialog : System.Windows.Forms.Form
    {
        private System.Windows.Forms.CheckedListBox _excludeList;
        private System.Windows.Forms.CheckedListBox _supportList;
        private System.Windows.Forms.Button _btnOk;
        private System.Windows.Forms.Button _btnCancel;

        public HashSet<string> ExcludeDiameterKeys { get; private set; } = new HashSet<string>();
        public HashSet<string> SupportDiameterKeys { get; private set; } = new HashSet<string>();

        public RebarRoleDialog(List<DiameterEntry> entries)
        {
            this.Text = "ALADIN – Phân loại Rebar";
            this.Width = 520; this.Height = 420;
            this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog;
            this.MaximizeBox = false; this.MinimizeBox = false;
            this.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            this.Font = new System.Drawing.Font("Tahoma", 9f);

            var lblExclude = new System.Windows.Forms.Label
            {
                Text = "Stirrup / Đai(bỏ qua hoàn toàn)",
                Left = 12,
                Top = 10,
                Width = 220,
                Height = 36,
                Font = new System.Drawing.Font(this.Font, System.Drawing.FontStyle.Bold)
            };
            var lblSupport = new System.Windows.Forms.Label
            {
                Text = "Thép giá(đếm copy ngang + dọc)",
                Left = 270,
                Top = 10,
                Width = 220,
                Height = 36,
                Font = new System.Drawing.Font(this.Font, System.Drawing.FontStyle.Bold)
            };
            var lblNote = new System.Windows.Forms.Label
            {
                Text = "Diameter không chọn ở cột nào → tự động là thép chính (đếm theo hàng).",
                Left = 12,
                Top = 48,
                Width = 480,
                Height = 18,
                ForeColor = System.Drawing.Color.Gray
            };
            var sep = new System.Windows.Forms.Label
            {
                BorderStyle = System.Windows.Forms.BorderStyle.Fixed3D,
                Left = 256,
                Top = 52,
                Width = 2,
                Height = 280
            };
            _excludeList = new System.Windows.Forms.CheckedListBox
            { Left = 12, Top = 70, Width = 238, Height = 262, CheckOnClick = true };
            _supportList = new System.Windows.Forms.CheckedListBox
            { Left = 264, Top = 70, Width = 226, Height = 262, CheckOnClick = true };

            foreach (DiameterEntry entry in entries)
            {
                _excludeList.Items.Add(entry, false);
                _supportList.Items.Add(entry, false);
            }

            _btnOk = new System.Windows.Forms.Button
            { Text = "OK", Left = 310, Top = 342, Width = 80, Height = 28 };
            _btnOk.Click += OnOkClick;

            _btnCancel = new System.Windows.Forms.Button
            {
                Text = "Cancel",
                DialogResult = System.Windows.Forms.DialogResult.Cancel,
                Left = 404,
                Top = 342,
                Width = 86,
                Height = 28
            };

            this.AcceptButton = _btnOk;
            this.CancelButton = _btnCancel;
            this.Controls.AddRange(new System.Windows.Forms.Control[]
                { lblExclude, lblSupport, lblNote, sep, _excludeList, _supportList, _btnOk, _btnCancel });
        }

        private void OnOkClick(object sender, EventArgs e)
        {
            var excludeKeys = new HashSet<string>();
            var supportKeys = new HashSet<string>();
            foreach (DiameterEntry entry in _excludeList.CheckedItems) excludeKeys.Add(entry.Key);
            foreach (DiameterEntry entry in _supportList.CheckedItems) supportKeys.Add(entry.Key);

            var overlap = new HashSet<string>(excludeKeys);
            overlap.IntersectWith(supportKeys);
            if (overlap.Count > 0)
            {
                System.Windows.Forms.MessageBox.Show(
                    "Một số diameter được chọn ở cả 2 cột.\nMỗi diameter chỉ được thuộc 1 nhóm.",
                    "ALADIN", System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Warning);
                this.DialogResult = System.Windows.Forms.DialogResult.None;
                return;
            }
            ExcludeDiameterKeys = excludeKeys;
            SupportDiameterKeys = supportKeys;
            this.DialogResult = System.Windows.Forms.DialogResult.OK;
        }
    }

    // ====================================================================
    // Debug dialog: 2 tab -- Main Rebar | Support Bar
    // ====================================================================
    public class RebarDebugDialog : System.Windows.Forms.Form
    {
        public RebarDebugDialog(
            List<RebarDebugEntry> mainEntries,
            List<RebarDebugEntry> supportEntries)
        {
            this.Text = "ALADIN – Rebar Debug";
            this.Width = 1150; this.Height = 560;
            this.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            this.Font = new System.Drawing.Font("Tahoma", 9f);

            var tabs = new System.Windows.Forms.TabControl
            { Dock = System.Windows.Forms.DockStyle.Fill };

            tabs.TabPages.Add(BuildTab("Main Rebar", mainEntries, isMain: true));
            tabs.TabPages.Add(BuildTab("Support Bar", supportEntries, isMain: false));

            var btnClose = new System.Windows.Forms.Button
            {
                Text = "Close",
                Dock = System.Windows.Forms.DockStyle.Bottom,
                Height = 30
            };
            btnClose.Click += (s, e) => this.Close();

            this.Controls.Add(tabs);
            this.Controls.Add(btnClose);
        }

        private System.Windows.Forms.TabPage BuildTab(
            string title, List<RebarDebugEntry> entries, bool isMain)
        {
            var page = new System.Windows.Forms.TabPage(title);

            var grid = new System.Windows.Forms.DataGridView
            {
                Dock = System.Windows.Forms.DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = System.Windows.Forms.DataGridViewAutoSizeColumnsMode.AllCells,
                SelectionMode = System.Windows.Forms.DataGridViewSelectionMode.FullRowSelect
            };

            grid.Columns.Add("RebarNumber", "Rebar #");
            grid.Columns.Add("ElementId", "Element ID");

            if (isMain)
                grid.Columns.Add("SpanLength", "Span (mm)");
            else
            {
                grid.Columns.Add("MinLocalX", "MinLocalX");
                grid.Columns.Add("MaxLocalX", "MaxLocalX");
            }

            grid.Columns.Add("StartXYZ", "Start XYZ (mm)");
            grid.Columns.Add("EndXYZ", "End XYZ (mm)");
            grid.Columns.Add("Count", "Count");
            grid.Columns.Add("RowKey", "RowKey");

            foreach (RebarDebugEntry e in entries)
            {
                if (isMain)
                    grid.Rows.Add(e.RebarNumber, e.ElementId, e.MinLocalX,
                                  e.StartXYZ, e.EndXYZ, e.Count, e.RowKey);
                else
                    grid.Rows.Add(e.RebarNumber, e.ElementId, e.MinLocalX, e.MaxLocalX,
                                  e.StartXYZ, e.EndXYZ, e.Count, e.RowKey);
            }

            grid.CellFormatting += (s, ev) =>
            {
                if (ev.RowIndex < 0) return;
                var row = grid.Rows[ev.RowIndex];
                int cnt = 0;
                int.TryParse(row.Cells["Count"].Value?.ToString(), out cnt);
                row.DefaultCellStyle.BackColor = cnt > 1
                    ? System.Drawing.Color.LightGreen
                    : System.Drawing.Color.MistyRose;
            };

            var toolTip = new System.Windows.Forms.ToolTip { AutomaticDelay = 200, AutoPopDelay = 10000 };
            grid.CellMouseEnter += (s, ev) =>
            {
                if (ev.RowIndex < 0 || ev.ColumnIndex < 0) return;
                var cell = grid.Rows[ev.RowIndex].Cells["RowKey"];
                toolTip.SetToolTip(grid, cell.Value?.ToString() ?? string.Empty);
            };

            page.Controls.Add(grid);
            return page;
        }
    }
}