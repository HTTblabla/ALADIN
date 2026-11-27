using ALADIN;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using Transform = Autodesk.Revit.DB.Transform;
//aaa

namespace ALADIN
{
    /// <summary>
    /// Lệnh dim mặt cắt dầm RC (giống koike_DimFramings302_Section) + tự động thêm
    /// tầng dim lớp bê tông bảo vệ (cover) 2 phương ở TRONG CÙNG (sát dầm nhất).
    ///
    /// Cover lấy từ thép ĐAI hosted trong dầm (tự tìm, không cần pick riêng):
    ///   • Ngang : c_Back → cạnh đai trái  |  cạnh đai phải → c_Front
    ///   • Đứng  : c_Bottom → cạnh đai dưới |  cạnh đai trên → 構造天端
    /// Mỗi cover là 1 dim 2 điểm riêng biệt. Khi có cover, các tầng dim dầm bị
    /// đẩy ra ngoài thêm 1 khoảng (covShift).
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    public class koike_DimBeamWithCover_Section : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            if (view.ViewType != ViewType.Section)
            {
                TaskDialog.Show("Warning", "Please run this command in a Section view.");
                return Result.Cancelled;
            }
            EnsureViewWorkPlane(doc, view);
            if (view.SketchPlane == null)
            {
                TaskDialog.Show("Warning", "Section view does not have a Work Plane defined.");
                return Result.Cancelled;
            }

            const double MmToFt = 1.0 / 304.8;
            double disOS = 5 * MmToFt;
            double disMin = 250 * MmToFt;
            double scale = (double)view.Scale;
            double dis = disOS * scale;

            XYZ viewDir = view.ViewDirection.Normalize();
            XYZ vRt = view.RightDirection.Normalize();
            XYZ vUp = view.UpDirection.Normalize();

