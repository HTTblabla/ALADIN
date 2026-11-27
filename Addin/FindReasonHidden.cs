using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    // ═══════════════════════════════════════════════════════════════════════════
    //  WhyHiddenCommand  (Revit 2022 → 2025)
    //
    //  Workflow:
    //    1. Chọn đối tượng (select sẵn, hoặc chạy lệnh rồi pick).
    //    2. Chuyển sang view cần kiểm tra → chạy lệnh.
    //    3. Báo cáo nguyên nhân đối tượng bị ẩn trong ActiveView.
    //
    //  Đối tượng được ghi nhớ (cache) cho tới khi select đối tượng khác, nên nếu
    //  Revit bỏ select khi đổi view, chạy lại lệnh ở view mới vẫn dùng đối tượng cũ.
    //
    //  Kiểm tra: View-specific, Hide in View, Temp Hide/Isolate, Category,
    //  Filter, Workset, Phase Filter, Crop Region, Section Box, View Range.
    //  Chỉ đọc — không sửa model.
    // ═══════════════════════════════════════════════════════════════════════════

    [Transaction(TransactionMode.ReadOnly)]
    [Regeneration(RegenerationOption.Manual)]
    public class WhyHiddenCommand : IExternalCommand
    {
        private static string _cacheDoc;
        private static List<string> _cacheUids = new List<string>();
        private const int MaxElements = 10;
        private const double Tol = 1e-6;

        public Result Execute(ExternalCommandData commandData,
                              ref string message,
                              ElementSet elements)
        {
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;
            View view = uiDoc.ActiveView;

            if (view is ViewSheet || view is ViewSchedule)
            {
                message = "Hãy mở view mô hình (plan/section/3D...) cần kiểm tra, không phải Sheet/Schedule.";
                return Result.Failed;
            }

            try
            {
                // ── Lấy đối tượng: selection → cache → pick ──────────────────
                var elems = new List<Element>();
                foreach (ElementId id in uiDoc.Selection.GetElementIds())
                {
                    Element e = doc.GetElement(id);
                    if (e != null && !(e is View)) elems.Add(e);
                }

                if (elems.Count > 0)
                {
                    SaveCache(doc, elems);
                }
                else
                {
                    elems = LoadCache(doc);
                    if (elems.Count > 0)
                    {
                        var ask = new TaskDialog("Chọn đối tượng")
                        {
                            MainInstruction = "Chưa chọn đối tượng nào.",
                            CommonButtons = TaskDialogCommonButtons.Cancel,
                        };
                        ask.AddCommandLink(TaskDialogCommandLinkId.CommandLink1,
                            "Dùng đối tượng đã nhớ",
                            Describe(elems[0]) + (elems.Count > 1 ? $"  (+{elems.Count - 1})" : ""));
                        ask.AddCommandLink(TaskDialogCommandLinkId.CommandLink2,
                            "Chọn đối tượng mới");
                        TaskDialogResult res = ask.Show();
                        if (res == TaskDialogResult.CommandLink2) elems.Clear();
                        else if (res != TaskDialogResult.CommandLink1) return Result.Cancelled;
                    }
                    if (elems.Count == 0)
                    {
                        try
                        {
                            Reference r = uiDoc.Selection.PickObject(ObjectType.Element,
                                "Chọn đối tượng cần kiểm tra. Sau đó chuyển sang view bị ẩn và chạy lại lệnh.");
                            Element e = doc.GetElement(r);
                            if (e != null) { elems.Add(e); SaveCache(doc, elems); }
                        }
                        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                        { return Result.Cancelled; }
                    }
                }

                if (elems.Count == 0)
                { message = "Không có đối tượng hợp lệ."; return Result.Failed; }

                // ── Phân tích ────────────────────────────────────────────────
                var sb = new StringBuilder();
                foreach (Element e in elems.Take(MaxElements))
                {
                    var causes = new List<string>();
                    Analyze(doc, view, e, causes);

                    sb.AppendLine(Describe(e));

                    if (causes.Count > 0)
                    {
                        for (int i = 0; i < causes.Count; i++)
                            sb.AppendLine($"  {i + 1}. {causes[i]}");
                    }
                    else if (IsVisibleInView(doc, view, e))
                        sb.AppendLine("  ✅ Đang hiển thị (xem Halftone/Override/Detail Level)");
                    else
                    {
                        sb.AppendLine("  ⚠ Không rõ — xem Design Option, subcategory family, Detail Level");
                        sb.AppendLine("     [" + CatDebug(view, e.Category) + "]");
                    }
                }

                if (elems.Count > MaxElements)
                    sb.AppendLine($"(Chỉ hiện {MaxElements}/{elems.Count} đối tượng)");

                new TaskDialog("Vì sao bị ẩn?")
                {
                    MainInstruction = view.Name,
                    MainContent = sb.ToString().TrimEnd(),
                }.Show();

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return Result.Failed;
            }
        }

        // ════════════════════════════════════════════════════════════════════
        //  Analyze — gom nguyên nhân vào causes
        // ════════════════════════════════════════════════════════════════════

        private static void Analyze(Document doc, View v, Element e, List<string> causes)
        {
            Category cat = e.Category;

            string tplNote = "";
            if (v.ViewTemplateId != null && v.ViewTemplateId != ElementId.InvalidElementId)
            {
                var tpl = doc.GetElement(v.ViewTemplateId) as View;
                if (tpl != null) tplNote = $" [view template \"{tpl.Name}\" — sửa trong template]";
            }

            // 0. View-specific element của view khác → dừng sớm
            ElementId owner = e.OwnerViewId;
            bool viewSpecific = owner != null && owner != ElementId.InvalidElementId;
            if (viewSpecific && owner != v.Id)
            {
                causes.Add($"Đối tượng chỉ tồn tại trong view \"{doc.GetElement(owner)?.Name}\" (view-specific).");
                return;
            }

            // 1. Hide in View > Elements
            try
            {
                if (e.IsHidden(v))
                    causes.Add("Bị Hide in View > Elements (Hide Element).");
            }
            catch { }

            // 2. Temporary Hide/Isolate
            try
            {
                if (v.IsInTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate))
                    causes.Add("View đang bật Temporary Hide/Isolate (có thể)");
            }
            catch { }

            // 3. Category / parent category
            if (cat != null)
            {
                if (IsCategoryHidden(v, cat))
                    causes.Add($"Category \"{cat.Name}\" bị tắt trong Visibility/Graphics{tplNote}");

                Category parent = cat.Parent;
                if (parent != null && IsCategoryHidden(v, parent))
                    causes.Add($"Category cha \"{parent.Name}\" bị tắt trong Visibility/Graphics{tplNote}");
            }

            // 3b. Subcategory trong geometry của family (VG > mở rộng category)
            try
            {
                var styleIds = new HashSet<ElementId>();
                var gopts = new Options { DetailLevel = ViewDetailLevel.Fine, IncludeNonVisibleObjects = true };
                CollectStyleIds(e.get_Geometry(gopts), styleIds);

                var seenSub = new HashSet<ElementId>();
                foreach (ElementId sid in styleIds)
                {
                    var gs = doc.GetElement(sid) as GraphicsStyle;
                    Category sc = gs?.GraphicsStyleCategory;
                    if (sc == null || sc.Parent == null) continue;          // chỉ subcategory
                    if (cat != null && sc.Id == cat.Id) continue;
                    if (!seenSub.Add(sc.Id)) continue;
                    if (IsCategoryHidden(v, sc))
                        causes.Add($"Subcategory \"{sc.Parent.Name} > {sc.Name}\" bị tắt{tplNote}");
                }
            }
            catch { }

            // 4. Filters (tắt Visibility + đối tượng thỏa filter) — gom TẤT CẢ filter cùng ẩn
            var hiddenFilters = new List<string>();
            try
            {
                foreach (ElementId fid in v.GetFilters())
                {
                    bool enabled = true;
                    try { enabled = v.GetIsFilterEnabled(fid); } catch { }
                    if (!enabled) continue;
                    if (v.GetFilterVisibility(fid)) continue;

                    Element fe = doc.GetElement(fid);
                    bool match = false;

                    if (fe is ParameterFilterElement pfe)
                    {
                        if (cat != null && !pfe.GetCategories().Contains(cat.Id)) continue;
                        try
                        {
                            ElementFilter ef = pfe.GetElementFilter();
                            match = ef == null || ef.PassesFilter(doc, e.Id); // không có rule = khớp mọi đối tượng trong category
                        }
                        catch { }
                    }
                    else if (fe is SelectionFilterElement sfe)
                    {
                        match = sfe.GetElementIds().Contains(e.Id);
                    }

                    if (match) hiddenFilters.Add(fe.Name);
                }
            }
            catch { }
            foreach (string fn in hiddenFilters)
                causes.Add($"Filter: {fn}{tplNote}");

            // 5. Workset
            try
            {
                if (doc.IsWorkshared && e.WorksetId != WorksetId.InvalidWorksetId)
                {
                    Workset ws = doc.GetWorksetTable().GetWorkset(e.WorksetId);
                    WorksetVisibility wv = v.GetWorksetVisibility(e.WorksetId);
                    if (wv == WorksetVisibility.Hidden)
                        causes.Add($"Workset \"{ws.Name}\" bị Hidden trong view này (VG > Worksets).");
                    else if (wv == WorksetVisibility.UseGlobalSetting && !ws.IsVisibleByDefault)
                        causes.Add($"Workset \"{ws.Name}\" không Visible by Default (Use Global Setting).");
                }
            }
            catch { }

            // 6. Phase / Phase Filter
            try
            {
                ElementId phaseId = v.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
                ElementId pfId = v.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId();
                if (phaseId != null && phaseId != ElementId.InvalidElementId &&
                    pfId != null && pfId != ElementId.InvalidElementId)
                {
                    var pf = doc.GetElement(pfId) as PhaseFilter;
                    if (pf != null)
                    {
                        ElementOnPhaseStatus st = e.GetPhaseStatus(phaseId);
                        if (pf.GetPhaseStatusPresentation(st) == PhaseStatusPresentation.DontShow)
                            causes.Add($"Phase Filter \"{pf.Name}\" không hiển thị trạng thái \"{st}\" " +
                                       $"(phase view: \"{doc.GetElement(phaseId)?.Name}\").");
                    }
                }
            }
            catch { }

            // 7-9: dùng bounding box → bỏ qua view-specific
            if (viewSpecific) return;

            BoundingBoxXYZ bb = null;
            try { bb = e.get_BoundingBox(null); } catch { }
            if (bb == null) return;

            // 7. Crop region
            try
            {
                bool perspective = v is View3D v3p && v3p.IsPerspective;
                if (v.CropBoxActive && !perspective)
                {
                    BoundingBoxXYZ crop = v.CropBox;
                    bool checkZ = v is ViewSection; // chiều sâu section/elevation
                    if (OutsideBox(bb, crop, checkZ))
                        causes.Add("Nằm ngoài Crop Region" + (checkZ ? " / Far Clip" : "") + " của view.");
                }
            }
            catch { }

            // 8. Section Box (3D)
            try
            {
                if (v is View3D v3 && v3.IsSectionBoxActive)
                {
                    if (OutsideBox(bb, v3.GetSectionBox(), true))
                        causes.Add("Nằm ngoài Section Box của view 3D.");
                }
            }
            catch { }

            // 9. View Range (plan) — chỉ category Model
            try
            {
                if (v is ViewPlan vp && cat != null && cat.CategoryType == CategoryType.Model)
                {
                    PlanViewRange pvr = vp.GetViewRange();
                    double? top = PlaneElev(doc, pvr, PlanViewPlane.TopClipPlane);
                    double? bot = PlaneElev(doc, pvr, PlanViewPlane.ViewDepthPlane);

                    if (top.HasValue && bb.Min.Z > top.Value + Tol)
                        causes.Add("Nằm trên Top của View Range (đối tượng cao hơn Top Clip).");
                    else if (bot.HasValue && bb.Max.Z < bot.Value - Tol)
                        causes.Add("Nằm dưới View Depth của View Range.");
                }
            }
            catch { }
        }

        // ════════════════════════════════════════════════════════════════════
        //  Helpers
        // ════════════════════════════════════════════════════════════════════

        /// <summary>Category bị ẩn trong view: GetCategoryHidden hoặc Category.get_Visible.</summary>
        private static bool IsCategoryHidden(View v, Category c)
        {
            try { if (v.GetCategoryHidden(c.Id)) return true; } catch { }
            try { if (!c.get_Visible(v)) return true; } catch { }
            return false;
        }

        private static string CatDebug(View v, Category c)
        {
            if (c == null) return "category=null";
            string a, b;
            try { a = v.GetCategoryHidden(c.Id).ToString(); } catch (Exception ex) { a = "lỗi:" + ex.GetType().Name; }
            try { b = c.get_Visible(v).ToString(); } catch (Exception ex) { b = "lỗi:" + ex.GetType().Name; }
            return $"{c.Name}: GetCategoryHidden={a}, Visible={b}";
        }

        private static void CollectStyleIds(GeometryElement ge, HashSet<ElementId> ids)
        {
            if (ge == null) return;
            foreach (GeometryObject go in ge)
            {
                if (go.GraphicsStyleId != null && go.GraphicsStyleId != ElementId.InvalidElementId)
                    ids.Add(go.GraphicsStyleId);
                if (go is GeometryInstance gi)
                    CollectStyleIds(gi.GetSymbolGeometry(), ids);
            }
        }

        private static bool IsVisibleInView(Document doc, View v, Element e)
        {
            try
            {
                return new FilteredElementCollector(doc, v.Id)
                    .WherePasses(new ElementIdSetFilter(new List<ElementId> { e.Id }))
                    .Any();
            }
            catch { return false; }
        }

        /// <summary>Bounding box (world) có nằm ngoài box (có Transform) không.</summary>
        private static bool OutsideBox(BoundingBoxXYZ worldBox, BoundingBoxXYZ box, bool checkZ)
        {
            Transform inv = box.Transform.Inverse;

            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;

            for (int i = 0; i < 8; i++)
            {
                XYZ p = new XYZ(
                    (i & 1) == 0 ? worldBox.Min.X : worldBox.Max.X,
                    (i & 2) == 0 ? worldBox.Min.Y : worldBox.Max.Y,
                    (i & 4) == 0 ? worldBox.Min.Z : worldBox.Max.Z);
                XYZ q = inv.OfPoint(p);
                minX = Math.Min(minX, q.X); maxX = Math.Max(maxX, q.X);
                minY = Math.Min(minY, q.Y); maxY = Math.Max(maxY, q.Y);
                minZ = Math.Min(minZ, q.Z); maxZ = Math.Max(maxZ, q.Z);
            }

            if (maxX < box.Min.X - Tol || minX > box.Max.X + Tol) return true;
            if (maxY < box.Min.Y - Tol || minY > box.Max.Y + Tol) return true;
            if (checkZ && (maxZ < box.Min.Z - Tol || minZ > box.Max.Z + Tol)) return true;
            return false;
        }

        private static double? PlaneElev(Document doc, PlanViewRange r, PlanViewPlane plane)
        {
            try
            {
                var lvl = doc.GetElement(r.GetLevelId(plane)) as Level;
                if (lvl == null) return null;
                return lvl.Elevation + r.GetOffset(plane);
            }
            catch { return null; }
        }

        private static string Describe(Element e)
        {
            string cat = e.Category?.Name ?? e.GetType().Name;
            string name = e.Name;
            return string.IsNullOrEmpty(name)
                ? $"{cat}  (Id {IdStr(e.Id)})"
                : $"{cat}: {name}  (Id {IdStr(e.Id)})";
        }

        // ElementId.IntegerValue bị bỏ từ Revit 2024 (→ Value, long). Dùng reflection để
        // một bản build chạy được 2022-2025.
        private static string IdStr(ElementId id)
        {
            var p = typeof(ElementId).GetProperty("Value")
                    ?? typeof(ElementId).GetProperty("IntegerValue");
            return p?.GetValue(id)?.ToString() ?? "?";
        }

        // ── Cache đối tượng giữa các lần chạy / giữa các view ────────────────

        private static string DocKey(Document doc) => doc.PathName + "|" + doc.Title;

        private static void SaveCache(Document doc, List<Element> elems)
        {
            _cacheDoc = DocKey(doc);
            _cacheUids = elems.Select(x => x.UniqueId).ToList();
        }

        private static List<Element> LoadCache(Document doc)
        {
            var result = new List<Element>();
            if (_cacheDoc != DocKey(doc)) return result;
            foreach (string uid in _cacheUids)
            {
                Element e = doc.GetElement(uid);
                if (e != null) result.Add(e);
            }
            return result;
        }
    }
}