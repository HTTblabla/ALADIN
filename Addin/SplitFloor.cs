using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace ALADIN
{
    // ═══════════════════════════════════════════════════════════════════════════
    //  PolygonSplitter  –  Giai đoạn 1: module hình học thuần
    //
    //  Input : - floorLoops  : outer loop + inner loops (lỗ) của sàn gốc
    //          - cutCurves   : các Line/Arc dùng để cắt
    //  Output: list of (outerLoop, list<innerLoop>) cho mỗi piece
    //
    //  Giả định working:
    //    • Mọi endpoint của cut curve nằm trên boundary (outer/inner loop)
    //      HOẶC trùng với endpoint của cut curve khác (node bậc >= 3).
    //    • Không có "đường cắt lửng" giữa không khí.
    //
    //  Thuật toán: Planar Arrangement Face Extraction
    //    1. Split mọi curve (boundary + cut) tại giao điểm → edge nhỏ
    //    2. Dựng đồ thị planar (DCEL-lite): vertex + half-edge
    //    3. Trace face bằng "next = góc nhỏ nhất theo CW so với incoming edge"
    //    4. Phân loại face (outer/hole), gán hole vào piece
    // ═══════════════════════════════════════════════════════════════════════════

    public class PolygonSplitter
    {
        // ── Tolerance ────────────────────────────────────────────────────────
        private const double Tol = 1e-6;          // spatial tolerance (feet)
        private const double AngleTol = 1e-9;     // angle tolerance (rad)

        // ── Public entry point ───────────────────────────────────────────────

        /// <summary>
        /// Chia một sàn (có thể có lỗ) thành nhiều piece theo các cut curves.
        /// </summary>
        /// <param name="floorLoops">
        ///   floorLoops[0] = outer loop (CCW khi nhìn từ trên),
        ///   floorLoops[1..] = inner loops / lỗ (CW)
        /// </param>
        /// <param name="cutCurves">Danh sách Line/Arc cắt sàn</param>
        /// <returns>Mỗi phần tử là (outerLoop, innerLoops) của 1 piece</returns>
        public static List<(CurveLoop outer, List<CurveLoop> holes)> Split(
            IList<CurveLoop> floorLoops,
            IList<Curve> cutCurves)
        {
            // 1. Thu thập tất cả curves (boundary + cut)
            var allCurves = new List<Curve>();
            foreach (var loop in floorLoops)
                foreach (var c in loop) allCurves.Add(c);
            foreach (var c in cutCurves) allCurves.Add(c);

            // 2. Tính giao điểm, chặt curve → edges
            var edges = SplitCurvesAtIntersections(allCurves);

            // 3. Dựng đồ thị planar (half-edge DCEL-lite)
            var graph = BuildPlanarGraph(edges);

            // 4. Trace faces
            var faces = TraceFaces(graph);

            // 5. Loại bỏ "unbounded face" (face bao ngoài cùng, diện tích âm lớn nhất)
            faces = FilterValidFaces(faces);

            // 6. Gán hole vào piece
            return AssignHolesToPieces(faces);
        }

        // ════════════════════════════════════════════════════════════════════
        //  STEP 1 – Split curves at all intersections
        // ════════════════════════════════════════════════════════════════════

        private static List<CurveSegment> SplitCurvesAtIntersections(List<Curve> curves)
        {
            // Thu thập tất cả giao điểm (kể cả đầu/cuối) trên mỗi curve
            // splitParams[i] = danh sách tham số t trên curves[i] cần chặt
            var splitParams = new List<HashSet<double>>();
            for (int i = 0; i < curves.Count; i++)
                splitParams.Add(new HashSet<double> { 0.0, 1.0 });

            for (int i = 0; i < curves.Count; i++)
            {
                for (int j = i + 1; j < curves.Count; j++)
                {
                    var pts = IntersectCurves(curves[i], curves[j]);
                    foreach (var (pi, pj) in pts)
                    {
                        splitParams[i].Add(pi);
                        splitParams[j].Add(pj);
                    }
                }
            }

            // Chặt mỗi curve thành các sub-segment
            var segments = new List<CurveSegment>();
            for (int i = 0; i < curves.Count; i++)
            {
                var ts = splitParams[i].OrderBy(t => t).ToList();
                for (int k = 0; k < ts.Count - 1; k++)
                {
                    double t0 = ts[k], t1 = ts[k + 1];
                    if (t1 - t0 < Tol) continue;

                    XYZ ptStart = curves[i].Evaluate(t0, true);
                    XYZ ptEnd = curves[i].Evaluate(t1, true);
                    if (ptStart.DistanceTo(ptEnd) < Tol) continue;

                    var sub = ExtractSubCurveByPoints(curves[i], ptStart, ptEnd);
                    if (sub == null) continue;

                    segments.Add(new CurveSegment(sub, ptStart, ptEnd));
                }
            }
            return segments;
        }

        // ── Giao điểm giữa 2 curve (trả về tham số chuẩn hoá [0,1]) ─────────

        private static List<(double tA, double tB)> IntersectCurves(Curve a, Curve b)
        {
            var result = new List<(double, double)>();

            try
            {
                var r = a.Intersect(b, out IntersectionResultArray ira);
                if (r == SetComparisonResult.Disjoint || ira == null) return result;

                foreach (IntersectionResult ir in ira)
                {
                    // XYZPoint là giao điểm trong 3D space
                    XYZ pt = ir.XYZPoint;

                    double rawA = ProjectPointOnCurve(a, pt);
                    double rawB = ProjectPointOnCurve(b, pt);

                    double tA = NormaliseParam(a, rawA);
                    double tB = NormaliseParam(b, rawB);
                    if (tA < -Tol || tA > 1 + Tol) continue;
                    if (tB < -Tol || tB > 1 + Tol) continue;
                    tA = Math.Max(0, Math.Min(1, tA));
                    tB = Math.Max(0, Math.Min(1, tB));
                    result.Add((tA, tB));
                }
            }
            catch { /* curves không giao nhau hoặc degenerate → bỏ qua */ }

            return result;
        }

        /// <summary>
        /// Project điểm pt lên curve c, trả về raw parameter trong domain của curve.
        /// Dùng Curve.Project() — signature đúng: IntersectionResult Project(XYZ point)
        /// </summary>
        private static double ProjectPointOnCurve(Curve c, XYZ pt)
        {
            try
            {
                // Revit API: IntersectionResult Curve.Project(XYZ point)
                IntersectionResult proj = c.Project(pt);
                if (proj != null)
                    return proj.Parameter;
            }
            catch { }

            // Fallback: brute-force sampling nếu Project() thất bại
            double bestParam = c.GetEndParameter(0);
            double minDist = double.MaxValue;
            double dom0 = c.GetEndParameter(0);
            double dom1 = c.GetEndParameter(1);
            const int n = 64;
            for (int i = 0; i <= n; i++)
            {
                double raw = dom0 + (double)i / n * (dom1 - dom0);
                XYZ p = c.Evaluate((double)i / n, true);
                double d = p.DistanceTo(pt);
                if (d < minDist) { minDist = d; bestParam = raw; }
            }
            return bestParam;
        }

        /// <summary>Chuyển tham số raw của Revit (domain bất kỳ) về [0,1]</summary>
        private static double NormaliseParam(Curve c, double rawT)
        {
            double t0 = c.GetEndParameter(0);
            double t1 = c.GetEndParameter(1);
            if (Math.Abs(t1 - t0) < 1e-12) return 0;
            return (rawT - t0) / (t1 - t0);
        }

        /// <summary>Lấy sub-curve từ tham số chuẩn hoá [t0,t1]</summary>
        private static Curve ExtractSubCurve(Curve c, double t0, double t1)
        {
            XYZ ptStart = c.Evaluate(t0, true);
            XYZ ptEnd = c.Evaluate(t1, true);
            return ExtractSubCurveByPoints(c, ptStart, ptEnd);
        }

        /// <summary>Tạo sub-curve giữa 2 điểm nằm trên curve c</summary>
        private static Curve ExtractSubCurveByPoints(Curve c, XYZ ptStart, XYZ ptEnd)
        {
            if (c is Line)
                return Line.CreateBound(ptStart, ptEnd);

            if (c is Arc arc)
            {
                // Tính góc tương ứng với 2 điểm trên arc
                XYZ center = arc.Center;
                XYZ axis = arc.Normal;
                XYZ xDir = (arc.GetEndPoint(0) - center).Normalize();
                XYZ yDir = axis.CrossProduct(xDir).Normalize();

                double AngleOf(XYZ p)
                {
                    XYZ v = (p - center).Normalize();
                    double cos = v.DotProduct(xDir);
                    double sin = v.DotProduct(yDir);
                    double a = Math.Atan2(sin, cos);
                    return a < 0 ? a + 2 * Math.PI : a;
                }

                double a0 = AngleOf(ptStart);
                double a1 = AngleOf(ptEnd);
                // Đảm bảo a1 > a0 theo chiều đi của arc gốc
                if (a1 < a0) a1 += 2 * Math.PI;

                return Arc.Create(center, arc.Radius, a0, a1, xDir, yDir);
            }

            return null;
        }

        // ════════════════════════════════════════════════════════════════════
        //  STEP 2 – Build planar graph (half-edge / DCEL-lite)
        // ════════════════════════════════════════════════════════════════════

        private static PlanarGraph BuildPlanarGraph(List<CurveSegment> segs)
        {
            var graph = new PlanarGraph();

            foreach (var seg in segs)
            {
                var vS = graph.GetOrCreateVertex(seg.Start);
                var vE = graph.GetOrCreateVertex(seg.End);

                // Mỗi segment → 2 half-edge ngược chiều
                var he1 = new HalfEdge { Curve = seg.Curve, From = vS, To = vE };
                var he2 = new HalfEdge { Curve = ReverseCurve(seg.Curve), From = vE, To = vS };
                he1.Twin = he2;
                he2.Twin = he1;

                vS.Outgoing.Add(he1);
                vE.Outgoing.Add(he2);

                graph.HalfEdges.Add(he1);
                graph.HalfEdges.Add(he2);
            }

            // Sort outgoing edges theo góc tại mỗi vertex
            foreach (var v in graph.Vertices)
                v.SortOutgoing();

            // Gán next half-edge: "next của he = twin của he có góc CW tiếp theo tại To"
            foreach (var he in graph.HalfEdges)
            {
                // Tại đỉnh To, tìm edge tiếp theo theo chiều CW của twin(he)
                he.Next = FindNext(he, graph);
            }

            return graph;
        }

        /// <summary>
        /// DCEL face traversal: khi đến đỉnh qua "incoming",
        /// next half-edge = outgoing tại đỉnh To có góc liền TRƯỚC twin(incoming)
        /// theo chiều ngược kim đồng hồ (CCW), tương đương liền sau theo CW.
        ///
        /// Giải thích:
        ///   • incoming đến đỉnh v
        ///   • twin(incoming) rời đỉnh v theo hướng ngược lại
        ///   • trong số các outgoing tại v, ta muốn edge có góc "ngay sau"
        ///     twin(incoming) theo CW (= ngay trước theo CCW)
        ///   • điều này đảm bảo trace face interior theo CCW
        /// </summary>
        private static HalfEdge FindNext(HalfEdge incoming, PlanarGraph graph)
        {
            var twin = incoming.Twin;   // rời khỏi đỉnh To
            var vertex = incoming.To;     // đỉnh đến

            var outgoing = vertex.SortedOutgoing; // sort theo góc CCW tăng dần
            if (outgoing.Count == 0) return null;

            int idx = outgoing.IndexOf(twin);
            if (idx < 0)
            {
                // Không tìm thấy twin trong sorted list → fallback: dùng edge đầu tiên
                return outgoing[0];
            }

            // Liền trước theo CCW = liền sau theo CW
            // idx - 1 (mod count): đây là edge "tiếp theo" trong face interior
            int nextIdx = (idx - 1 + outgoing.Count) % outgoing.Count;
            return outgoing[nextIdx];
        }

        private static Curve ReverseCurve(Curve c)
        {
            XYZ p0 = c.GetEndPoint(0);
            XYZ p1 = c.GetEndPoint(1);
            if (c is Line)
                return Line.CreateBound(p1, p0);
            if (c is Arc arc)
            {
                // Arc đảo chiều: hoán đổi start/end, giữ center + radius
                // Dùng CreateReversed nếu có, else tạo lại bằng 3 điểm đảo
                try { return arc.CreateReversed(); }
                catch
                {
                    XYZ mid = arc.Evaluate(0.5, true);
                    return Arc.Create(p1, p0, mid);
                }
            }
            try { return c.CreateReversed(); }
            catch { return c; }
        }

        // ════════════════════════════════════════════════════════════════════
        //  STEP 3 – Trace faces
        // ════════════════════════════════════════════════════════════════════

        private static List<TracedFace> TraceFaces(PlanarGraph graph)
        {
            var visited = new HashSet<HalfEdge>();
            var faces = new List<TracedFace>();

            foreach (var startHe in graph.HalfEdges)
            {
                if (visited.Contains(startHe)) continue;

                var loop = new List<HalfEdge>();
                var he = startHe;
                int guard = graph.HalfEdges.Count + 5;

                while (!visited.Contains(he) && guard-- > 0)
                {
                    visited.Add(he);
                    loop.Add(he);
                    he = he.Next;
                    if (he == null) break;
                }

                if (loop.Count < 2) continue;

                // Tính diện tích (signed) để phân biệt outer/hole
                double area = SignedArea(loop);
                var face = new TracedFace { HalfEdges = loop, SignedArea = area };
                faces.Add(face);
            }

            return faces;
        }

        /// <summary>
        /// Diện tích có dấu theo shoelace trên mặt phẳng XY (dùng tọa độ X,Y của Revit).
        /// Dương = CCW (outer), âm = CW (hole hoặc unbounded face ngoài cùng).
        /// </summary>
        private static double SignedArea(List<HalfEdge> loop)
        {
            double area = 0;
            foreach (var he in loop)
            {
                // Dùng mid-point rule cho cả Line lẫn Arc
                // Với arc, xấp xỉ bằng nhiều segment nhỏ
                var pts = SampleCurve(he.Curve, 8);
                for (int i = 0; i < pts.Count - 1; i++)
                {
                    var p0 = pts[i];
                    var p1 = pts[i + 1];
                    area += (p1.X - p0.X) * (p1.Y + p0.Y);
                }
            }
            return -area / 2.0; // âm vì công thức shoelace với Y xuống
        }

        private static List<XYZ> SampleCurve(Curve c, int n)
        {
            var pts = new List<XYZ>();
            for (int i = 0; i <= n; i++)
                pts.Add(c.Evaluate((double)i / n, true));
            return pts;
        }

        // ════════════════════════════════════════════════════════════════════
        //  STEP 4 – Lọc face hợp lệ (bỏ "unbounded outer face")
        // ════════════════════════════════════════════════════════════════════

        private static List<TracedFace> FilterValidFaces(List<TracedFace> faces)
        {
            if (!faces.Any()) return faces;

            // Face có diện tích âm lớn nhất (= âm nhất) là unbounded face ngoài cùng
            var mostNegative = faces.OrderBy(f => f.SignedArea).First();

            // Chỉ giữ face có diện tích dương (interior piece) và cực âm có thể là
            // hole nằm trong piece khác — nhưng ở đây ta giữ tất cả trừ unbounded
            return faces.Where(f => f != mostNegative && Math.Abs(f.SignedArea) > Tol * Tol)
                        .ToList();
        }

        // ════════════════════════════════════════════════════════════════════
        //  STEP 5 – Gán hole vào piece (point-in-polygon)
        // ════════════════════════════════════════════════════════════════════

        private static List<(CurveLoop outer, List<CurveLoop> holes)> AssignHolesToPieces(
            List<TracedFace> faces)
        {
            // Outer pieces: diện tích dương (CCW)
            var outers = faces.Where(f => f.SignedArea > 0).ToList();
            // Holes: diện tích âm (CW)
            var holes = faces.Where(f => f.SignedArea < 0).ToList();

            // Convert faces → CurveLoop
            CurveLoop ToLoop(TracedFace face)
            {
                var cl = new CurveLoop();
                foreach (var he in face.HalfEdges)
                    cl.Append(he.Curve);
                return cl;
            }

            var result = new List<(CurveLoop, List<CurveLoop>)>();

            foreach (var outer in outers)
            {
                var outerLoop = ToLoop(outer);
                var outerPt = outer.HalfEdges[0].Curve.GetEndPoint(0);
                var assignedHoles = new List<CurveLoop>();

                foreach (var hole in holes)
                {
                    // Lấy 1 điểm bất kỳ trong hole và kiểm tra nó có nằm trong outer không
                    var holePt = hole.HalfEdges[0].Curve.GetEndPoint(0);
                    if (PointInCurveLoop(holePt, outer))
                        assignedHoles.Add(ToLoop(hole));
                }

                result.Add((outerLoop, assignedHoles));
            }

            return result;
        }

        /// <summary>
        /// Ray-casting 2D: kiểm tra điểm pt có nằm trong face không.
        /// </summary>
        private static bool PointInCurveLoop(XYZ pt, TracedFace face)
        {
            // Thu thập sample points trên boundary của face
            var boundary = new List<XYZ>();
            foreach (var he in face.HalfEdges)
            {
                var pts = SampleCurve(he.Curve, 16);
                boundary.AddRange(pts.Take(pts.Count - 1));
            }

            // Ray-casting theo hướng +X
            int crossings = 0;
            for (int i = 0; i < boundary.Count; i++)
            {
                var a = boundary[i];
                var b = boundary[(i + 1) % boundary.Count];

                if ((a.Y <= pt.Y && b.Y > pt.Y) || (b.Y <= pt.Y && a.Y > pt.Y))
                {
                    double xIntersect = a.X + (pt.Y - a.Y) / (b.Y - a.Y) * (b.X - a.X);
                    if (pt.X < xIntersect)
                        crossings++;
                }
            }

            return (crossings % 2) == 1;
        }

        // ════════════════════════════════════════════════════════════════════
        //  Helper types
        // ════════════════════════════════════════════════════════════════════

        private class CurveSegment
        {
            public Curve Curve;
            public XYZ Start;
            public XYZ End;
            public CurveSegment(Curve c, XYZ s, XYZ e) { Curve = c; Start = s; End = e; }
        }

        private class PlanarVertex
        {
            public XYZ Position;
            public List<HalfEdge> Outgoing = new List<HalfEdge>();
            public List<HalfEdge> SortedOutgoing = new List<HalfEdge>();

            public void SortOutgoing()
            {
                // Sort theo góc của tangent đầu mỗi outgoing edge tại vertex
                SortedOutgoing = Outgoing
                    .OrderBy(he => StartAngle(he))
                    .ToList();
            }

            private double StartAngle(HalfEdge he)
            {
                // Tangent tại đầu curve (normalised)
                XYZ tangent = CurveTangentAtStart(he.Curve);
                return Math.Atan2(tangent.Y, tangent.X);
            }
        }

        private class HalfEdge
        {
            public Curve Curve;
            public PlanarVertex From;
            public PlanarVertex To;
            public HalfEdge Twin;
            public HalfEdge Next;
        }

        private class PlanarGraph
        {
            public List<PlanarVertex> Vertices = new List<PlanarVertex>();
            public List<HalfEdge> HalfEdges = new List<HalfEdge>();

            private Dictionary<string, PlanarVertex> _vtxMap = new Dictionary<string, PlanarVertex>();

            public PlanarVertex GetOrCreateVertex(XYZ pt)
            {
                string key = VertexKey(pt);
                if (_vtxMap.TryGetValue(key, out var v)) return v;
                v = new PlanarVertex { Position = pt };
                _vtxMap[key] = v;
                Vertices.Add(v);
                return v;
            }

            private static string VertexKey(XYZ p)
            {
                double snap = 1e-5;
                long ix = (long)Math.Round(p.X / snap);
                long iy = (long)Math.Round(p.Y / snap);
                long iz = (long)Math.Round(p.Z / snap);
                return $"{ix},{iy},{iz}";
            }
        }

        private class TracedFace
        {
            public List<HalfEdge> HalfEdges;
            public double SignedArea;
        }

        // ════════════════════════════════════════════════════════════════════
        //  Geometry utilities
        // ════════════════════════════════════════════════════════════════════

        /// <summary>Tangent chuẩn hoá tại điểm đầu của curve</summary>
        private static XYZ CurveTangentAtStart(Curve c)
        {
            // ComputeDerivatives(param, normalised=true)
            Transform t = c.ComputeDerivatives(0, true);
            XYZ basisX = t.BasisX;
            return basisX.GetLength() > 1e-10 ? basisX.Normalize() : XYZ.BasisX;
        }
    }

    // =========================================================================
    //  PolygonSplitterTests  –  Unit test chạy trong AddinManager/RevitPythonShell
    //  Cách dùng: gọi PolygonSplitterTests.RunAll() từ IExternalCommand
    // =========================================================================

    public static class PolygonSplitterTests
    {
        public static string RunAll()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== PolygonSplitter Tests ===\n");

            sb.AppendLine(TestSimpleRectangleSplitByLine());
            sb.AppendLine(TestRectangleSplitIntoThree());
            sb.AppendLine(TestRectangleWithHoleSplit());
            sb.AppendLine(TestArcCut());

            return sb.ToString();
        }

        // ── Test 1: Hình chữ nhật cắt 1 đường thẳng ngang → 2 piece ─────────
        private static string TestSimpleRectangleSplitByLine()
        {
            try
            {
                // Outer loop: hình chữ nhật 10×4 (feet)
                var outer = MakeRectLoop(0, 0, 10, 4);

                // Cut line: ngang y=2
                var cut = Line.CreateBound(new XYZ(0, 2, 0), new XYZ(10, 2, 0));

                var result = PolygonSplitter.Split(
                    new List<CurveLoop> { outer },
                    new List<Curve> { cut });

                bool ok = result.Count == 2
                       && result.All(r => r.holes.Count == 0);

                return ok
                    ? "✓ Test1 PASS: 1 cut → 2 pieces, no holes"
                    : $"✗ Test1 FAIL: got {result.Count} pieces";
            }
            catch (Exception ex)
            {
                return $"✗ Test1 EXCEPTION: {ex.Message}";
            }
        }

        // ── Test 2: Hình chữ nhật cắt 2 đường → 3 piece ─────────────────────
        private static string TestRectangleSplitIntoThree()
        {
            try
            {
                var outer = MakeRectLoop(0, 0, 12, 6);
                var cut1 = Line.CreateBound(new XYZ(4, 0, 0), new XYZ(4, 6, 0));
                var cut2 = Line.CreateBound(new XYZ(8, 0, 0), new XYZ(8, 6, 0));

                var result = PolygonSplitter.Split(
                    new List<CurveLoop> { outer },
                    new List<Curve> { cut1, cut2 });

                bool ok = result.Count == 3;
                return ok
                    ? "✓ Test2 PASS: 2 cuts → 3 pieces"
                    : $"✗ Test2 FAIL: got {result.Count} pieces";
            }
            catch (Exception ex)
            {
                return $"✗ Test2 EXCEPTION: {ex.Message}";
            }
        }

        // ── Test 3: Sàn có lỗ, cắt ngang – lỗ phải nằm đúng piece ──────────
        private static string TestRectangleWithHoleSplit()
        {
            try
            {
                // Outer: 10×8
                var outer = MakeRectLoop(0, 0, 10, 8);
                // Inner hole: 2×2 ở góc phần trên (y=5..7)
                var hole = MakeRectLoop(3, 5, 5, 7, clockwise: true);

                // Cut ngang y=4 → 2 piece: bên dưới (không có lỗ) + bên trên (có lỗ)
                var cut = Line.CreateBound(new XYZ(0, 4, 0), new XYZ(10, 4, 0));

                var result = PolygonSplitter.Split(
                    new List<CurveLoop> { outer, hole },
                    new List<Curve> { cut });

                bool ok = result.Count == 2;
                // Piece chứa lỗ phải có 1 inner loop
                int piecesWithHole = result.Count(r => r.holes.Count == 1);
                ok = ok && piecesWithHole == 1;

                return ok
                    ? "✓ Test3 PASS: hole assigned to correct piece"
                    : $"✗ Test3 FAIL: pieces={result.Count}, holedPieces={piecesWithHole}";
            }
            catch (Exception ex)
            {
                return $"✗ Test3 EXCEPTION: {ex.Message}";
            }
        }

        // ── Test 4: Cắt bằng arc ─────────────────────────────────────────────
        private static string TestArcCut()
        {
            try
            {
                // Outer: hình chữ nhật 10×6
                var outer = MakeRectLoop(0, 0, 10, 6);

                // Arc nối (0,3) → (10,3) với bulge lên trên (center tại (5,3), r=5)
                var arc = Arc.Create(
                    new XYZ(0, 3, 0),
                    new XYZ(10, 3, 0),
                    new XYZ(5, 8, 0)); // midpoint trên arc

                var result = PolygonSplitter.Split(
                    new List<CurveLoop> { outer },
                    new List<Curve> { arc });

                bool ok = result.Count == 2;
                return ok
                    ? "✓ Test4 PASS: arc cut → 2 pieces"
                    : $"✗ Test4 FAIL: got {result.Count} pieces";
            }
            catch (Exception ex)
            {
                return $"✗ Test4 EXCEPTION: {ex.Message}";
            }
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        /// <summary>Tạo CurveLoop hình chữ nhật (CCW mặc định)</summary>
        private static CurveLoop MakeRectLoop(
            double x0, double y0, double x1, double y1,
            bool clockwise = false)
        {
            var pts = clockwise
                ? new[] {
                    new XYZ(x0,y0,0), new XYZ(x0,y1,0),
                    new XYZ(x1,y1,0), new XYZ(x1,y0,0) }
                : new[] {
                    new XYZ(x0,y0,0), new XYZ(x1,y0,0),
                    new XYZ(x1,y1,0), new XYZ(x0,y1,0) };

            var loop = new CurveLoop();
            for (int i = 0; i < pts.Length; i++)
                loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Length]));
            return loop;
        }
    }
}