            while (true)
            {
                try
                {
                    Reference pickedRef = uidoc.Selection.PickObject(
                        ObjectType.Element, new BeamSelectionFilter(), "Select Framing (ESC to exit)");

                    Element e = doc.GetElement(pickedRef);
                    FamilyInstance fi = e as FamilyInstance;
                    if (fi == null) continue;

                    BoundingBoxXYZ boundingBox = e.get_BoundingBox(view);
                    if (boundingBox == null) continue;

                    XYZ bottomLeftPoint = new XYZ(boundingBox.Min.X, boundingBox.Min.Y, boundingBox.Min.Z);
                    XYZ leftDir = -view.RightDirection;
                    XYZ bottomDir = -view.UpDirection;
                    XYZ dimOrigin = bottomLeftPoint + leftDir * dis + bottomDir * dis;

                    // Level reference
                    Parameter levelParam = fi.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM);
                    if (levelParam == null) { TaskDialog.Show("Error", "Cannot read level parameter."); continue; }
                    Level level = doc.GetElement(levelParam.AsElementId()) as Level;
                    if (level == null) { TaskDialog.Show("Error", "Cannot retrieve level."); continue; }
                    Reference levelRef = level.GetPlaneReference();

                    double beamStartElev = fi.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION)?.AsDouble() ?? 0;
                    double beamEndElev = fi.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION)?.AsDouble() ?? 0;

                    // Mặt bê tông NGOÀI (named ưu tiên, sẽ fallback geometry nếu null). Lõi không lấy theo tên
                    // nữa — sẽ DÒ từ mặt ngoài vào trong (name-free).
                    Reference ref_LeftFace = fi.GetReferenceByName("c_Back_F") ?? fi.GetReferenceByName("c_Back");
                    Reference ref_RightFace = fi.GetReferenceByName("c_Front_F") ?? fi.GetReferenceByName("c_Front");
                    Reference ref_TopFace = fi.GetReferenceByName("フカシ天端");
                    Reference ref_BottomFace = fi.GetReferenceByName("c_Bottom_F") ?? fi.GetReferenceByName("c_Bottom");
                    Reference ref_CenterWidth = fi.GetReferenceByName("中心(正面/背面)");

                    Reference gridRef = GetIntersectingGridRef(doc, e, view);

                    // ── Mặt bê tông NGOÀI: ưu tiên tên, thiếu thì suy từ solid (name-free) ──
                    if (ref_LeftFace == null || ref_RightFace == null || ref_TopFace == null || ref_BottomFace == null)
                    {
                        ResolveBeamFaceRefs(fi, view,
                            out Reference oL, out Reference oR, out Reference oT, out Reference oB);
                        ref_LeftFace = ref_LeftFace ?? oL;
                        ref_RightFace = ref_RightFace ?? oR;
                        ref_TopFace = ref_TopFace ?? oT;
                        ref_BottomFace = ref_BottomFace ?? oB;
                    }

                    // ── Đường KẾT CẤU (lõi) cho detail: dò từ mặt bê tông ngoài VÀO TRONG, lấy ref gần nhất (dim≠0).
                    //    Cap = NỬA bề rộng/cao dầm (đo từ 2 mặt bê tông) → loại tâm & mặt đối diện. KHÔNG cần param.
                    XYZ wdir = view.ViewDirection.CrossProduct(view.UpDirection).Normalize();
                    XYZ hdir = XYZ.BasisZ;
                    List<Reference> candPool = GatherAllCandidates(doc, view, fi);
                    Reference struL = null, struR = null, struT = null, struB = null;
                    using (Transaction pt = new Transaction(doc, "probe struct line"))
                    {
                        pt.Start();
                        Plane pl = Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
                        view.SketchPlane = SketchPlane.Create(doc, pl);

                        double capW = HalfSpan(doc, view, ref_LeftFace, ref_RightFace, dimOrigin, wdir);
                        double capH = HalfSpan(doc, view, ref_TopFace, ref_BottomFace, dimOrigin, hdir);

                        struL = NearestInward(doc, view, ref_LeftFace, capW, candPool, dimOrigin, wdir);
                        struR = NearestInward(doc, view, ref_RightFace, capW, candPool, dimOrigin, wdir);
                        struT = NearestInward(doc, view, ref_TopFace, capH, candPool, dimOrigin, hdir);
                        struB = NearestInward(doc, view, ref_BottomFace, capH, candPool, dimOrigin, hdir);
                        pt.RollBack();
                    }

                    // ── COVER: tự tìm thép đai hosted, lấy 4 cạnh ngoài cùng ─────────
                    TryGetBeamStirrupLegRefs(doc, view, fi, viewDir, vUp, vRt,
                        out Reference sLeft, out Reference sRight,
                        out Reference sTop, out Reference sBottom);

                    bool hasCoverW = (ref_LeftFace != null || ref_RightFace != null)
                                   && (sLeft != null || sRight != null);
                    bool hasCoverH = (ref_BottomFace != null || ref_TopFace != null)
                                   && (sBottom != null || sTop != null);

                    using (Transaction t = new Transaction(doc, "Dim RC Beam + Cover"))
                    {
                        t.Start();

                        Plane plane = Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin);
                        view.SketchPlane = SketchPlane.Create(doc, plane);

                        XYZ axisZ = XYZ.BasisZ;
                        XYZ rightDir = view.RightDirection.Normalize();
                        XYZ normalDir = view.ViewDirection.CrossProduct(view.UpDirection).Normalize();

                        // Đẩy các tầng dim dầm ra ngoài 1 khoảng khi có tầng cover trong cùng
                        XYZ wOff = -axisZ * dis * (hasCoverW ? 1 : 0);     // width dims đẩy xuống
                        XYZ hOff = -rightDir * dis * (hasCoverH ? 1 : 0);  // height dims đẩy sang trái

                        // Có detail = có dò ra đường kết cấu (struX), không phụ thuộc param nữa
                        bool hasWidthDetail = struL != null || struR != null;

                        Line line_WidthDetail = Line.CreateUnbound(dimOrigin + wOff, normalDir);

                        // Dim vị trí chiều rộng (LOC W)
                        XYZ origin_WidthLocation = (hasWidthDetail ? dimOrigin - axisZ * dis : dimOrigin) + wOff;
                        TryDim(doc, view, Line.CreateUnbound(origin_WidthLocation, normalDir),
                            ref_LeftFace, ref_RightFace, gridRef ?? ref_CenterWidth);

                        // ══ DIM CHIỀU RỘNG (W) ════════════════════════════════
                        // (bỏ qua nếu thiếu mặt lõi — TryDim yêu cầu mọi ref khác null)
                        bool widthDetailMade = false;
                        if (struL != null && struR != null)
                            widthDetailMade = TryDim(doc, view, line_WidthDetail,
                                ref_LeftFace, struL, struR, ref_RightFace) != null;
                        else if (struL != null)
                            widthDetailMade = TryDim(doc, view, line_WidthDetail,
                                ref_LeftFace, struL, ref_RightFace) != null;
                        else if (struR != null)
                            widthDetailMade = TryDim(doc, view, line_WidthDetail,
                                ref_LeftFace, struR, ref_RightFace) != null;

                        // Dim tổng chiều rộng (SUM W)
                        int shift_WidthTotal = widthDetailMade ? 2 : 1;
                        TryDim(doc, view,
                            Line.CreateUnbound(dimOrigin - shift_WidthTotal * axisZ * dis + wOff, normalDir),
                            ref_LeftFace, ref_RightFace);

                        // ══ DIM CHIỀU CAO (H) ════════════════════════════════
                        bool hasHeightDetail = struT != null || struB != null;

                        Line line_HeightDetail = Line.CreateUnbound(dimOrigin + hOff, axisZ);

                        if (struT != null && struB != null)
                            TryDim(doc, view, line_HeightDetail,
                                ref_TopFace, struT, struB, ref_BottomFace);
                        else if (struT != null)
                            TryDim(doc, view, line_HeightDetail,
                                ref_TopFace, struT, ref_BottomFace);
                        else if (struB != null)
                            TryDim(doc, view, line_HeightDetail,
                                ref_TopFace, struB, ref_BottomFace);

                        // Dim vị trí chiều cao (LOC H)
                        if (beamStartElev != 0 && beamEndElev != 0)
                        {
                            XYZ origin_HeightLocation = (hasHeightDetail ? dimOrigin - rightDir * dis : dimOrigin) + hOff;
                            Dimension dimHeightLocation = TryDim(doc, view,
                                Line.CreateUnbound(origin_HeightLocation, axisZ),
                                levelRef, ref_TopFace, ref_BottomFace);
                            if (dimHeightLocation != null) ;
                                //MyDimension.AdjustDimension(doc, dimHeightLocation, 0, disMin, scale, -1);
                        }

                        // ══ TẦNG COVER (trong cùng, sát dầm) ══════════════════
                        // Mỗi mặt lõi → thử cả 2 cạnh đai cùng phương, giữ dim NHỎ HƠN (cover thật),
                        // xoá dim lớn → không phụ thuộc hướng view bị lật.
                        CreateBestCoverDim(doc, view, ref_LeftFace, sLeft, sRight, dimOrigin, normalDir);
                        CreateBestCoverDim(doc, view, ref_RightFace, sLeft, sRight, dimOrigin, normalDir);
                        CreateBestCoverDim(doc, view, ref_BottomFace, sBottom, sTop, dimOrigin, axisZ);
                        CreateBestCoverDim(doc, view, ref_TopFace, sBottom, sTop, dimOrigin, axisZ);

                        t.Commit();
                    }
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    TaskDialog.Show("Error", ex.ToString());
                    break;
                }
            }

            return Result.Succeeded;
        }

        // ════════════════════════════════════════════════════════════════════
        // COVER — tìm cạnh ngoài cùng của thép đai hosted trong dầm
        // ════════════════════════════════════════════════════════════════════
        private static bool TryGetBeamStirrupLegRefs(
            Document doc, View view, Element beam, XYZ viewDir, XYZ vUp, XYZ vRt,
            out Reference sLeft, out Reference sRight,
            out Reference sTop, out Reference sBottom)
        {
            sLeft = sRight = sTop = sBottom = null;

            var candidates = new List<(XYZ mid, Reference r)>();
            try
            {
                RebarHostData rhd = RebarHostData.GetRebarHostData(beam);
                if (rhd == null) return false;

                Options opt = new Options
                {
                    ComputeReferences = true,
                    IncludeNonVisibleObjects = true,
                    View = view
                };

                foreach (Rebar rb in rhd.GetRebarsInHost())
                {
                    GeometryElement ge = rb.get_Geometry(opt);
                    if (ge != null)
                        CollectInPlaneLineRefs(doc, ge, viewDir, candidates);
                }
            }
            catch { return false; }

            if (candidates.Count == 0) return false;

            // Lấy cạnh ngoài cùng (cover = mặt đến thanh ngoài cùng)
            double rtD = double.MinValue, ltD = double.MaxValue;
            double topD = double.MinValue, botD = double.MaxValue;
            foreach (var (mid, r) in candidates)
            {
                double rd = mid.DotProduct(vRt);
                double ud = mid.DotProduct(vUp);
                if (rd > rtD) { rtD = rd; sRight = r; }
                if (rd < ltD) { ltD = rd; sLeft = r; }
                if (ud > topD) { topD = ud; sTop = r; }
                if (ud < botD) { botD = ud; sBottom = r; }
            }
            return sLeft != null || sRight != null || sTop != null || sBottom != null;
        }

        // ── Suy 4 mặt bê tông NGOÀI từ solid dầm — KHÔNG cần tên ref (fallback khi thiếu tên) ──
        //    Quét mọi mặt phẳng trong mặt cắt, phân loại theo pháp tuyến, lấy mặt CỰC BIÊN mỗi phía.
        private static void ResolveBeamFaceRefs(
            Element beam, View view,
            out Reference outerLeft, out Reference outerRight, out Reference outerTop, out Reference outerBottom)
        {
            outerLeft = outerRight = outerTop = outerBottom = null;

            XYZ vDir = view.ViewDirection.Normalize();
            XYZ vUp = view.UpDirection.Normalize();
            XYZ vRt = view.RightDirection.Normalize();

            double rtPos = double.MinValue, ltPos = double.MaxValue;
            double topPos = double.MinValue, botPos = double.MaxValue;

            // Không truyền View — View làm mất Reference trên instanced geometry.
            Options opt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true };
            GeometryElement ge = beam.get_Geometry(opt);
            if (ge == null) return;

            foreach (GeometryObject go in ge)
            {
                IEnumerable<Face> faces = null;
                Transform xf = Transform.Identity;

                if (go is Solid s && s.Faces.Size > 0)
                {
                    faces = s.Faces.Cast<Face>();
                }
                else if (go is GeometryInstance gi)
                {
                    xf = gi.Transform;
                    var list = new List<Face>();
                    foreach (GeometryObject so in gi.GetSymbolGeometry())
                        if (so is Solid ss)
                            foreach (Face f in ss.Faces) list.Add(f);
                    faces = list;
                }

                if (faces == null) continue;

                foreach (Face f in faces)
                {
                    if (!(f is PlanarFace pf) || pf.Reference == null) continue;
                    XYZ n = xf.OfVector(pf.FaceNormal).Normalize();
                    if (Math.Abs(n.DotProduct(vDir)) > 0.707) continue; // bỏ mặt quay về phía view
                    XYZ p = xf.OfPoint(pf.Origin);

                    double rd = n.DotProduct(vRt);
                    double ud = n.DotProduct(vUp);

                    if (Math.Abs(rd) >= Math.Abs(ud)) // mặt trái/phải
                    {
                        double pos = p.DotProduct(vRt);
                        if (rd > 0) { if (pos > rtPos) { rtPos = pos; outerRight = pf.Reference; } }
                        else { if (pos < ltPos) { ltPos = pos; outerLeft = pf.Reference; } }
                    }
                    else // mặt trên/dưới
                    {
                        double pos = p.DotProduct(vUp);
                        if (ud > 0) { if (pos > topPos) { topPos = pos; outerTop = pf.Reference; } }
                        else { if (pos < botPos) { botPos = pos; outerBottom = pf.Reference; } }
                    }
                }
            }
        }

        // Nửa khoảng cách giữa 2 mặt đối diện (ft). Fallback 200mm nếu không đo được.
        private static double HalfSpan(Document doc, View view, Reference a, Reference b, XYZ origin, XYZ dir)
        {
            double? span = ProbeVal(doc, view, a, b, origin, dir);
            return span.HasValue && span.Value > 2.0 / 304.8
                ? span.Value / 2.0 - 1.0 / 304.8   // trừ 1mm để loại đúng mặt phẳng tâm
                : 200.0 / 304.8;
        }

        // ── Pool ứng viên name-free: GetReferences (ref-plane) + mặt/cạnh/đường từ geometry ──
        private static List<Reference> GatherAllCandidates(Document doc, View view, FamilyInstance fi)
        {
            var pool = new List<Reference>();
            var seen = new HashSet<string>();
            Action<Reference> add = r =>
            {
                if (r == null) return;
                try
                {
                    string s = r.ConvertToStableRepresentation(doc);
                    if (!string.IsNullOrEmpty(s) && seen.Add(s)) pool.Add(r);
                }
                catch { }
            };

            // 1) Ref gắn built-in type
            foreach (FamilyInstanceReferenceType t in Enum.GetValues(typeof(FamilyInstanceReferenceType)))
            {
                IList<Reference> rs;
                try { rs = fi.GetReferences(t); } catch { continue; }
                if (rs != null) foreach (Reference r in rs) add(r);
            }

            // 2) MỌI reference plane có tên trong family (khám phá tên qua EditFamily) → GetReferenceByName.
            //    Bắt được các ref-plane chỉ-có-tên (vd s_Back) mà GetReferences/geometry bỏ sót.
            foreach (string nm in GetFamilyReferencePlaneNames(doc, fi))
            {
                try { add(fi.GetReferenceByName(nm)); } catch { }
            }

            // 3) Mặt/cạnh/đường từ geometry
            try
            {
                Options opt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true };
                GeometryElement ge = fi.get_Geometry(opt);
                if (ge != null) CollectGeomRefs(ge, add);
            }
            catch { }

            // 4) Geometry THEO VIEW — bắt thêm line vẽ trong family (vd nét đứt thể hiện lớp tăng,
            //    khi plane lớp tăng để "Not a Reference"). Dim vào line → không có grip mũi tên kéo.
            try
            {
                Options vopt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true, View = view };
                GeometryElement vge = fi.get_Geometry(vopt);
                if (vge != null) CollectGeomRefs(vge, add);
            }
            catch { }

            return pool;
        }

        // Cache theo Family.Id: tên mọi reference plane trong family (đọc 1 lần qua EditFamily).
        private static readonly Dictionary<long, List<string>> _refPlaneNameCache =
            new Dictionary<long, List<string>>();

        private static List<string> GetFamilyReferencePlaneNames(Document doc, FamilyInstance fi)
        {
            Family fam = fi.Symbol?.Family;
            if (fam == null) return new List<string>();

            long key = IdUtil.Val(fam.Id);
            if (_refPlaneNameCache.TryGetValue(key, out List<string> cached)) return cached;

            var names = new List<string>();
            try
            {
                if (fam.IsEditable)
                {
                    Document fdoc = doc.EditFamily(fam);
                    try
                    {
                        foreach (ReferencePlane rp in new FilteredElementCollector(fdoc)
                                     .OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>())
                        {
                            if (!string.IsNullOrEmpty(rp.Name)) names.Add(rp.Name);
                        }
                    }
                    finally { fdoc.Close(false); }
                }
            }
            catch { }

            _refPlaneNameCache[key] = names;
            return names;
        }

        private static void CollectGeomRefs(GeometryElement ge, Action<Reference> add)
        {
            foreach (GeometryObject go in ge)
            {
                if (go is GeometryInstance gi)
                {
                    GeometryElement sym = gi.GetSymbolGeometry();
                    if (sym != null) CollectGeomRefs(sym, add);
                }
                else if (go is Solid s)
                {
                    foreach (Face f in s.Faces) if (f is PlanarFace pf) add(pf.Reference);
                    foreach (Edge ed in s.Edges) if (ed.AsCurve() is Line) add(ed.Reference);
                }
                else if (go is Curve cv) add(cv.Reference);
            }
        }

        // Dò từ mặt ngoài VÀO TRONG: trả ref gần nhất có dim>0 và ≤ cap (bỏ ref trùng dim=0).
        // cap = nửa bề rộng/cao dầm (loại tâm & mặt đối diện) — name-free, không cần param.
        // ƯU TIÊN reference LINEAR (line/edge) hơn SURFACE (plane) khi cùng vị trí →
        // dim bắt vào line nét đứt, không hiện grip mũi tên kéo của weak-ref plane.
        private static Reference NearestInward(
            Document doc, View view, Reference outer, double cap,
            List<Reference> pool, XYZ origin, XYZ dir)
        {
            if (outer == null) return null;

            double tol = 1.0 / 304.8;
            double near = 2.0 / 304.8; // gom các ref ~cùng vị trí (line align vào plane)

            var hits = new List<(double d, Reference r, bool linear)>();
            foreach (Reference c in pool)
            {
                double? v = ProbeVal(doc, view, outer, c, origin, dir);
                if (!v.HasValue) continue;
                double d = v.Value;
                if (d <= tol || d > cap) continue;

                bool linear = false;
                try { linear = c.ElementReferenceType == ElementReferenceType.REFERENCE_TYPE_LINEAR; }
                catch { }
                hits.Add((d, c, linear));
            }
            if (hits.Count == 0) return null;

            double dMin = double.MaxValue;
            foreach (var h in hits) if (h.d < dMin) dMin = h.d;

            // Trong cụm gần nhất (±near): chọn LINEAR trước, rồi gần hơn trước.
            Reference best = null; bool bestLinear = false; double bestD = double.MaxValue;
            foreach (var h in hits)
            {
                if (h.d > dMin + near) continue;
                bool better = (h.linear && !bestLinear)                    // line thắng plane
                           || (h.linear == bestLinear && h.d < bestD);     // cùng loại → gần hơn
                if (best == null || better) { best = h.r; bestLinear = h.linear; bestD = h.d; }
            }
            return best;
        }

        // Duyệt geometry (đệ quy qua GeometryInstance), thu các đoạn Line nằm trong mặt phẳng cắt
        // kèm Reference dimension được. Line trực tiếp (rebar dạng line) hoặc edge thẳng của solid.
        private static void CollectInPlaneLineRefs(
            Document doc, GeometryElement ge, XYZ viewDir,
            List<(XYZ mid, Reference r)> candidates)
        {
            foreach (GeometryObject go in ge)
            {
                if (go is GeometryInstance gi)
                {
                    GeometryElement ig = gi.GetInstanceGeometry();
                    if (ig != null) CollectInPlaneLineRefs(doc, ig, viewDir, candidates);
                }
                else if (go is Line ln)
                {
                    XYZ dir = (ln.GetEndPoint(1) - ln.GetEndPoint(0)).Normalize();
                    if (Math.Abs(dir.DotProduct(viewDir)) > 0.5) continue;
                    Reference r = ln.Reference;
                    if (r == null || !IsRefValid(doc, r)) continue;
                    candidates.Add((ln.Evaluate(0.5, true), r));
                }
                else if (go is Solid sol)
                {
                    foreach (Edge edge in sol.Edges)
                    {
                        if (!(edge.AsCurve() is Line eln)) continue;
                        XYZ dir = (eln.GetEndPoint(1) - eln.GetEndPoint(0)).Normalize();
                        if (Math.Abs(dir.DotProduct(viewDir)) > 0.5) continue;
                        Reference r = edge.Reference;
                        if (r == null || !IsRefValid(doc, r)) continue;
                        candidates.Add((eln.Evaluate(0.5, true), r));
                    }
                }
            }
        }

        // Tạo cover cho 1 mặt lõi: thử cả 2 cạnh đai cùng phương, giữ dim NHỎ HƠN (cover thật).
        private static void CreateBestCoverDim(Document doc, View view, Reference face,
            Reference legA, Reference legB, XYZ origin, XYZ dir)
        {
            if (face == null) return;

            Dimension dA = MakeOneDim(doc, view, face, legA, origin, dir);
            Dimension dB = (legB != null && !ReferenceEquals(legA, legB))
                ? MakeOneDim(doc, view, face, legB, origin, dir) : null;

            if (dA == null) return;       // không tạo được gì
            if (dB == null) return;       // chỉ 1 lựa chọn → giữ dA

            doc.Regenerate();             // để Dimension.Value được tính
            double vA = dA.Value ?? double.MaxValue;
            double vB = dB.Value ?? double.MaxValue;
            if (vA <= vB) doc.Delete(dB.Id); else doc.Delete(dA.Id);
        }

        private static Dimension MakeOneDim(Document doc, View view,
            Reference a, Reference b, XYZ origin, XYZ dir)
        {
            if (a == null || b == null) return null;
            ReferenceArray refs = new ReferenceArray();
            refs.Append(a);
            refs.Append(b);
            try { return doc.Create.NewDimension(view, Line.CreateUnbound(origin, dir), refs); }
            catch { return null; }
        }

        // Giá trị dim [a,b] (feet) hoặc null nếu không tạo được (probe trong transaction tạm).
        private static double? ProbeVal(Document doc, View view, Reference a, Reference b, XYZ origin, XYZ dir)
        {
            Dimension d = MakeOneDim(doc, view, a, b, origin, dir);
            if (d == null) return null;
            doc.Regenerate();
            return d.Value;
        }

        // Tạo dim an toàn: yêu cầu TẤT CẢ ref truyền vào đều non-null (thiếu 1 ref → bỏ qua, không crash).
        private static Dimension TryDim(Document doc, View view, Line line, params Reference[] refs)
        {
            if (refs == null || refs.Length < 2) return null;
            ReferenceArray ra = new ReferenceArray();
            foreach (Reference r in refs)
            {
                if (r == null) return null;
                ra.Append(r);
            }
            try { return doc.Create.NewDimension(view, line, ra); }
            catch { return null; }
        }

        private static bool IsRefValid(Document doc, Reference r)
        {
            if (r == null) return false;
            try
            {
                string s = r.ConvertToStableRepresentation(doc);
                return !string.IsNullOrEmpty(s)
                    && Reference.ParseFromStableRepresentation(doc, s) != null;
            }
            catch { return false; }
        }

        // ════════════════════════════════════════════════════════════════════
        // Helpers (sao chép từ koike_DimFramings302_Section)
        // ════════════════════════════════════════════════════════════════════
        private static void EnsureViewWorkPlane(Document doc, View view)
        {
            if (view.SketchPlane != null) return;
            using (Transaction tx = new Transaction(doc, "Set View Work Plane"))
            {
                tx.Start();
                Plane plane = Plane.CreateByNormalAndOrigin(view.ViewDirection, XYZ.Zero);

                view.SketchPlane = SketchPlane.Create(doc, plane);
                tx.Commit();
            }
        }

        private static Reference GetIntersectingGridRef(Document doc, Element beam, View view)
        {
            XYZ viewDir = view.ViewDirection.Normalize();
            foreach (Grid grid in MyGeometry.GetIntersectingGrids(doc, beam))
            {
                if (grid.Curve is Line gridLine &&
                    vectorUtil.IsParallel(viewDir, gridLine.Direction.Normalize()))
                {
                    return new Reference(grid);
                }
            }
            return null;
        }
    }
}
