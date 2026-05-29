using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    /// <summary>
    /// Lọc chỉ cho phép chọn Floor khi pick
    /// </summary>
    public class FloorSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is Floor;
        public bool AllowReference(Reference reference, XYZ position) => false;
    }

    /// <summary>
    /// Command đồng bộ slope arrow từ sàn mẫu sang nhiều sàn đích.
    /// Flow: Pick sàn mẫu → Pick nhiều sàn đích → Sync slope arrows tự động.
    ///
    /// Cơ chế:
    /// - Đọc tất cả Slope Arrow (ModelCurve có FamilySymbol là slope arrow) thuộc sàn mẫu
    ///   thông qua SubElements của sàn.
    /// - Với mỗi sàn đích: tìm slope arrow tương ứng (theo vị trí tương đối trong boundary),
    ///   sau đó cập nhật parameter "Specify" / tail offset / head offset cho khớp với mẫu.
    /// - KHÔNG xóa hay vẽ lại sketch — chỉ edit parameter của slope arrow hiện có.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class SyncFloorSlopeCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiApp = commandData.Application;
            UIDocument uiDoc = uiApp.ActiveUIDocument;
            Document doc = uiDoc.Document;

            try
            {
                // ── BƯỚC 1: Pick sàn mẫu ──────────────────────────────────────────────
                TaskDialog.Show("Sync Floor Slope",
                    "Bước 1/2: Click chọn SÀN MẪU (sàn có slope arrow đúng).");

                Reference sourceRef;
                try
                {
                    sourceRef = uiDoc.Selection.PickObject(
                        ObjectType.Element,
                        new FloorSelectionFilter(),
                        "Chọn SÀN MẪU rồi nhấn Esc hoặc Enter để tiếp tục");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }

                Floor sourceFloor = doc.GetElement(sourceRef) as Floor;
                if (sourceFloor == null)
                {
                    message = "Phần tử chọn không phải Floor.";
                    return Result.Failed;
                }

                // Đọc slope arrow data từ sàn mẫu
                SlopeArrowData sourceSlope = ExtractSlopeArrowData(doc, sourceFloor);
                if (sourceSlope == null)
                {
                    TaskDialog.Show("Thông báo",
                        "Sàn mẫu không có Slope Arrow.\n" +
                        "Hãy vào Edit Floor → vẽ slope arrow trước.");
                    return Result.Failed;
                }

                // ── BƯỚC 2: Pick nhiều sàn đích ───────────────────────────────────────
                TaskDialog.Show("Sync Floor Slope",
                    "Bước 2/2: Giữ Ctrl và click chọn các SÀN ĐÍCH cần đồng bộ.\n" +
                    "Nhấn Finish (nút xanh) khi chọn xong.");

                IList<Reference> targetRefs;
                try
                {
                    targetRefs = uiDoc.Selection.PickObjects(
                        ObjectType.Element,
                        new FloorSelectionFilter(),
                        "Chọn các SÀN ĐÍCH (Ctrl+click nhiều sàn), nhấn Finish khi xong");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    return Result.Cancelled;
                }

                if (targetRefs == null || targetRefs.Count == 0)
                {
                    TaskDialog.Show("Thông báo", "Không có sàn đích nào được chọn.");
                    return Result.Cancelled;
                }

                // ── BƯỚC 3: Sync slope arrow sang từng sàn đích ───────────────────────
                int successCount = 0;
                int skipCount = 0;
                var errorMessages = new List<string>();

                using (Transaction tx = new Transaction(doc, "Sync Floor Slope Arrows"))
                {
                    tx.Start();

                    foreach (Reference targetRef in targetRefs)
                    {
                        Floor targetFloor = doc.GetElement(targetRef) as Floor;
                        if (targetFloor == null || targetFloor.Id == sourceFloor.Id)
                        {
                            skipCount++;
                            continue;
                        }

                        try
                        {
                            bool ok = ApplySlopeArrowData(doc, targetFloor, sourceSlope);
                            if (ok) successCount++;
                            else
                            {
                                skipCount++;
                                errorMessages.Add($"Floor Id {targetFloor.Id}: không tìm thấy slope arrow.");
                            }
                        }
                        catch (Exception ex)
                        {
                            errorMessages.Add($"Floor Id {targetFloor.Id}: {ex.Message}");
                            skipCount++;
                        }
                    }

                    tx.Commit();
                }

                // ── Báo kết quả ───────────────────────────────────────────────────────
                string resultMsg = $"✅ Đồng bộ thành công: {successCount} sàn\n";
                if (skipCount > 0)
                    resultMsg += $"⚠️ Bỏ qua / lỗi: {skipCount} sàn\n";
                if (errorMessages.Count > 0)
                    resultMsg += "\nChi tiết:\n" + string.Join("\n", errorMessages);

                TaskDialog.Show("Sync Floor Slope - Hoàn tất", resultMsg);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return Result.Failed;
            }
        }

        // ════════════════════════════════════════════════════════════════════════════
        //  DATA MODEL
        // ════════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Chứa toàn bộ thông tin slope arrow cần copy sang sàn đích.
        /// </summary>
        private class SlopeArrowData
        {
            // Vị trí tương đối của tail/head so với bounding box của sàn (0..1)
            // → dùng để map sang sàn đích có kích thước khác
            public XYZ TailPointRelative { get; set; }   // điểm gốc mũi tên (tail)
            public XYZ HeadPointRelative { get; set; }   // điểm đầu mũi tên (head)

            // Offset cao độ
            public double TailHeightOffset { get; set; } // "Height Offset at Tail"
            public double HeadHeightOffset { get; set; } // "Height Offset at Head"  (nếu dùng)

            // Specify level or slope
            public int SpecifyValue { get; set; }        // 0 = Slope, 1 = Height at Head

            // Slope value (khi Specify = Slope)
            public double SlopeValue { get; set; }

            // Id của slope arrow element (ModelCurve) trong sàn mẫu
            public ElementId SourceArrowId { get; set; }

            // Bounding box sàn mẫu (để tính tọa độ tương đối)
            public BoundingBoxXYZ SourceBBox { get; set; }
        }

        // ════════════════════════════════════════════════════════════════════════════
        //  ĐỌC SLOPE ARROW TỪ SÀN MẪU
        // ════════════════════════════════════════════════════════════════════════════

        private SlopeArrowData ExtractSlopeArrowData(Document doc, Floor floor)
        {
            // Slope arrow nằm trong Sketch của floor, là ModelCurve có category = Lines
            // và có parameter "Slope Arrow" hoặc thuộc sketch sub-element
            ModelCurve arrowCurve = FindSlopeArrow(doc, floor);
            if (arrowCurve == null) return null;

            BoundingBoxXYZ bbox = floor.get_BoundingBox(null);

            // Lấy geometry của đường mũi tên
            Line arrowLine = arrowCurve.GeometryCurve as Line;
            if (arrowLine == null) return null;

            XYZ tail = arrowLine.GetEndPoint(0);
            XYZ head = arrowLine.GetEndPoint(1);

            // Tính tọa độ tương đối so với bbox
            XYZ tailRel = ToRelative(tail, bbox);
            XYZ headRel = ToRelative(head, bbox);

            // Đọc các parameter của slope arrow
            Parameter pSpecify = arrowCurve.LookupParameter("Specify");
            Parameter pTailOffset = arrowCurve.LookupParameter("Height Offset at Tail");
            Parameter pHeadOffset = arrowCurve.LookupParameter("Height Offset at Head");
            Parameter pSlope = arrowCurve.LookupParameter("Slope");

            return new SlopeArrowData
            {
                TailPointRelative = tailRel,
                HeadPointRelative = headRel,
                TailHeightOffset = pTailOffset?.AsDouble() ?? 0.0,
                HeadHeightOffset = pHeadOffset?.AsDouble() ?? 0.0,
                SpecifyValue = pSpecify?.AsInteger() ?? 0,
                SlopeValue = pSlope?.AsDouble() ?? 0.0,
                SourceArrowId = arrowCurve.Id,
                SourceBBox = bbox
            };
        }

        // ════════════════════════════════════════════════════════════════════════════
        //  ÁP DỤNG SLOPE ARROW LÊN SÀN ĐÍCH
        // ════════════════════════════════════════════════════════════════════════════

        private bool ApplySlopeArrowData(Document doc, Floor targetFloor, SlopeArrowData src)
        {
            ModelCurve targetArrow = FindSlopeArrow(doc, targetFloor);
            if (targetArrow == null) return false;

            BoundingBoxXYZ targetBBox = targetFloor.get_BoundingBox(null);

            // Tính lại tọa độ tuyệt đối của tail/head trên sàn đích
            // (dựa vào tọa độ tương đối từ sàn mẫu + bbox sàn đích)
            XYZ newTail = FromRelative(src.TailPointRelative, targetBBox);
            XYZ newHead = FromRelative(src.HeadPointRelative, targetBBox);

            // Cập nhật geometry của slope arrow (dịch chuyển đường line)
            Line existingLine = targetArrow.GeometryCurve as Line;
            if (existingLine != null)
            {
                // Giữ nguyên Y (vì các sàn kế nhau theo Y), chỉ cập nhật X theo mẫu
                XYZ existTail = existingLine.GetEndPoint(0);
                XYZ existHead = existingLine.GetEndPoint(1);

                // Chỉ đồng bộ tọa độ X (hướng dốc), giữ nguyên Y và Z hiện tại của sàn đích
                XYZ updatedTail = new XYZ(newTail.X, existTail.Y, existTail.Z);
                XYZ updatedHead = new XYZ(newHead.X, existHead.Y, existHead.Z);

                Line newLine = Line.CreateBound(updatedTail, updatedHead);
                targetArrow.SetGeometryCurve(newLine, false);
            }

            // ── Cập nhật parameters ──────────────────────────────────────────────
            SetParameterIfExists(targetArrow, "Specify", src.SpecifyValue);
            SetParameterIfExists(targetArrow, "Height Offset at Tail", src.TailHeightOffset);

            if (src.SpecifyValue == 1) // Specify = Height at Head
            {
                SetParameterIfExists(targetArrow, "Height Offset at Head", src.HeadHeightOffset);
            }
            else // Specify = Slope
            {
                SetParameterIfExists(targetArrow, "Slope", src.SlopeValue);
            }

            return true;
        }

        // ════════════════════════════════════════════════════════════════════════════
        //  TÌM SLOPE ARROW TRONG SKETCH CỦA FLOOR
        // ════════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Tìm ModelCurve là slope arrow trong sketch của Floor.
        /// Slope arrow trong Revit là ModelCurve thuộc sketch, có sub-category
        /// "Slope Arrow" hoặc có parameter "Slope" / "Height Offset at Tail".
        /// </summary>
        private ModelCurve FindSlopeArrow(Document doc, Floor floor)
        {
            // Lấy tất cả sub-element của floor (bao gồm sketch elements)
            IList<Subelement> subElements = floor.GetSubelements();

            // Thử qua sub-elements trước
            if (subElements != null)
            {
                foreach (Subelement sub in subElements)
                {
                    Element el = sub.Element;
                    if (el is ModelCurve mc && IsSlopeArrow(mc))
                        return mc;
                }
            }

            // Fallback: filter toàn bộ document tìm ModelCurve gần sàn này
            // (một số version Revit không trả sub-elements đầy đủ)
            BoundingBoxXYZ bbox = floor.get_BoundingBox(null);
            if (bbox == null) return null;

            BoundingBoxIntersectsFilter bboxFilter = new BoundingBoxIntersectsFilter(
                new Outline(bbox.Min - new XYZ(0.1, 0.1, 1.0),
                            bbox.Max + new XYZ(0.1, 0.1, 1.0)));

            var candidates = new FilteredElementCollector(doc)
                .OfClass(typeof(CurveElement))
                .WherePasses(bboxFilter)
                .OfType<ModelCurve>()
                .Where(IsSlopeArrow)
                .ToList();

            // Nếu có nhiều, lấy cái nằm trong vùng bounding box của sàn
            return candidates.FirstOrDefault(mc =>
            {
                Line l = mc.GeometryCurve as Line;
                if (l == null) return false;
                XYZ mid = l.Evaluate(0.5, true);
                return IsPointInBBox(mid, bbox);
            });
        }

        /// <summary>
        /// Kiểm tra ModelCurve có phải slope arrow không
        /// dựa theo sub-category hoặc parameter đặc trưng.
        /// </summary>
        private bool IsSlopeArrow(ModelCurve mc)
        {
            if (mc == null) return false;

            // Cách 1: kiểm tra sub-category name
            Category cat = mc.Category;
            if (cat != null)
            {
                string catName = cat.Name.ToLower();
                if (catName.Contains("slope") || catName.Contains("arrow"))
                    return true;
            }

            // Cách 2: kiểm tra sự tồn tại của parameter đặc trưng
            if (mc.LookupParameter("Height Offset at Tail") != null)
                return true;
            if (mc.LookupParameter("Slope") != null &&
                mc.LookupParameter("Specify") != null)
                return true;

            return false;
        }

        // ════════════════════════════════════════════════════════════════════════════
        //  HELPER: TỌA ĐỘ TƯƠNG ĐỐI
        // ════════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Chuyển điểm tuyệt đối → tương đối (0..1) trong bounding box.
        /// </summary>
        private XYZ ToRelative(XYZ point, BoundingBoxXYZ bbox)
        {
            double dx = bbox.Max.X - bbox.Min.X;
            double dy = bbox.Max.Y - bbox.Min.Y;
            double dz = bbox.Max.Z - bbox.Min.Z;

            return new XYZ(
                dx > 1e-6 ? (point.X - bbox.Min.X) / dx : 0.5,
                dy > 1e-6 ? (point.Y - bbox.Min.Y) / dy : 0.5,
                dz > 1e-6 ? (point.Z - bbox.Min.Z) / dz : 0.0
            );
        }

        /// <summary>
        /// Chuyển tọa độ tương đối → tuyệt đối trong bounding box đích.
        /// </summary>
        private XYZ FromRelative(XYZ rel, BoundingBoxXYZ bbox)
        {
            return new XYZ(
                bbox.Min.X + rel.X * (bbox.Max.X - bbox.Min.X),
                bbox.Min.Y + rel.Y * (bbox.Max.Y - bbox.Min.Y),
                bbox.Min.Z + rel.Z * (bbox.Max.Z - bbox.Min.Z)
            );
        }

        private bool IsPointInBBox(XYZ pt, BoundingBoxXYZ bbox)
        {
            return pt.X >= bbox.Min.X - 0.5 && pt.X <= bbox.Max.X + 0.5 &&
                   pt.Y >= bbox.Min.Y - 0.5 && pt.Y <= bbox.Max.Y + 0.5;
        }

        // ════════════════════════════════════════════════════════════════════════════
        //  HELPER: SET PARAMETER AN TOÀN
        // ════════════════════════════════════════════════════════════════════════════

        private void SetParameterIfExists(Element el, string paramName, double value)
        {
            Parameter p = el.LookupParameter(paramName);
            if (p != null && !p.IsReadOnly)
                p.Set(value);
        }

        private void SetParameterIfExists(Element el, string paramName, int value)
        {
            Parameter p = el.LookupParameter(paramName);
            if (p != null && !p.IsReadOnly)
                p.Set(value);
        }
    }
}