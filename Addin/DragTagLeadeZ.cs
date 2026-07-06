using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using TextBox = System.Windows.Controls.TextBox;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class DragTagLeaderZOnlyCommand : IExternalCommand
    {
        // Giữ tham chiếu TĨNH để cửa sổ modeless + ExternalEvent không bị GC.
        private static DragTagLeaderSettingsWindow _window;
        private static ExternalEvent _externalEvent;
        private static DragTagLeaderEventHandler _handler;
        private static ExternalEvent _pickTplEvent;
        private static DragTagLeaderPickTemplateHandler _pickTplHandler;
        private static ExternalEvent _multiEvent;
        private static MultiTagMoveHandler _multiHandler;
        private static ExternalEvent _tagEvent;
        private static TagObjectsHandler _tagHandler;
        private static ExternalEvent _rebarSecEvent;
        private static TagRebarSectionHandler _rebarSecHandler;
        private static ExternalEvent _rebarTypeScanEvent;
        private static TagRebarTypeScanHandler _rebarTypeScanHandler;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                // Nếu cửa sổ đã mở => đưa lên trước, không tạo thêm bản mới.
                if (_window != null && _window.IsLoaded)
                {
                    _window.Activate();
                    return Result.Succeeded;
                }

                _handler = new DragTagLeaderEventHandler();
                _externalEvent = ExternalEvent.Create(_handler);

                _pickTplHandler = new DragTagLeaderPickTemplateHandler();
                _pickTplEvent = ExternalEvent.Create(_pickTplHandler);

                _multiHandler = new MultiTagMoveHandler();
                _multiEvent = ExternalEvent.Create(_multiHandler);

                _tagHandler = new TagObjectsHandler();
                _tagEvent = ExternalEvent.Create(_tagHandler);

                _rebarSecHandler = new TagRebarSectionHandler();
                _rebarSecEvent = ExternalEvent.Create(_rebarSecHandler);

                _rebarTypeScanHandler = new TagRebarTypeScanHandler();
                _rebarTypeScanEvent = ExternalEvent.Create(_rebarTypeScanHandler);

                _window = new DragTagLeaderSettingsWindow(_externalEvent, _pickTplEvent, _multiEvent, _tagEvent, _rebarSecEvent, _rebarTypeScanEvent);
                _rebarTypeScanHandler.OnResult = _window.PopulateRebarTypes;
                _pickTplHandler.Window = _window;   // để handler cập nhật nhãn ID sau khi chọn
                new System.Windows.Interop.WindowInteropHelper(_window)
                {
                    Owner = commandData.Application.MainWindowHandle
                };
                _window.Closed += (s, e) =>
                {
                    _externalEvent?.Dispose();
                    _pickTplEvent?.Dispose();
                    _multiEvent?.Dispose();
                    _tagEvent?.Dispose();
                    _rebarSecEvent?.Dispose();
                    _rebarTypeScanEvent?.Dispose();
                    _externalEvent = null;
                    _pickTplEvent = null;
                    _multiEvent = null;
                    _tagEvent = null;
                    _rebarSecEvent = null;
                    _rebarTypeScanEvent = null;
                    _handler = null;
                    _pickTplHandler = null;
                    _multiHandler = null;
                    _tagHandler = null;
                    _rebarSecHandler = null;
                    _rebarTypeScanHandler = null;
                    _window = null;
                };
                _window.Show();   // modeless

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog.Show("Exception", ex.ToString());
                return Result.Failed;
            }
        }
    }

    /// <summary>
    /// Handler chạy trong API context (qua ExternalEvent) khi bấm Run: thực hiện
    /// vòng lặp pick liên tục nhiều tag. Lấy document/view "tươi" mỗi lần chạy.
    /// </summary>
    public class DragTagLeaderEventHandler : IExternalEventHandler
    {
        /// <summary>True khi vòng lặp pick đang chạy. Để cửa sổ biết: bấm Run lúc
        /// này chỉ cập nhật settings (loop tự đọc lại), KHÔNG Raise thêm lần nữa.</summary>
        public static bool IsBusy;

        public string GetName() => "Drag Tag Leader Handler";

        public void Execute(UIApplication app)
        {
            UIDocument uidoc = app?.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("Drag Tag Leader", "Không có document đang mở.");
                return;
            }
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            IsBusy = true;
            try
            {
                // Đơn vị chiều dài của project (để quy đổi khoảng cách X) — cố định.
                ForgeTypeId lengthUnit = doc.GetUnits()
                    .GetFormatOptions(SpecTypeId.Length).GetUnitTypeId();

                XYZ rightDir = view.RightDirection.Normalize();
                XYZ upDir = view.UpDirection.Normalize();
                XYZ viewDir = view.ViewDirection.Normalize();

                var tagFilter = new IndependentTagSelectionFilter();

                // Vòng lặp làm LIÊN TỤC nhiều tag. Esc ở bước chọn tag => kết thúc.
                while (true)
                {
                    // 1) Chọn tag TRƯỚC (bước này không phụ thuộc settings).
                    Reference tagRef;
                    try
                    {
                        tagRef = uidoc.Selection.PickObject(ObjectType.Element, tagFilter,
                            "Pick Tag cần kéo leader – Esc để KẾT THÚC");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { break; }

                    IndependentTag tag = doc.GetElement(tagRef.ElementId) as IndependentTag;
                    if (tag == null) continue;

                    // Lấy TẤT CẢ reference được tag — tag có thể có nhiều leader.
                    var taggedRefs = tag.GetTaggedReferences()?.ToList();
                    if (taggedRefs == null || taggedRefs.Count == 0) continue;

                    // 2) Đọc settings SAU KHI đã chọn tag => mỗi tag chọn mới luôn
                    // dùng SETTING MỚI NHẤT (đổi trong cửa sổ rồi chọn tag tiếp là áp
                    // dụng ngay, kể cả các bước pick điểm phía sau & cách tính).
                    bool angleAuto = DragTagLeaderSettings.AngleAuto;
                    // Auto => luôn pick leader end (manual-style), KHÔNG dùng nhánh
                    // khoảng cách X cố định; elbow lấy theo Khoảng cách X, góc tự nối.
                    bool fixedXMode = !angleAuto && !DragTagLeaderSettings.ManualMode;
                    LeaderEndMode leaderMode = DragTagLeaderSettings.LeaderMode;
                    bool leaderEndKeep = DragTagLeaderSettings.LeaderEndKeep;
                    bool leaderOnLeft = DragTagLeaderSettings.LeaderOnLeft;
                    TagAnchor tagAnchor = DragTagLeaderSettings.TagAnchorMode;
                    double angleDegrees = DragTagLeaderSettings.AngleDegrees;
                    bool checkTagPosition = DragTagLeaderSettings.CheckTagPosition;
                    // Khoảng cách X cần cho cả chế độ fixed-X lẫn Auto.
                    double fixedXInternal = (fixedXMode || angleAuto)
                        ? UnitUtils.ConvertToInternalUnits(DragTagLeaderSettings.FixedXDistance, lengthUnit)
                        : 0.0;
                    // Chế độ fixed-X: pick leader end (tag tự đặt) thay vì pick tag?
                    bool pickLeaderEnd = fixedXMode && DragTagLeaderSettings.FixedXPickLeaderEnd;
                    bool tagZByPick = DragTagLeaderSettings.TagZByPick;
                    double fixedTagZInternal = UnitUtils.ConvertToInternalUnits(
                        DragTagLeaderSettings.FixedTagZ, lengthUnit);

                    // Tag mẫu: đọc tag mẫu theo ID đã lưu (per-tag => đổi mẫu/Copy
                    // bằng nút Select áp dụng ngay cho tag kế tiếp).
                    XYZ templateHead = null;
                    double templateRight = 0.0, templateUp = 0.0;
                    if (DragTagLeaderSettings.UseTemplate && DragTagLeaderSettings.TemplateTagId > 0)
                    {
                        var tplTag = doc.GetElement(
                            DragTagLeaderSettings.MakeId(DragTagLeaderSettings.TemplateTagId)) as IndependentTag;
                        if (tplTag != null)
                        {
                            templateHead = tplTag.TagHeadPosition;
                            templateRight = templateHead.DotProduct(rightDir);
                            templateUp = templateHead.DotProduct(upDir);
                        }
                    }

                    // Copy X/Z của tag head theo tag mẫu (nếu đọc được mẫu).
                    bool useTemplate = templateHead != null && DragTagLeaderSettings.UseTemplate;
                    bool copyTplX = useTemplate && DragTagLeaderSettings.TemplateCopyX;
                    bool copyTplZ = useTemplate && DragTagLeaderSettings.TemplateCopyZ;
                    bool tagFullyTemplated = copyTplX && copyTplZ;   // khỏi pick vị trí tag

                    bool skipZ;
                    bool skipTag;
                    XYZ tagHeadPt = null;
                    XYZ exactLeaderEnd = null;   // pick-leader-end: đặt leader end đúng điểm pick
                    double targetUp = 0.0;
                    double targetRight = 0.0;

                    if (fixedXMode && !pickLeaderEnd)
                    {
                        // CHỈ pick điểm đặt tag; leader end tự tính X theo khoảng cách.
                        // Nếu tag mẫu copy CẢ X+Z thì khỏi pick (lấy đúng vị trí mẫu).
                        if (tagFullyTemplated)
                        {
                            tagHeadPt = templateHead;
                        }
                        else
                        {
                            try
                            {
                                tagHeadPt = uidoc.Selection.PickPoint(
                                    "Click vị trí đặt Tag – Esc để BỎ QUA tag này");
                            }
                            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { continue; }
                        }

                        skipZ = false;   // luôn set lại leader end (X theo khoảng cách)
                        skipTag = false; // luôn đặt vị trí tag theo điểm pick
                    }
                    else if (fixedXMode && pickLeaderEnd)
                    {
                        // Pick vị trí LEADER END; tag TỰ ĐẶT cách leader end = Kc.X.
                        XYZ ePt;
                        try
                        {
                            ePt = uidoc.Selection.PickPoint(
                                "Click vị trí Leader End – Esc để BỎ QUA tag này");
                        }
                        catch (Autodesk.Revit.Exceptions.OperationCanceledException) { continue; }

                        double eRight = ePt.DotProduct(rightDir);
                        double eUp = ePt.DotProduct(upDir);
                        double eDepth = ePt.DotProduct(viewDir);
                        // leaderOnLeft = leader end ở bên trái tag => tag bên phải leader end.
                        // tagX = vị trí mà MÉP/GIỮA tag (theo "Đặt tag theo điểm pick tại")
                        // sẽ nằm; cách elbow (ở 90° = eRight) đúng Khoảng cách X.
                        double tagX = eRight + (leaderOnLeft ? fixedXInternal : -fixedXInternal);

                        if (tagZByPick)
                        {
                            // Pick thêm 1 điểm để lấy cao độ (Z) cho tag.
                            XYZ zPt;
                            try
                            {
                                zPt = uidoc.Selection.PickPoint(
                                    "Click cao độ (Z) cho Tag – Esc để BỎ QUA tag này");
                            }
                            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { continue; }

                            double tagUp = zPt.DotProduct(upDir);
                            tagHeadPt = rightDir * tagX + upDir * tagUp + viewDir * eDepth;
                        }
                        else
                        {
                            // Z cố định = cao độ Z tuyệt đối (model). Dịch theo upDir để
                            // toạ độ Z thật = fixedTagZInternal (đúng khi upDir có thành
                            // phần đứng — mặt cắt/đứng). Nếu upDir nằm ngang (plan) thì
                            // giữ Z của leader end.
                            XYZ basePt = rightDir * tagX + upDir * eUp + viewDir * eDepth;
                            double upZ = upDir.Z;
                            tagHeadPt = (Math.Abs(upZ) > 1e-9)
                                ? basePt + upDir * ((fixedTagZInternal - basePt.Z) / upZ)
                                : basePt;
                        }

                        // Đặt leader end ĐÚNG điểm đã pick (ChangeBoth), dùng đường
                        // manual + góc cho elbow (không tính leader end từ tag nữa).
                        targetRight = eRight;
                        targetUp = eUp;
                        exactLeaderEnd = ePt;   // leader end = ĐÚNG điểm pick
                        leaderMode = LeaderEndMode.ChangeBoth;
                        // GIỮ NGUYÊN lựa chọn neo: "Đặt tag theo điểm pick tại" quyết
                        // định mép trái / mép phải / giữa của tag nằm cách elbow đúng
                        // Khoảng cách X.
                        fixedXMode = false;
                        skipZ = false;
                        skipTag = false;
                    }
                    else
                    {
                        // Leader end: "Giữ nguyên" => không pick, không đổi (skipZ).
                        // Ngược lại pick điểm; Esc => skipZ: GIỮ NGUYÊN leader end cũ.
                        skipZ = false;
                        XYZ zPickPt = null;
                        if (leaderEndKeep)
                        {
                            skipZ = true;
                        }
                        else
                        {
                            try
                            {
                                zPickPt = uidoc.Selection.PickPoint(
                                    "Click vị trí leader end – Esc để GIỮ NGUYÊN leader end cũ");
                            }
                            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { skipZ = true; }
                        }

                        // Pick điểm đặt Tag. Esc => skipTag: GIỮ NGUYÊN vị trí tag cũ.
                        // Nếu tag mẫu copy CẢ X+Z thì khỏi pick (lấy đúng vị trí mẫu).
                        skipTag = false;
                        if (tagFullyTemplated)
                        {
                            tagHeadPt = templateHead;
                        }
                        else
                        {
                            try
                            {
                                tagHeadPt = uidoc.Selection.PickPoint(
                                    "Click vị trí muốn đặt Tag (đầu text) – Esc để GIỮ NGUYÊN vị trí tag cũ");
                            }
                            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { skipTag = true; }
                        }

                        // Cả hai bước đều bỏ qua => không có gì thay đổi cho tag này.
                        if (skipZ && skipTag) continue;

                        targetUp = skipZ ? 0.0 : zPickPt.DotProduct(upDir);
                        targetRight = skipZ ? 0.0 : zPickPt.DotProduct(rightDir);
                    }

                    // Tag mẫu: ghi đè X và/hoặc Z của vị trí tag theo tag mẫu (trục
                    // được copy thì lấy từ mẫu, trục còn lại giữ theo pick/tính toán).
                    if (useTemplate && tagHeadPt != null && !skipTag && (copyTplX || copyTplZ))
                    {
                        double txr = copyTplX ? templateRight : tagHeadPt.DotProduct(rightDir);
                        double tzu = copyTplZ ? templateUp : tagHeadPt.DotProduct(upDir);
                        double tdp = tagHeadPt.DotProduct(viewDir);
                        tagHeadPt = rightDir * txr + upDir * tzu + viewDir * tdp;
                    }

                    // Áp dụng cho tag hiện tại. Nếu lỗi nặng => dừng vòng lặp.
                    if (!ApplyToTag(doc, view, tag, taggedRefs, leaderMode,
                                    skipZ, skipTag, targetUp, targetRight, tagHeadPt, exactLeaderEnd,
                                    fixedXMode, fixedXInternal, leaderOnLeft, tagAnchor,
                                    angleDegrees, angleAuto, checkTagPosition, rightDir, upDir, viewDir))
                    {
                        break;
                    }
                }
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { }
            catch (Exception ex)
            {
                TaskDialog.Show("Exception", ex.ToString());
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// Set leader end + vị trí tag + elbow 90° cho TỪNG reference của 1 tag,
        /// trong cùng 1 transaction. Trả về false nếu gặp lỗi nặng (đã rollback)
        /// để vòng lặp dừng lại.
        /// </summary>
        private bool ApplyToTag(Document doc, View view, IndependentTag tag,
            List<Reference> taggedRefs, LeaderEndMode leaderMode,
            bool skipZ, bool skipTag, double targetUp, double targetRight, XYZ tagHeadPt,
            XYZ exactLeaderEnd,
            bool fixedXMode, double fixedXInternal, bool leaderOnLeft, TagAnchor tagAnchor,
            double angleDegrees, bool angleAuto, bool checkTagPosition, XYZ rightDir, XYZ upDir, XYZ viewDir)
        {
            using (var tx = new Transaction(doc, "Kéo Leader + Vị trí Tag"))
            {
                tx.Start();

                if (!tag.HasLeader)
                    tag.HasLeader = true;

                // Ở chế độ fixedX, X của leader end tính theo vị trí tag vừa pick.
                double tagHeadRight = (tagHeadPt != null) ? tagHeadPt.DotProduct(rightDir) : 0.0;

                // Lưu leader end ĐÃ ĐẶT cho từng reference để ĐẶT-LẠI sau bước canh
                // neo (Trái/Phải) + tắt/bật leader đo khung text — vì các thao tác đó
                // có thể KÉO LỆCH leader end khỏi vị trí mong muốn.
                var appliedEnds = new Dictionary<Reference, XYZ>();

                // ===== BƯỚC LEADER END: chỉ chạy khi KHÔNG bỏ qua =====
                if (!skipZ)
                {
                    // Ép Free TRƯỚC rồi Regenerate(). Phải làm điều này TRƯỚC khi
                    // đọc leader end gốc, vì GetLeaderEnd() chỉ hợp lệ khi tag đang
                    // ở chế độ Free — nếu tag đang Attached thì GetLeaderEnd() ném
                    // InvalidOperationException. (Đây chính là lý do một số tag
                    // Attached bị sai ở LẦN CHẠY ĐẦU: leader end gốc đọc không
                    // được -> bị bỏ qua, không set; chạy lại lần 2 thì tag đã Free
                    // nên đúng.) Đồng thời Regenerate() ngay để Revit CHỐT việc
                    // chuyển Free trước khi SetLeaderEnd (tránh bị áp lại logic
                    // Attached cũ -> leader không lên đúng 90°).
                    try
                    {
                        if (tag.LeaderEndCondition != LeaderEndCondition.Free)
                        {
                            tag.LeaderEndCondition = LeaderEndCondition.Free;
                            doc.Regenerate();
                        }
                    }
                    catch (Exception exCond)
                    {
                        tx.RollBack();
                        TaskDialog.Show("Exception (LeaderEndCondition)", exCond.ToString());
                        return false;
                    }

                    // Lưu lại leader end GỐC của từng reference (giờ tag đã Free nên
                    // GetLeaderEnd không ném lỗi). Khi chuyển từ Attached sang Free,
                    // Revit giữ leader end ở đúng vị trí cũ nên giá trị này vẫn phản
                    // ánh đúng X/Z/chiều sâu ban đầu.
                    var originalLeaderEnds = new Dictionary<Reference, XYZ>();
                    foreach (var rf in taggedRefs)
                    {
                        XYZ orig;
                        try { orig = tag.GetLeaderEnd(rf); }
                        catch { continue; }
                        originalLeaderEnds[rf] = orig;
                    }

                    // Với mỗi reference: set lại leader end.
                    //   - fixedXMode    : X = X(tag) ± khoảng cách (trái/phải), giữ Z gốc.
                    //   - ChangeZ       : giữ X gốc, chỉ đổi Z theo điểm pick.
                    //   - ChangeX       : giữ Z gốc, chỉ đổi X theo điểm pick.
                    //   - ChangeBoth    : đổi cả X lẫn Z theo điểm pick.
                    // Chiều sâu (viewDir) luôn giữ nguyên theo gốc của từng ref.
                    foreach (var rf in taggedRefs)
                    {
                        XYZ newEnd;
                        if (exactLeaderEnd != null)
                        {
                            // Pick-leader-end: đặt leader end ĐÚNG điểm đã pick (cả
                            // chiều sâu), không phụ thuộc leader end gốc (và không bị
                            // bỏ qua nếu GetLeaderEnd gốc lỗi).
                            newEnd = exactLeaderEnd;
                        }
                        else
                        {
                            if (!originalLeaderEnds.TryGetValue(rf, out XYZ origEnd))
                                continue;

                            double origRight = origEnd.DotProduct(rightDir);
                            double origUp = origEnd.DotProduct(upDir);
                            double origDepth = origEnd.DotProduct(viewDir);

                            double newRight, newUp;
                            if (fixedXMode)
                            {
                                newRight = tagHeadRight + (leaderOnLeft ? -fixedXInternal : fixedXInternal);
                                newUp = origUp;            // giữ nguyên Z gốc
                            }
                            else if (leaderMode == LeaderEndMode.ChangeX)
                            {
                                newRight = targetRight;    // đổi X theo pick
                                newUp = origUp;            // giữ nguyên Z gốc
                            }
                            else if (leaderMode == LeaderEndMode.ChangeBoth)
                            {
                                newRight = targetRight;
                                newUp = targetUp;
                            }
                            else // ChangeZ
                            {
                                newRight = origRight;      // giữ nguyên X gốc
                                newUp = targetUp;          // đổi Z theo pick
                            }

                            newEnd = rightDir * newRight
                                   + upDir * newUp
                                   + viewDir * origDepth;
                        }

                        try
                        {
                            tag.SetLeaderEnd(rf, newEnd);
                            appliedEnds[rf] = newEnd;
                        }
                        catch (Exception exSet)
                        {
                            tx.RollBack();
                            TaskDialog.Show("Exception (SetLeaderEnd)", exSet.ToString());
                            return false;
                        }
                    }
                }

                // ===== BƯỚC VỊ TRÍ TAG: chỉ chạy khi KHÔNG bỏ qua =====
                if (!skipTag)
                {
                    try
                    {
                        tag.TagHeadPosition = tagHeadPt;
                    }
                    catch (Exception exHead)
                    {
                        tx.RollBack();
                        TaskDialog.Show("Exception (TagHeadPosition)", exHead.ToString());
                        return false;
                    }
                }

                doc.Regenerate();

                // ===== BƯỚC ELBOW 90° =====
                // Chỉ chỉnh elbow khi leader đang ở chế độ Free.
                if (tag.LeaderEndCondition == LeaderEndCondition.Free)
                {
                    // Lấy bounding box CHỈ riêng khung text (tạm tắt leader để box
                    // không bị kéo dài tới tận leader end).
                    double textCenterUp;
                    bool hadLeaderBefore = tag.HasLeader;
                    try
                    {
                        tag.HasLeader = false;
                        doc.Regenerate();

                        BoundingBoxXYZ textOnlyBb = tag.get_BoundingBox(view);
                        if (textOnlyBb != null)
                        {
                            double upMin = textOnlyBb.Min.DotProduct(upDir);
                            double upMax = textOnlyBb.Max.DotProduct(upDir);
                            textCenterUp = (upMin + upMax) * 0.5;
                        }
                        else
                        {
                            textCenterUp = tag.TagHeadPosition.DotProduct(upDir);
                        }

                        // Neo điểm đặt tag theo Trái/Phải thay vì giữa: dịch tag
                        // ngang (theo rightDir) sao cho mép trái (hoặc phải) của
                        // khung text trùng đúng điểm pick. Đo trên textOnlyBb (đang
                        // tắt leader nên không bị leader làm phình khung).
                        if (!skipTag && tagAnchor != TagAnchor.Center && textOnlyBb != null)
                        {
                            double boxMinRight = textOnlyBb.Min.DotProduct(rightDir);
                            double boxMaxRight = textOnlyBb.Max.DotProduct(rightDir);
                            double pickRight = tagHeadPt.DotProduct(rightDir);
                            double edgeNow = (tagAnchor == TagAnchor.Left) ? boxMinRight : boxMaxRight;
                            double delta = pickRight - edgeNow;
                            if (Math.Abs(delta) > 1e-9)
                            {
                                tag.TagHeadPosition = tag.TagHeadPosition + rightDir * delta;
                                doc.Regenerate();
                            }
                        }
                    }
                    finally
                    {
                        tag.HasLeader = hadLeaderBefore;
                        if (!tag.HasLeader) tag.HasLeader = true;
                        doc.Regenerate();
                    }

                    // Việc tắt/bật leader (đo khung text) + dịch tag khi canh neo
                    // (Trái/Phải) có thể làm leader end lệch khỏi vị trí mong muốn.
                    // ĐẶT-LẠI leader end về đúng giá trị đã đặt SAU khi canh neo xong.
                    // (Riêng fixedX sẽ tính lại leader end ngay dưới nên bỏ qua ở đây.)
                    if (!skipZ && !fixedXMode && appliedEnds.Count > 0)
                    {
                        foreach (var kv in appliedEnds)
                        {
                            try { tag.SetLeaderEnd(kv.Key, kv.Value); }
                            catch (Exception exSet)
                            {
                                tx.RollBack();
                                TaskDialog.Show("Exception (SetLeaderEnd)", exSet.ToString());
                                return false;
                            }
                        }
                        doc.Regenerate();
                    }

                    // Set elbow cho TỪNG reference: đoạn Elbow→TagHead luôn đi NGANG
                    // (up = tâm khung text). Đoạn LeaderEnd→Elbow tạo GÓC
                    // "angleDegrees" với phương ngang (90° = thẳng đứng).
                    //   run = |chênh cao| / tan(góc). tan(90°) rất lớn => run ~ 0.
                    double angleRad = angleDegrees * Math.PI / 180.0;
                    double tanAngle = Math.Tan(angleRad);
                    double curTagHeadRight = tag.TagHeadPosition.DotProduct(rightDir);
                    double sideSign = leaderOnLeft ? -1.0 : 1.0;
                    // Điểm "tick" = vị trí pick đặt tag (chính là mép Trái/Phải/Giữa
                    // theo lựa chọn neo). MỌI "Khoảng cách X" (cả fixed-X lẫn Auto)
                    // đều đo từ elbow tới điểm này.
                    double anchorRight = (tagHeadPt != null)
                        ? tagHeadPt.DotProduct(rightDir)
                        : curTagHeadRight;

                    // Chế độ khoảng cách X cố định: khoảng cách đo TỪ ELBOW tới tag.
                    // => elbow nằm cách tag đúng khoảng cách nhập; leader end lùi
                    // thêm 'run' theo góc (để đoạn nghiêng đạt đúng góc). Phải tính
                    // sau khi đã biết textCenterUp nên set lại leader end ở đây.
                    if (fixedXMode && !skipZ)
                    {
                        foreach (var rf in taggedRefs)
                        {
                            XYZ actualEnd;
                            try { actualEnd = tag.GetLeaderEnd(rf); }
                            catch { continue; }

                            double endUp = actualEnd.DotProduct(upDir);
                            double endDepth = actualEnd.DotProduct(viewDir);

                            double elbowRight = anchorRight + sideSign * fixedXInternal;
                            double rise = Math.Abs(textCenterUp - endUp);
                            double run = Math.Abs(tanAngle) > 1e-12 ? rise / tanAngle : 0.0;
                            double endRightFinal = elbowRight + sideSign * run;

                            XYZ newEnd = rightDir * endRightFinal
                                       + upDir * endUp
                                       + viewDir * endDepth;
                            try
                            {
                                tag.SetLeaderEnd(rf, newEnd);
                            }
                            catch (Exception exSet)
                            {
                                tx.RollBack();
                                TaskDialog.Show("Exception (SetLeaderEnd)", exSet.ToString());
                                return false;
                            }
                        }
                        doc.Regenerate();
                    }

                    foreach (var rf in taggedRefs)
                    {
                        XYZ actualEnd;
                        try { actualEnd = tag.GetLeaderEnd(rf); }
                        catch { continue; }

                        double endRight = actualEnd.DotProduct(rightDir);
                        double endUp = actualEnd.DotProduct(upDir);
                        double endDepth = actualEnd.DotProduct(viewDir);

                        double rise = Math.Abs(textCenterUp - endUp);
                        double run = Math.Abs(tanAngle) > 1e-12 ? rise / tanAngle : 0.0;

                        double elbowRight;
                        if (angleAuto)
                        {
                            // Auto: elbow cách ĐIỂM TICK (vị trí pick đặt tag) đúng
                            // Khoảng cách X, về phía leader end (đã pick); đoạn nghiêng
                            // nối leader end → elbow tạo góc tự động. Nếu leader nằm
                            // ngay trên điểm tick thì dùng hướng Trái/Phải làm fallback.
                            double dirToLeader = Math.Sign(endRight - anchorRight);
                            if (dirToLeader == 0) dirToLeader = leaderOnLeft ? -1.0 : 1.0;
                            elbowRight = anchorRight + dirToLeader * fixedXInternal;
                        }
                        else if (fixedXMode)
                        {
                            // Elbow cách ĐIỂM TICK (vị trí pick đặt tag) đúng khoảng cách.
                            elbowRight = anchorRight + sideSign * fixedXInternal;
                        }
                        else
                        {
                            // Hướng từ leader end về phía tag. Nếu leader nằm ngay
                            // dưới tag (dirToTag = 0) thì giữ thẳng đứng.
                            double dirToTag = Math.Sign(curTagHeadRight - endRight);
                            elbowRight = endRight + dirToTag * run;
                        }

                        XYZ elbow = rightDir * elbowRight
                                  + upDir * textCenterUp
                                  + viewDir * endDepth;

                        try
                        {
                            tag.SetLeaderElbow(rf, elbow);
                        }
                        catch (Exception exElbow)
                        {
                            tx.RollBack();
                            TaskDialog.Show("Exception (SetLeaderElbow)", exElbow.ToString());
                            return false;
                        }
                    }

                    // Cảnh báo nếu leader end nằm NGOÀI đối tượng được tag
                    // (chỉ kiểm tra ở chế độ Free — Attached luôn dính object).
                    if (checkTagPosition && LeaderEndOutsideObject(doc, view, tag, taggedRefs, rightDir, upDir))
                    {
                        TaskDialog.Show("Cảnh báo", "Leader end đang nằm NGOÀI đối tượng được tag.");
                    }
                }

                tx.Commit();
            }

            return true;
        }

        /// <summary>
        /// Trả về true nếu CÓ ÍT NHẤT một leader end (chế độ Free) nằm ngoài
        /// hình chiếu của đối tượng được tag lên MẶT PHẲNG VIEW.
        /// CHỈ so theo phương ngang (rightDir) và dọc (upDir) của view; KHÔNG so
        /// theo chiều sâu (viewDir) — vì leader end nằm ở mặt phẳng view, toạ độ
        /// chiều sâu của nó thường khác dải chiều sâu của đối tượng (gây báo nhầm).
        /// </summary>
        private static bool LeaderEndOutsideObject(Document doc, View view,
            IndependentTag tag, List<Reference> taggedRefs, XYZ rightDir, XYZ upDir)
        {
            const double tol = 1e-6;   // dung sai nhỏ để mép tính là "trong"

            foreach (var rf in taggedRefs)
            {
                XYZ le;
                try { le = tag.GetLeaderEnd(rf); }
                catch { continue; }

                Element elem = doc.GetElement(rf.ElementId);
                if (elem == null) continue;

                BoundingBoxXYZ bb = elem.get_BoundingBox(view) ?? elem.get_BoundingBox(null);
                if (bb == null) continue;

                // Chiếu 8 góc bbox lên 2 trục của view để lấy dải [min,max].
                double minRight = double.MaxValue, maxRight = double.MinValue;
                double minUp = double.MaxValue, maxUp = double.MinValue;
                foreach (XYZ corner in GetBoxCorners(bb))
                {
                    double r = corner.DotProduct(rightDir);
                    double u = corner.DotProduct(upDir);
                    if (r < minRight) minRight = r;
                    if (r > maxRight) maxRight = r;
                    if (u < minUp) minUp = u;
                    if (u > maxUp) maxUp = u;
                }

                double leRight = le.DotProduct(rightDir);
                double leUp = le.DotProduct(upDir);

                bool inside = leRight >= minRight - tol && leRight <= maxRight + tol
                           && leUp >= minUp - tol && leUp <= maxUp + tol;
                if (!inside)
                    return true;
            }
            return false;
        }

        /// <summary>Trả về 8 góc của bounding box (đã áp Transform nếu có).</summary>
        private static IEnumerable<XYZ> GetBoxCorners(BoundingBoxXYZ bb)
        {
            XYZ mn = bb.Min, mx = bb.Max;
            Transform t = bb.Transform;
            for (int i = 0; i < 8; i++)
            {
                XYZ p = new XYZ(
                    (i & 1) == 0 ? mn.X : mx.X,
                    (i & 2) == 0 ? mn.Y : mx.Y,
                    (i & 4) == 0 ? mn.Z : mx.Z);
                yield return (t != null) ? t.OfPoint(p) : p;
            }
        }
    }

    /// <summary>
    /// Handler chọn TAG MẪU (qua ExternalEvent từ nút Select trong cửa sổ): pick 1
    /// tag, lưu ElementId vào settings, rồi cập nhật nhãn ID trên cửa sổ.
    /// </summary>
    public class DragTagLeaderPickTemplateHandler : IExternalEventHandler
    {
        public DragTagLeaderSettingsWindow Window;

        public string GetName() => "Drag Tag Leader Pick Template";

        public void Execute(UIApplication app)
        {
            UIDocument uidoc = app?.ActiveUIDocument;
            if (uidoc == null) return;
            try
            {
                Reference r = uidoc.Selection.PickObject(ObjectType.Element,
                    new IndependentTagSelectionFilter(), "Pick TAG MẪU (chuẩn)");
                var tag = uidoc.Document.GetElement(r.ElementId) as IndependentTag;
                if (tag != null)
                {
                    DragTagLeaderSettings.TemplateTagId = DragTagLeaderSettings.GetIdValue(r.ElementId);
                    DragTagLeaderSettings.Save();
                    Window?.RefreshTemplateLabel();
                }
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { }
            catch (Exception ex) { TaskDialog.Show("Exception", ex.ToString()); }
        }
    }

    /// <summary>
    /// Handler chỉnh ĐỒNG LOẠT nhiều tag (tab "Chỉnh nhiều tag"). Chức năng 1:
    /// căn vị trí ngang (X) của nhiều tag về một điểm pick chung; tuỳ chọn giữ
    /// nguyên cao độ (Z) và giữ nguyên góc của từng tag.
    /// </summary>
    public class MultiTagMoveHandler : IExternalEventHandler
    {
        public static bool IsBusy;

        public string GetName() => "Multi Tag Move Handler";

        public void Execute(UIApplication app)
        {
            UIDocument uidoc = app?.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("Chỉnh nhiều tag", "Không có document đang mở.");
                return;
            }
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            IsBusy = true;
            try
            {
                XYZ rightDir = view.RightDirection.Normalize();
                XYZ upDir = view.UpDirection.Normalize();
                XYZ viewDir = view.ViewDirection.Normalize();

                bool axisZ = DragTagLeaderSettings.MultiAxisZ;       // true = phương Z (cao độ)
                bool shiftMode = DragTagLeaderSettings.MultiShiftMode;
                bool pinAngle = DragTagLeaderSettings.MultiPinAngle;
                bool pinPerp = DragTagLeaderSettings.MultiPinZ;      // giữ nguyên trục VUÔNG GÓC
                double angleDeg = DragTagLeaderSettings.MultiAngle;
                string axisName = axisZ ? "Z (cao độ)" : "X (ngang)";

                // 1) Chọn tag (add/trừ: click thêm, click lại để bỏ; nạp sẵn tag đang chọn).
                var preSel = new List<Reference>();
                foreach (ElementId id in uidoc.Selection.GetElementIds())
                    if (doc.GetElement(id) is IndependentTag pt0)
                    { try { preSel.Add(new Reference(pt0)); } catch { } }

                IList<Reference> refs;
                try
                {
                    refs = uidoc.Selection.PickObjects(ObjectType.Element,
                        new IndependentTagSelectionFilter(),
                        "Thêm/bớt tag: click để thêm, click lại để bỏ – Finish khi xong, Esc để huỷ",
                        preSel);
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return; }

                if (refs == null || refs.Count == 0)
                {
                    TaskDialog.Show("Chỉnh nhiều tag", "Không có tag nào được chọn.");
                    return;
                }

                // 2) Lấy đích theo phương đang chọn:
                //   - Căn về 1 toạ độ chung: pick 1 điểm.
                //   - Dịch 1 đoạn: pick 2 điểm (gốc -> đích).
                double pickRight = 0, pickUp = 0, deltaRight = 0, deltaUp = 0;
                if (!shiftMode)
                {
                    XYZ pt;
                    try
                    {
                        pt = uidoc.Selection.PickPoint(
                            "Click vị trí " + axisName + " muốn căn các tag tới – Esc để huỷ");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return; }
                    pickRight = pt.DotProduct(rightDir);
                    pickUp = pt.DotProduct(upDir);
                }
                else
                {
                    XYZ p1, p2;
                    try
                    {
                        p1 = uidoc.Selection.PickPoint(
                            "Dịch " + axisName + ": click ĐIỂM GỐC – Esc để huỷ");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return; }
                    try
                    {
                        p2 = uidoc.Selection.PickPoint(
                            "Dịch " + axisName + ": click ĐIỂM ĐÍCH – Esc để huỷ");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return; }
                    deltaRight = p2.DotProduct(rightDir) - p1.DotProduct(rightDir);
                    deltaUp = p2.DotProduct(upDir) - p1.DotProduct(upDir);
                }

                using (var tx = new Transaction(doc, "Căn/dịch vị trí nhiều tag"))
                {
                    tx.Start();

                    var tags = new List<IndependentTag>();
                    foreach (Reference r in refs)
                        if (doc.GetElement(r.ElementId) is IndependentTag t1) tags.Add(t1);

                    foreach (IndependentTag tag in tags)
                    {
                        double headRight = tag.TagHeadPosition.DotProduct(rightDir);
                        double headUp = tag.TagHeadPosition.DotProduct(upDir);

                        // Toạ độ đích cuối cùng (tr=ngang, tu=cao độ) cho tag head.
                        double tr, tu;
                        if (shiftMode)
                        {
                            // Dịch theo đúng 1 phương; phương kia giữ nguyên.
                            tr = axisZ ? headRight : headRight + deltaRight;
                            tu = axisZ ? headUp + deltaUp : headUp;
                        }
                        else if (axisZ)
                        {
                            // Căn cao độ Z về toạ độ chung; ngang X: giữ nguyên hoặc theo pick.
                            tu = pickUp;
                            tr = pinPerp ? headRight : pickRight;
                        }
                        else
                        {
                            // Căn ngang X về toạ độ chung; cao độ Z: giữ nguyên hoặc theo pick.
                            tr = pickRight;
                            tu = pinPerp ? headUp : pickUp;
                        }

                        // pinZ=false: dùng đúng tr/tu đã tính (đã xử lý giữ trục ở trên).
                        try { MoveTagToRight(doc, view, tag, tr, tu, pinAngle, false, angleDeg, rightDir, upDir, viewDir); }
                        catch { /* bỏ qua tag lỗi, tiếp tục các tag còn lại */ }
                    }
                    tx.Commit();
                }
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { }
            catch (Exception ex)
            {
                TaskDialog.Show("Exception", ex.ToString());
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// Dời 1 tag sao cho tag head nằm ở toạ độ ngang <paramref name="targetRight"/>.
        /// LEADER END LUÔN GIỮ NGUYÊN (neo theo đối tượng); chỉ thay đổi đoạn NGANG
        /// từ elbow tới tag (cùng cao độ tag thay đổi nếu không pin Z).
        ///   - pinZ   = true : giữ nguyên cao độ Z của tag (chỉ dời ngang).
        ///   - pinZ   = false: cao độ Z lấy theo điểm pick.
        ///   - pinAngle = true: giữ NGUYÊN góc của đoạn nghiêng leader end -> elbow
        ///     (đo theo hình dạng leader hiện tại của từng tag) => elbow giữ vị trí,
        ///     chỉ đoạn ngang elbow->tag dài/ngắn theo X mới.
        ///   - pinAngle = false: dùng góc nhập tay <paramref name="angleDegrees"/>
        ///     cho đoạn nghiêng leader end -> elbow (90° = thẳng đứng).
        /// </summary>
        internal static void MoveTagToRight(Document doc, View view, IndependentTag tag,
            double targetRight, double targetUp, bool pinAngle, bool pinZ, double angleDegrees,
            XYZ rightDir, XYZ upDir, XYZ viewDir)
        {
            XYZ head = tag.TagHeadPosition;
            double headRight = head.DotProduct(rightDir);
            double headUp = head.DotProduct(upDir);
            double headDepth = head.DotProduct(viewDir);

            double newHeadRight = targetRight;
            double newHeadUp = pinZ ? headUp : targetUp;

            double dRight = newHeadRight - headRight;
            double dUp = newHeadUp - headUp;
            if (Math.Abs(dRight) < 1e-12 && Math.Abs(dUp) < 1e-12) return;

            XYZ newHead = rightDir * newHeadRight + upDir * newHeadUp + viewDir * headDepth;

            var refs = tag.GetTaggedReferences()?.ToList();
            bool free = tag.LeaderEndCondition == LeaderEndCondition.Free;
            bool hasLeader = tag.HasLeader;

            // Đọc leader end + elbow GỐC TRƯỚC khi dời (để giữ leader end cố định &
            // đo góc hiện tại của leader). Với leader ATTACHED không đọc được
            // GetLeaderEnd => dùng điểm phần tử được tag làm "điểm cuối leader".
            var oldEnds = new Dictionary<Reference, XYZ>();
            var oldElbows = new Dictionary<Reference, XYZ>();
            if (hasLeader && refs != null)
            {
                foreach (Reference rf in refs)
                {
                    if (free)
                    {
                        try { oldEnds[rf] = tag.GetLeaderEnd(rf); } catch { }
                    }
                    else
                    {
                        // Attached: điểm cuối leader ≈ điểm của phần tử được tag.
                        oldEnds[rf] = GetElementPoint(doc, view, rf);
                    }
                    try { oldElbows[rf] = tag.GetLeaderElbow(rf); } catch { }
                }
            }

            // Dời tag head (leader end trong chế độ Free KHÔNG bị kéo theo).
            tag.TagHeadPosition = newHead;
            doc.Regenerate();

            if (!hasLeader || refs == null) return;

            // Cao độ tâm khung text (để đoạn elbow->tag nằm ngang).
            double textCenterUp = GetTextCenterUp(doc, view, tag, upDir);
            double headRightActual = tag.TagHeadPosition.DotProduct(rightDir);

            foreach (Reference rf in refs)
            {
                if (!oldEnds.TryGetValue(rf, out XYZ end)) continue;

                double endRight = end.DotProduct(rightDir);
                double endUp = end.DotProduct(upDir);
                double endDepth = end.DotProduct(viewDir);

                int dirToTag = Math.Sign(headRightActual - endRight);

                double elbowRight;
                if (pinAngle && oldElbows.TryGetValue(rf, out XYZ oldElbow))
                {
                    // Giữ NGUYÊN góc đoạn leader end -> elbow: đo góc cũ rồi tính lại
                    // run theo chênh cao tới tâm text. Leader end đứng yên nên elbow
                    // giữ nguyên khoảng cách ngang tới leader end; chỉ đoạn elbow->tag
                    // thay đổi theo X mới.
                    double oeRight = oldElbow.DotProduct(rightDir);
                    double oeUp = oldElbow.DotProduct(upDir);
                    double riseOld = Math.Abs(oeUp - endUp);
                    double runOld = Math.Abs(oeRight - endRight);
                    double angleRad = Math.Atan2(riseOld, runOld);   // 0..pi/2
                    double rise = Math.Abs(textCenterUp - endUp);
                    double tan = Math.Tan(angleRad);
                    double run = Math.Abs(tan) > 1e-9 ? rise / tan : 0.0;
                    int dir = dirToTag != 0 ? dirToTag : Math.Sign(oeRight - endRight);
                    if (dir == 0) dir = 1;
                    elbowRight = endRight + dir * run;
                }
                else
                {
                    // Không pin góc: dùng góc nhập tay cho đoạn leader end -> elbow.
                    double angleRad = angleDegrees * Math.PI / 180.0;
                    double rise = Math.Abs(textCenterUp - endUp);
                    double tan = Math.Tan(angleRad);
                    double run = Math.Abs(tan) > 1e-9 ? rise / tan : 0.0;
                    int dir = dirToTag;
                    if (dir == 0 && oldElbows.TryGetValue(rf, out XYZ oldElbow2))
                        dir = Math.Sign(oldElbow2.DotProduct(rightDir) - endRight);
                    if (dir == 0) dir = 1;
                    elbowRight = endRight + dir * run;
                }

                // Free: đặt lại leader end về ĐÚNG vị trí gốc (phòng việc đo text
                // center có tắt/bật leader làm lệch end). Attached: leader end do host
                // giữ, không set.
                if (free) { try { tag.SetLeaderEnd(rf, end); } catch { } }

                XYZ elbow = rightDir * elbowRight + upDir * textCenterUp + viewDir * endDepth;
                try { tag.SetLeaderElbow(rf, elbow); } catch { }
            }
            doc.Regenerate();
        }

        /// <summary>
        /// Cao độ (theo upDir) tâm khung TEXT của tag — tạm tắt leader để bbox không
        /// bị kéo dài tới leader end. Khôi phục lại HasLeader trước khi trả về.
        /// </summary>
        internal static double GetTextCenterUp(Document doc, View view, IndependentTag tag, XYZ upDir)
        {
            bool had = tag.HasLeader;
            try
            {
                tag.HasLeader = false;
                doc.Regenerate();
                BoundingBoxXYZ bb = tag.get_BoundingBox(view);
                if (bb != null)
                {
                    double mn = bb.Min.DotProduct(upDir);
                    double mx = bb.Max.DotProduct(upDir);
                    return (mn + mx) * 0.5;
                }
                return tag.TagHeadPosition.DotProduct(upDir);
            }
            finally
            {
                tag.HasLeader = had;
                if (!tag.HasLeader) tag.HasLeader = true;
                doc.Regenerate();
            }
        }

        /// <summary>Điểm đặt tag head ban đầu khi tạo tag mới: ưu tiên điểm vị trí
        /// của phần tử, nếu không có thì tâm bounding box trong view.</summary>
        internal static XYZ GetElementPoint(Document doc, View view, Reference r)
        {
            Element el = doc.GetElement(r.ElementId);
            if (el == null) return XYZ.Zero;
            if (el.Location is LocationPoint lp) return lp.Point;
            BoundingBoxXYZ bb = el.get_BoundingBox(view) ?? el.get_BoundingBox(null);
            if (bb != null) return (bb.Min + bb.Max) * 0.5;
            if (el.Location is LocationCurve lc && lc.Curve != null)
                return lc.Curve.Evaluate(0.5, true);
            return XYZ.Zero;
        }
    }

    /// <summary>Cho phép chọn phần tử có thể gắn tag (loại trừ chính các tag).</summary>
    public class TaggableElementSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem != null && !(elem is IndependentTag) && elem.Category != null;
        public bool AllowReference(Reference r, XYZ p) => true;
    }

    /// <summary>
    /// Handler tab "Tag đối tượng": chọn nhiều phần tử -> tạo tag mới (tag mặc định
    /// của category) -> đặt vị trí theo 1 trong 3 chế độ + góc + khoảng cách:
    ///   0) pick Z (pin X): Z theo điểm pick; X = leader end + khoảng cách.
    ///   1) pick X (pin Z): X theo điểm pick; Z = leader end + khoảng cách.
    ///   2) pick X &amp; Z : tag đặt đúng điểm pick (bỏ qua khoảng cách).
    /// Khi bật offset tuần tự: tag gần điểm pick nhất đặt tại điểm pick, các tag còn
    /// lại offset dần (Offset X, Offset Z) theo thứ tự gần điểm pick.
    /// </summary>
    public class TagObjectsHandler : IExternalEventHandler
    {
        public static bool IsBusy;

        public string GetName() => "Tag Objects Handler";

        public void Execute(UIApplication app)
        {
            UIDocument uidoc = app?.ActiveUIDocument;
            if (uidoc == null)
            {
                TaskDialog.Show("Tag đối tượng", "Không có document đang mở.");
                return;
            }
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            IsBusy = true;
            try
            {
                ForgeTypeId lengthUnit = doc.GetUnits()
                    .GetFormatOptions(SpecTypeId.Length).GetUnitTypeId();
                XYZ rightDir = view.RightDirection.Normalize();
                XYZ upDir = view.UpDirection.Normalize();
                XYZ viewDir = view.ViewDirection.Normalize();

                int placeMode = DragTagLeaderSettings.TagPlaceMode;   // 0/1/2
                double angleDeg = DragTagLeaderSettings.TagAngle;
                double distInt = UnitUtils.ConvertToInternalUnits(DragTagLeaderSettings.TagDistance, lengthUnit);
                bool multiObject = DragTagLeaderSettings.TagMultiObject;
                bool multiOffset = multiObject && DragTagLeaderSettings.TagMultiOffset;
                double offXInt = UnitUtils.ConvertToInternalUnits(DragTagLeaderSettings.TagOffsetX, lengthUnit);
                double offZInt = UnitUtils.ConvertToInternalUnits(DragTagLeaderSettings.TagOffsetZ, lengthUnit);

                // 1) Chọn đối tượng: nhiều (PickObjects) hoặc đúng 1 (PickObject).
                var picked = new List<Reference>();
                if (multiObject)
                {
                    IList<Reference> sel;
                    try
                    {
                        sel = uidoc.Selection.PickObjects(ObjectType.Element,
                            new TaggableElementSelectionFilter(),
                            "Chọn phần tử cần tag (chọn nhiều) – Finish khi xong, Esc để huỷ");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return; }
                    if (sel != null) picked.AddRange(sel);
                }
                else
                {
                    Reference one;
                    try
                    {
                        one = uidoc.Selection.PickObject(ObjectType.Element,
                            new TaggableElementSelectionFilter(),
                            "Chọn 1 phần tử cần tag – Esc để huỷ");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return; }
                    if (one != null) picked.Add(one);
                }
                if (picked.Count == 0) return;

                // 2) Pick điểm đặt tag.
                XYZ pt;
                try { pt = uidoc.Selection.PickPoint("Click điểm đặt tag – Esc để huỷ"); }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return; }
                double pickRight = pt.DotProduct(rightDir);
                double pickUp = pt.DotProduct(upDir);

                // 3) Nếu offset: pick HƯỚNG offset (điểm thứ 2) để biết chiều X/Z xếp tag.
                double stepRight = 0.0, stepUp = 0.0;
                if (multiOffset)
                {
                    XYZ pt2;
                    try
                    {
                        pt2 = uidoc.Selection.PickPoint(
                            "Click hướng offset (về phía muốn xếp các tag) – Esc để huỷ");
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return; }
                    double dRight = pt2.DotProduct(rightDir) - pickRight;
                    double dUp = pt2.DotProduct(upDir) - pickUp;
                    stepRight = (dRight >= 0 ? 1.0 : -1.0) * Math.Abs(offXInt);
                    stepUp = (dUp >= 0 ? 1.0 : -1.0) * Math.Abs(offZInt);
                }

                bool groupRebar = DragTagLeaderSettings.TagGroupRebar;

                // Gom nhóm các reference: rebar CÙNG SỐ HIỆU vào 1 nhóm (1 tag nhiều
                // leader); các đối tượng khác mỗi cái 1 nhóm.
                var groups = new List<List<Reference>>();
                if (groupRebar)
                {
                    var byNum = new Dictionary<string, List<Reference>>();
                    foreach (Reference r in picked)
                    {
                        string num = GetRebarNumber(doc.GetElement(r.ElementId));
                        if (num != null)
                        {
                            if (!byNum.TryGetValue(num, out var lst)) { lst = new List<Reference>(); byNum[num] = lst; }
                            lst.Add(r);
                        }
                        else groups.Add(new List<Reference> { r });
                    }
                    foreach (var kv in byNum) groups.Add(kv.Value);
                }
                else
                {
                    foreach (Reference r in picked) groups.Add(new List<Reference> { r });
                }

                using (var tx = new Transaction(doc, "Tag đối tượng"))
                {
                    tx.Start();

                    // Tạo tag cho từng NHÓM, GIỮ leader Attached. Nhóm nhiều ref =>
                    // 1 tag nhiều leader (AddReferences). Điểm đại diện = ref gần điểm
                    // pick nhất trong nhóm (để tính mode/offset & sắp xếp).
                    var items = new List<TagItem>();
                    foreach (List<Reference> grp in groups)
                    {
                        try
                        {
                            XYZ pnt0 = MultiTagMoveHandler.GetElementPoint(doc, view, grp[0]);
                            IndependentTag nt = IndependentTag.Create(doc, view.Id, grp[0], true,
                                TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, pnt0);
                            if (nt == null) continue;
                            if (grp.Count > 1)
                                try { nt.AddReferences(grp.GetRange(1, grp.Count - 1)); } catch { }
                            try { nt.LeaderEndCondition = LeaderEndCondition.Attached; } catch { }

                            // Điểm của từng ref + điểm đại diện (gần pick nhất).
                            var refPts = new List<XYZ>();
                            XYZ rep = pnt0;
                            double best = double.MaxValue;
                            foreach (Reference rf in grp)
                            {
                                XYZ p = MultiTagMoveHandler.GetElementPoint(doc, view, rf);
                                refPts.Add(p);
                                double dr = p.DotProduct(rightDir) - pickRight, du = p.DotProduct(upDir) - pickUp;
                                double d = dr * dr + du * du;
                                if (d < best) { best = d; rep = p; }
                            }
                            items.Add(new TagItem
                            {
                                Tag = nt,
                                Refs = grp,
                                RefPts = refPts,
                                LeRight = rep.DotProduct(rightDir),
                                LeUp = rep.DotProduct(upDir),
                                LeDepth = rep.DotProduct(viewDir),
                                Dist = Math.Sqrt(best)
                            });
                        }
                        catch { /* nhóm không tag được => bỏ qua */ }
                    }
                    doc.Regenerate();

                    if (items.Count == 0)
                    {
                        tx.RollBack();
                        TaskDialog.Show("Tag đối tượng", "Không tạo được tag nào.");
                        return;
                    }

                    // Sắp xếp theo độ GẦN điểm pick (mặt phẳng view) để offset tuần tự.
                    items.Sort((a, b) => a.Dist.CompareTo(b.Dist));

                    double angleRad = angleDeg * Math.PI / 180.0;
                    double tanAngle = Math.Tan(angleRad);

                    // Vị trí theo CHẾ ĐỘ cho 1 đối tượng (leader end leR/leU + điểm pick).
                    void ModeHead(double leR, double leU, out double hR, out double hU)
                    {
                        if (placeMode == 0)      { hU = pickUp; hR = leR + distInt; }       // pick Z, pin X
                        else if (placeMode == 1) { hR = pickRight; hU = leU + distInt; }     // pick X, pin Z
                        else                     { hR = pickRight; hU = pickUp; }            // pick cả X & Z
                    }

                    // CHẾ ĐỘ đặt CHỈ áp cho tag GẦN ĐIỂM PICK NHẤT (k=0). Các tag sau
                    // chỉ là OFFSET tuần tự TỪ tag đó (không tính lại theo mode).
                    double head0Right = 0, head0Up = 0;
                    if (multiOffset && items.Count > 0)
                        ModeHead(items[0].LeRight, items[0].LeUp, out head0Right, out head0Up);

                    for (int k = 0; k < items.Count; k++)
                    {
                        TagItem it = items[k];

                        double headRight, headUp;
                        if (multiOffset)
                        {
                            // Tag gần nhất (k=0) đặt theo mode; các tag sau lệch dần.
                            headRight = head0Right + k * stepRight;
                            headUp = head0Up + k * stepUp;
                        }
                        else
                        {
                            // Không offset: mỗi tag đặt theo mode của riêng nó.
                            ModeHead(it.LeRight, it.LeUp, out headRight, out headUp);
                        }

                        try
                        {
                            // Leader Attached: đặt vị trí tag head, Revit tự nối leader.
                            XYZ cur = it.Tag.TagHeadPosition;
                            double depth = cur.DotProduct(viewDir);
                            it.Tag.TagHeadPosition = rightDir * headRight + upDir * headUp + viewDir * depth;
                        }
                        catch { continue; }

                        // GÓC: tính GIỐNG tab "Chỉnh tag" — elbow ở cao độ TÂM KHUNG
                        // TEXT; đoạn nghiêng leader end -> elbow tạo đúng góc nhập.
                        // Mỗi leader nối tới ĐÚNG đối tượng của nó (tag nhiều leader).
                        try
                        {
                            double textCenterUp = MultiTagMoveHandler.GetTextCenterUp(doc, view, it.Tag, upDir);
                            for (int i = 0; i < it.Refs.Count; i++)
                            {
                                XYZ rp = it.RefPts[i];
                                double rpRight = rp.DotProduct(rightDir);
                                double rpUp = rp.DotProduct(upDir);
                                double rpDepth = rp.DotProduct(viewDir);
                                double rise = Math.Abs(textCenterUp - rpUp);
                                double run = Math.Abs(tanAngle) > 1e-9 ? rise / tanAngle : 0.0;
                                int dir = Math.Sign(headRight - rpRight);
                                if (dir == 0) dir = 1;
                                double elbowRight = rpRight + dir * run;
                                XYZ elbow = rightDir * elbowRight + upDir * textCenterUp + viewDir * rpDepth;
                                try { it.Tag.SetLeaderElbow(it.Refs[i], elbow); } catch { }
                            }
                        }
                        catch { }
                    }
                    doc.Regenerate();

                    tx.Commit();
                }
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { }
            catch (Exception ex)
            {
                TaskDialog.Show("Exception", ex.ToString());
            }
            finally
            {
                IsBusy = false;
            }
        }

        private class TagItem
        {
            public IndependentTag Tag;
            public List<Reference> Refs;
            public List<XYZ> RefPts;
            public double LeRight;
            public double LeUp;
            public double LeDepth;
            public double Dist;
        }

        /// <summary>Số hiệu rebar để gom nhóm; null nếu không phải rebar hoặc không có số.</summary>
        private static string GetRebarNumber(Element el)
        {
            if (!(el is Autodesk.Revit.DB.Structure.Rebar)) return null;
            Parameter p = el.get_Parameter(BuiltInParameter.REBAR_NUMBER);
            if (p != null && p.HasValue)
            {
                if (p.StorageType == StorageType.String)
                {
                    string s = p.AsString();
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
                else if (p.StorageType == StorageType.Integer)
                {
                    return "#" + p.AsInteger().ToString(CultureInfo.InvariantCulture);
                }
                string vs = p.AsValueString();
                if (!string.IsNullOrWhiteSpace(vs)) return vs;
            }
            return null;
        }
    }

    /// <summary>Điểm neo của tag (theo điểm pick) khi đặt vị trí tag.</summary>
    public enum TagAnchor { Center, Left, Right }

    /// <summary>Cách đổi leader end ở chế độ manual.</summary>
    public enum LeaderEndMode { ChangeZ, ChangeX, ChangeBoth }

    /// <summary>
    /// Lưu/đọc lựa chọn của cửa sổ settings ra file text trong %APPDATA% để
    /// nhớ giữa các lần chạy (kể cả sau khi đóng Revit). Định dạng key=value đơn
    /// giản nên chạy được trên cả net48 lẫn net8 (không cần thư viện ngoài).
    /// </summary>
    internal static class DragTagLeaderSettings
    {
        public static bool ManualMode = true;            // nút lớn ON = manual; OFF = khoảng cách X cố định
        public static LeaderEndMode LeaderMode = LeaderEndMode.ChangeZ;
        public static bool LeaderEndKeep;                // manual: giữ nguyên leader end (chỉ di chuyển tag)
        public static double FixedXDistance;
        public static bool LeaderOnLeft;                 // false = bên phải (mặc định)
        // Chế độ "Khoảng cách X cố định": pick gì?
        public static bool FixedXPickLeaderEnd;          // false = pick tag (mặc định); true = pick leader end
        public static bool TagZByPick = true;            // true = pick Z cho tag; false = Z cố định
        public static double FixedTagZ;                  // cao độ Z tuyệt đối (model, đơn vị project) khi Z cố định
        public static TagAnchor TagAnchorMode = TagAnchor.Center;
        public static double AngleDegrees = 90.0;
        public static bool AngleAuto;                     // elbow cách tag = Khoảng cách X, góc tự nối
        public static bool CheckTagPosition;             // cảnh báo khi leader end ra ngoài object
        // Tag mẫu: chọn 1 tag chuẩn (lưu ID), copy X/Z (vị trí tag head) sang tag xử lý.
        public static bool UseTemplate;
        public static bool TemplateCopyX;
        public static bool TemplateCopyZ;
        public static long TemplateTagId = -1;           // ElementId của tag mẫu (-1 = chưa chọn)
        // Tab "Chỉnh nhiều tag": căn vị trí ngang (X) đồng loạt.
        public static bool MultiPinAngle = true;         // giữ nguyên góc leader hiện tại của từng tag
        public static bool MultiPinZ = true;             // giữ nguyên cao độ Z của tag
        public static double MultiAngle = 90.0;          // góc nghiêng nhập tay (dùng khi KHÔNG pin góc)
        public static bool MultiShiftMode;               // false = căn về 1 toạ độ chung; true = dịch cùng 1 đoạn
        public static bool MultiAxisZ;                   // false = phương X (ngang); true = phương Z (cao độ)
        // Tab "Tag đối tượng": tạo tag mới cho phần tử (tag mặc định của category).
        public static int TagPlaceMode;                  // 0 = pick Z (pin X); 1 = pick X (pin Z); 2 = pick cả X & Z
        public static double TagAngle = 90.0;            // góc nghiêng leader (độ)
        public static double TagDistance;                // khoảng cách từ leader end -> tag (theo trục được pin)
        public static bool TagMultiObject = true;        // bật = chọn nhiều đối tượng; tắt = chỉ 1 đối tượng
        public static bool TagMultiOffset;               // bật offset tuần tự khi tag nhiều đối tượng
        public static bool TagGroupRebar = true;         // rebar cùng số hiệu => gộp chung 1 tag (nhiều leader)
        public static double TagOffsetX;                 // offset ngang giữa các tag (đơn vị project)
        public static double TagOffsetZ;                 // offset đứng giữa các tag (đơn vị project)

        /// <summary>Lấy giá trị số của ElementId (đa phiên bản Revit).</summary>
        public static long GetIdValue(ElementId id)
        {
#if REVIT2022 || REVIT2023
            return id.IntegerValue;
#else
            return id.Value;
#endif
        }

        /// <summary>Tạo ElementId từ giá trị số (đa phiên bản Revit).</summary>
        public static ElementId MakeId(long v)
        {
#if REVIT2022 || REVIT2023
            return new ElementId((int)v);
#else
            return new ElementId(v);
#endif
        }

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ALADIN", "DragTagLeader.txt");

        public static void Load()
        {
            try
            {
                string path = FilePath;
                if (!File.Exists(path)) return;

                foreach (string line in File.ReadAllLines(path))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim();
                    string v = line.Substring(i + 1).Trim();

                    switch (k)
                    {
                        case "ManualMode": ManualMode = v == "1"; break;
                        case "LeaderEndKeep": LeaderEndKeep = v == "1"; break;
                        case "LeaderOnLeft": LeaderOnLeft = v == "1"; break;
                        case "AngleAuto": AngleAuto = v == "1"; break;
                        case "FixedXPickLeaderEnd": FixedXPickLeaderEnd = v == "1"; break;
                        case "TagZByPick": TagZByPick = v == "1"; break;
                        case "CheckTagPosition": CheckTagPosition = v == "1"; break;
                        case "UseTemplate": UseTemplate = v == "1"; break;
                        case "TemplateCopyX": TemplateCopyX = v == "1"; break;
                        case "TemplateCopyZ": TemplateCopyZ = v == "1"; break;
                        case "MultiPinAngle": MultiPinAngle = v == "1"; break;
                        case "MultiPinZ": MultiPinZ = v == "1"; break;
                        case "MultiShiftMode": MultiShiftMode = v == "1"; break;
                        case "MultiAxisZ": MultiAxisZ = v == "1"; break;
                        case "TagMultiObject": TagMultiObject = v == "1"; break;
                        case "TagMultiOffset": TagMultiOffset = v == "1"; break;
                        case "TagGroupRebar": TagGroupRebar = v == "1"; break;
                        case "TagPlaceMode":
                            if (int.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out int tpm))
                                TagPlaceMode = tpm;
                            break;
                        case "TagAngle":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double tang))
                                TagAngle = tang;
                            break;
                        case "TagDistance":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double tdis))
                                TagDistance = tdis;
                            break;
                        case "TagOffsetX":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double tox))
                                TagOffsetX = tox;
                            break;
                        case "TagOffsetZ":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double toz))
                                TagOffsetZ = toz;
                            break;
                        case "MultiAngle":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double ma))
                                MultiAngle = ma;
                            break;
                        case "TemplateTagId":
                            if (long.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out long tid))
                                TemplateTagId = tid;
                            break;
                        case "FixedTagZ":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double tz))
                                FixedTagZ = tz;
                            break;
                        case "LeaderMode":
                            if (Enum.TryParse(v, out LeaderEndMode lm))
                                LeaderMode = lm;
                            break;
                        case "FixedXDistance":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double d))
                                FixedXDistance = d;
                            break;
                        case "AngleDegrees":
                            if (double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out double a))
                                AngleDegrees = a;
                            break;
                        case "TagAnchor":
                            if (Enum.TryParse(v, out TagAnchor anchor))
                                TagAnchorMode = anchor;
                            break;
                    }
                }
            }
            catch { /* lỗi đọc settings không được làm hỏng lệnh */ }
        }

        public static void Save()
        {
            try
            {
                string path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllLines(path, new[]
                {
                    "ManualMode=" + (ManualMode ? "1" : "0"),
                    "LeaderEndKeep=" + (LeaderEndKeep ? "1" : "0"),
                    "LeaderMode=" + LeaderMode.ToString(),
                    "LeaderOnLeft=" + (LeaderOnLeft ? "1" : "0"),
                    "AngleAuto=" + (AngleAuto ? "1" : "0"),
                    "FixedXPickLeaderEnd=" + (FixedXPickLeaderEnd ? "1" : "0"),
                    "TagZByPick=" + (TagZByPick ? "1" : "0"),
                    "CheckTagPosition=" + (CheckTagPosition ? "1" : "0"),
                    "UseTemplate=" + (UseTemplate ? "1" : "0"),
                    "TemplateCopyX=" + (TemplateCopyX ? "1" : "0"),
                    "TemplateCopyZ=" + (TemplateCopyZ ? "1" : "0"),
                    "MultiPinAngle=" + (MultiPinAngle ? "1" : "0"),
                    "MultiPinZ=" + (MultiPinZ ? "1" : "0"),
                    "MultiShiftMode=" + (MultiShiftMode ? "1" : "0"),
                    "MultiAxisZ=" + (MultiAxisZ ? "1" : "0"),
                    "TagMultiObject=" + (TagMultiObject ? "1" : "0"),
                    "TagMultiOffset=" + (TagMultiOffset ? "1" : "0"),
                    "TagGroupRebar=" + (TagGroupRebar ? "1" : "0"),
                    "TagPlaceMode=" + TagPlaceMode.ToString(CultureInfo.InvariantCulture),
                    "TagAngle=" + TagAngle.ToString(CultureInfo.InvariantCulture),
                    "TagDistance=" + TagDistance.ToString(CultureInfo.InvariantCulture),
                    "TagOffsetX=" + TagOffsetX.ToString(CultureInfo.InvariantCulture),
                    "TagOffsetZ=" + TagOffsetZ.ToString(CultureInfo.InvariantCulture),
                    "MultiAngle=" + MultiAngle.ToString(CultureInfo.InvariantCulture),
                    "TemplateTagId=" + TemplateTagId.ToString(CultureInfo.InvariantCulture),
                    "FixedXDistance=" + FixedXDistance.ToString(CultureInfo.InvariantCulture),
                    "FixedTagZ=" + FixedTagZ.ToString(CultureInfo.InvariantCulture),
                    "AngleDegrees=" + AngleDegrees.ToString(CultureInfo.InvariantCulture),
                    "TagAnchor=" + TagAnchorMode.ToString(),
                });
            }
            catch { /* lỗi ghi settings không được làm hỏng lệnh */ }
        }
    }

    /// <summary>
    /// Cửa sổ settings (WPF dựng bằng code) cho lệnh kéo leader của Tag.
    /// </summary>
    public class DragTagLeaderSettingsWindow : Window
    {
        // Nền xanh dương nhạt cho vùng đang được bật.
        private static readonly System.Windows.Media.Brush ActiveBrush =
            new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(208, 232, 255));
        private static readonly System.Windows.Media.Brush InactiveBrush =
            System.Windows.Media.Brushes.Transparent;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP = 0x0101;
        private const int VK_ESCAPE = 0x1B;

        private readonly ExternalEvent _externalEvent;
        private readonly ExternalEvent _pickTplEvent;
        private readonly ExternalEvent _multiEvent;
        private readonly ExternalEvent _tagEvent;
        private readonly ExternalEvent _rebarSecEvent;
        private readonly ExternalEvent _rebarTypeScanEvent;
        private bool _sync;   // chống đệ quy khi tự chuyển radio để khử xung đột

        // ── Tab "Tag Rebar Section" (tái dùng TagRebarSectionSettings/Handler) ──
        private readonly TextBox _txtRsOffsetX, _txtRsRowStep, _txtRsTol, _txtRsAngle;
        private readonly CheckBox _chkRsUseSelection;
        private readonly StackPanel _rsTypeList;     // danh sách checkbox loại thép
        private readonly TextBlock _rsTypeHint;      // dòng gợi ý khi list trống
        private readonly List<CheckBox> _rsTypeChecks = new List<CheckBox>();

        // ── Tab "Chỉnh nhiều tag" ──
        private readonly RadioButton _rbAxisX, _rbAxisZ;
        private readonly RadioButton _rbMultiAlign, _rbMultiShift;
        private readonly CheckBox _chkPinAngle, _chkPinZ;
        private readonly TextBox _txtMultiAngle;
        private readonly StackPanel _rowMultiAngle;

        // ── Tab "Tag đối tượng" ──
        private readonly RadioButton _rbTagModePickZ, _rbTagModePickX, _rbTagModeBoth;
        private readonly TextBox _txtTagDist, _txtTagAngle;
        private readonly CheckBox _chkTagMultiObject, _chkTagMultiOffset, _chkTagGroupRebar;
        private readonly TextBox _txtTagOffsetX, _txtTagOffsetZ;
        private readonly StackPanel _rowTagOffset;

        // ── Panel ① VỊ TRÍ TAG ──
        private readonly Border _tagBorder;
        private readonly RadioButton _rbTagPick, _rbTagDist, _rbTagTpl;
        private readonly RadioButton _rbAnchorCenter, _rbAnchorLeft, _rbAnchorRight;
        private readonly RadioButton _rbTagZPick, _rbTagZFixed;
        private readonly TextBox _txtTagZ;
        private readonly Button _btnSelectTpl;
        private readonly TextBlock _lblTemplate;
        private readonly CheckBox _chkCopyTplX, _chkCopyTplZ;
        private readonly StackPanel _rowTagZ, _rowTpl, _rowTplCopy;

        // ── Panel ② LEADER END ──
        private readonly Border _leBorder;
        private readonly RadioButton _rbLePick, _rbLeDist, _rbLeKeep;
        private readonly CheckBox _chkLeX, _chkLeZ;
        private readonly StackPanel _rowLeAxis;

        // ── ③ Thông số chung ──
        private readonly TextBox _txtDist;
        private readonly RadioButton _rbLeft, _rbRight;
        private readonly TextBox _txtAngle;
        private readonly CheckBox _chkAuto;
        private readonly CheckBox _chkCheckPos;

        public DragTagLeaderSettingsWindow(ExternalEvent externalEvent, ExternalEvent pickTplEvent, ExternalEvent multiEvent, ExternalEvent tagEvent, ExternalEvent rebarSecEvent, ExternalEvent rebarTypeScanEvent)
        {
            _externalEvent = externalEvent;
            _pickTplEvent = pickTplEvent;
            _multiEvent = multiEvent;
            _tagEvent = tagEvent;
            _rebarSecEvent = rebarSecEvent;
            _rebarTypeScanEvent = rebarTypeScanEvent;
            DragTagLeaderSettings.Load();
            TagRebarSectionSettings.Load();

            Title = "Adjust Tag";
            Width = 430;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.CanMinimize;
            // Owner là HWND (Revit) nên dùng CenterScreen thay vì CenterOwner.
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            // Helper dựng control gọn.
            TextBlock Hdr(string t) => new TextBlock { Text = t, FontWeight = FontWeights.Bold, FontSize = 13, Margin = new Thickness(0, 0, 0, 6) };
            TextBlock Lbl(string t) => new TextBlock { Text = t, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            StackPanel Row(params UIElement[] kids)
            {
                var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(18, 3, 0, 0) };
                foreach (var k in kids) p.Children.Add(k);
                return p;
            }

            // Suy ra trạng thái ban đầu từ settings hiện có.
            bool sFixedPickLE = !DragTagLeaderSettings.ManualMode && DragTagLeaderSettings.FixedXPickLeaderEnd;
            bool sFixedPickTag = !DragTagLeaderSettings.ManualMode && !DragTagLeaderSettings.FixedXPickLeaderEnd;
            bool sTagTpl = DragTagLeaderSettings.ManualMode && DragTagLeaderSettings.UseTemplate;
            bool sLeKeep = DragTagLeaderSettings.ManualMode && DragTagLeaderSettings.LeaderEndKeep;
            var lm = DragTagLeaderSettings.LeaderMode;

            var root = new StackPanel { Margin = new Thickness(16) };

            // ===== ① VỊ TRÍ TAG =====
            var tagPanel = new StackPanel();
            tagPanel.Children.Add(Hdr("① VỊ TRÍ TAG"));
            tagPanel.Children.Add(Lbl("Cách đặt:"));
            _rbTagPick = new RadioButton { Content = "Pick (tự click vị trí tag)", GroupName = "TagSrc", IsChecked = !sFixedPickLE && !sTagTpl, Margin = new Thickness(18, 0, 0, 3) };
            _rbTagDist = new RadioButton { Content = "Theo Khoảng cách X (từ leader end)", GroupName = "TagSrc", IsChecked = sFixedPickLE, Margin = new Thickness(18, 0, 0, 3) };
            _rbTagTpl = new RadioButton { Content = "Theo tag mẫu", GroupName = "TagSrc", IsChecked = sTagTpl, Margin = new Thickness(18, 0, 0, 6) };
            tagPanel.Children.Add(_rbTagPick);
            tagPanel.Children.Add(_rbTagDist);
            tagPanel.Children.Add(_rbTagTpl);

            // (Tag = Theo Kc.X) Cao độ tag
            _rbTagZPick = new RadioButton { Content = "Pick", GroupName = "TagZ", IsChecked = DragTagLeaderSettings.TagZByPick, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            _rbTagZFixed = new RadioButton { Content = "Cố định", GroupName = "TagZ", IsChecked = !DragTagLeaderSettings.TagZByPick, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            _txtTagZ = new TextBox { Width = 80, Text = DragTagLeaderSettings.FixedTagZ.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
            _rowTagZ = Row(Lbl("Cao độ tag:"), _rbTagZPick, _rbTagZFixed, _txtTagZ);
            tagPanel.Children.Add(_rowTagZ);

            // (Tag = Theo tag mẫu) chọn mẫu + copy
            _btnSelectTpl = new Button { Content = "Select tag mẫu", Width = 110, Margin = new Thickness(0, 0, 8, 0) };
            _btnSelectTpl.Click += OnSelectTemplateClick;
            _lblTemplate = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            _rowTpl = Row(_btnSelectTpl, _lblTemplate);
            tagPanel.Children.Add(_rowTpl);
            _chkCopyTplX = new CheckBox { Content = "Ngang (X)", IsChecked = DragTagLeaderSettings.TemplateCopyX, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            _chkCopyTplZ = new CheckBox { Content = "Cao độ (Z)", IsChecked = DragTagLeaderSettings.TemplateCopyZ, VerticalAlignment = VerticalAlignment.Center };
            _rowTplCopy = Row(Lbl("Copy:"), _chkCopyTplX, _chkCopyTplZ);
            tagPanel.Children.Add(_rowTplCopy);

            // Neo (mọi cách đặt): mép/giữa nào của tag nằm tại điểm tham chiếu.
            _rbAnchorCenter = new RadioButton { Content = "Giữa", GroupName = "Anchor", IsChecked = DragTagLeaderSettings.TagAnchorMode == TagAnchor.Center, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            _rbAnchorLeft = new RadioButton { Content = "Mép trái", GroupName = "Anchor", IsChecked = DragTagLeaderSettings.TagAnchorMode == TagAnchor.Left, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            _rbAnchorRight = new RadioButton { Content = "Mép phải", GroupName = "Anchor", IsChecked = DragTagLeaderSettings.TagAnchorMode == TagAnchor.Right, VerticalAlignment = VerticalAlignment.Center };
            tagPanel.Children.Add(Row(Lbl("Neo tại:"), _rbAnchorCenter, _rbAnchorLeft, _rbAnchorRight));

            _tagBorder = WrapSection(tagPanel);
            root.Children.Add(_tagBorder);

            // ===== ② LEADER END =====
            var lePanel = new StackPanel();
            lePanel.Children.Add(Hdr("② LEADER END"));
            lePanel.Children.Add(Lbl("Cách đặt:"));
            _rbLePick = new RadioButton { Content = "Pick (tự click vị trí leader end)", GroupName = "LeSrc", IsChecked = !sFixedPickTag && !sLeKeep, Margin = new Thickness(18, 0, 0, 3) };
            _rbLeDist = new RadioButton { Content = "Theo Khoảng cách X (từ tag)", GroupName = "LeSrc", IsChecked = sFixedPickTag, Margin = new Thickness(18, 0, 0, 3) };
            _rbLeKeep = new RadioButton { Content = "Giữ nguyên (chỉ di chuyển tag)", GroupName = "LeSrc", IsChecked = sLeKeep, Margin = new Thickness(18, 0, 0, 6) };
            lePanel.Children.Add(_rbLePick);
            lePanel.Children.Add(_rbLeDist);
            lePanel.Children.Add(_rbLeKeep);

            // (LE = Pick) đổi trục nào theo điểm pick
            _chkLeX = new CheckBox { Content = "Ngang (X)", IsChecked = lm == LeaderEndMode.ChangeX || lm == LeaderEndMode.ChangeBoth, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            _chkLeZ = new CheckBox { Content = "Cao độ (Z)", IsChecked = lm == LeaderEndMode.ChangeZ || lm == LeaderEndMode.ChangeBoth, VerticalAlignment = VerticalAlignment.Center };
            _rowLeAxis = Row(Lbl("Đổi theo điểm pick:"), _chkLeX, _chkLeZ);
            lePanel.Children.Add(_rowLeAxis);

            _leBorder = WrapSection(lePanel);
            root.Children.Add(_leBorder);

            // ===== ③ THÔNG SỐ CHUNG =====
            var cmnPanel = new StackPanel();
            cmnPanel.Children.Add(Hdr("③ THÔNG SỐ CHUNG"));
            _txtDist = new TextBox { Width = 80, Text = DragTagLeaderSettings.FixedXDistance.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
            _rbLeft = new RadioButton { Content = "Trái", GroupName = "Side", IsChecked = DragTagLeaderSettings.LeaderOnLeft, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            _rbRight = new RadioButton { Content = "Phải", GroupName = "Side", IsChecked = !DragTagLeaderSettings.LeaderOnLeft, VerticalAlignment = VerticalAlignment.Center };
            cmnPanel.Children.Add(Row(Lbl("Khoảng cách X:"), _txtDist, Lbl("    Leader end ở:"), _rbLeft, _rbRight));

            _txtAngle = new TextBox { Width = 60, Text = DragTagLeaderSettings.AngleDegrees.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
            _chkAuto = new CheckBox { Content = "Auto (góc tự theo Kc.X)", IsChecked = DragTagLeaderSettings.AngleAuto, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            cmnPanel.Children.Add(Row(Lbl("Góc nghiêng (độ):"), _txtAngle, _chkAuto));

            _chkCheckPos = new CheckBox { Content = "Cảnh báo khi leader end ra ngoài đối tượng", IsChecked = DragTagLeaderSettings.CheckTagPosition, Margin = new Thickness(18, 6, 0, 0) };
            cmnPanel.Children.Add(_chkCheckPos);
            root.Children.Add(WrapSection(cmnPanel));

            // ===== Ghi chú =====
            root.Children.Add(new TextBlock
            {
                Text = "Bấm Run rồi pick liên tục theo thứ tự ① rồi ②. Đổi lựa chọn áp dụng "
                     + "ngay từ tag kế tiếp. Esc khi chọn tag để KẾT THÚC.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 12)
            });

            // ===== Nút =====
            var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnRun = new Button { Content = "Run", Width = 80, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
            var btnClose = new Button { Content = "Đóng", Width = 80 };
            btnRun.Click += OnRunClick;
            btnClose.Click += (s2, e2) => Close();
            btnPanel.Children.Add(btnRun);
            btnPanel.Children.Add(btnClose);
            root.Children.Add(btnPanel);

            // Live-apply: đổi BẤT KỲ control nào cũng cập nhật settings ngay.
            RoutedEventHandler live = (s2, e2) => { UpdateEnabledState(); ApplyLive(); };
            _rbTagPick.Checked += live; _rbTagDist.Checked += live; _rbTagTpl.Checked += live;
            _rbAnchorCenter.Checked += live; _rbAnchorLeft.Checked += live; _rbAnchorRight.Checked += live;
            _rbTagZPick.Checked += live; _rbTagZFixed.Checked += live;
            _chkCopyTplX.Checked += live; _chkCopyTplX.Unchecked += live;
            _chkCopyTplZ.Checked += live; _chkCopyTplZ.Unchecked += live;
            _rbLePick.Checked += live; _rbLeDist.Checked += live; _rbLeKeep.Checked += live;
            _chkLeX.Checked += live; _chkLeX.Unchecked += live;
            _chkLeZ.Checked += live; _chkLeZ.Unchecked += live;
            _rbLeft.Checked += live; _rbRight.Checked += live;
            _chkAuto.Checked += live; _chkAuto.Unchecked += live;
            _chkCheckPos.Checked += live; _chkCheckPos.Unchecked += live;
            _txtDist.TextChanged += (s2, e2) => ApplyLive();
            _txtAngle.TextChanged += (s2, e2) => ApplyLive();
            _txtTagZ.TextChanged += (s2, e2) => ApplyLive();

            Closed += (s2, e2) => { DragTagLeaderSettings.Save(); TagRebarSectionSettings.Save(); };

            // ===== TAB 2: CHỈNH NHIỀU TAG =====
            var multiRoot = new StackPanel { Margin = new Thickness(16) };
            multiRoot.Children.Add(Hdr("CHỈNH VỊ TRÍ NHIỀU TAG (theo trục ngang X)"));
            multiRoot.Children.Add(new TextBlock
            {
                Text = "Bấm Run, chọn đối tượng (click thêm / click lại để bỏ; có thể chọn "
                     + "sẵn trước), rồi pick điểm theo chế độ bên dưới.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 10)
            });

            // Phương cần chỉnh: X (ngang) hay Z (cao độ).
            _rbAxisX = new RadioButton { Content = "X (ngang)", GroupName = "MultiAxis", IsChecked = !DragTagLeaderSettings.MultiAxisZ, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
            _rbAxisZ = new RadioButton { Content = "Z (cao độ)", GroupName = "MultiAxis", IsChecked = DragTagLeaderSettings.MultiAxisZ, VerticalAlignment = VerticalAlignment.Center };
            var axisRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            axisRow.Children.Add(Lbl("Phương:"));
            axisRow.Children.Add(_rbAxisX);
            axisRow.Children.Add(_rbAxisZ);
            multiRoot.Children.Add(axisRow);

            // Chế độ: căn về 1 toạ độ chung (1 điểm) hay dịch cùng 1 đoạn (2 điểm).
            _rbMultiAlign = new RadioButton
            {
                Content = "Căn về cùng 1 toạ độ (click 1 điểm)",
                GroupName = "MultiMode",
                IsChecked = !DragTagLeaderSettings.MultiShiftMode,
                Margin = new Thickness(0, 0, 0, 3)
            };
            _rbMultiShift = new RadioButton
            {
                Content = "Dịch tất cả cùng 1 đoạn (click 2 điểm: gốc → đích)",
                GroupName = "MultiMode",
                IsChecked = DragTagLeaderSettings.MultiShiftMode,
                Margin = new Thickness(0, 0, 0, 10)
            };
            multiRoot.Children.Add(_rbMultiAlign);
            multiRoot.Children.Add(_rbMultiShift);

            _chkPinAngle = new CheckBox
            {
                Content = "Pin góc (giữ nguyên góc & hình dạng leader của từng tag)",
                IsChecked = DragTagLeaderSettings.MultiPinAngle,
                Margin = new Thickness(0, 0, 0, 6)
            };
            _chkPinZ = new CheckBox
            {
                Content = MultiPinPerpLabel(DragTagLeaderSettings.MultiAxisZ),
                IsChecked = DragTagLeaderSettings.MultiPinZ,
                Margin = new Thickness(0, 0, 0, 6)
            };
            multiRoot.Children.Add(_chkPinAngle);

            // Góc nhập tay — dùng khi KHÔNG pin góc.
            _txtMultiAngle = new TextBox { Width = 60, Text = DragTagLeaderSettings.MultiAngle.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
            _rowMultiAngle = Row(Lbl("Góc nghiêng (độ):"), _txtMultiAngle);
            multiRoot.Children.Add(_rowMultiAngle);

            multiRoot.Children.Add(_chkPinZ);

            multiRoot.Children.Add(new TextBlock
            {
                Text = "Lưu ý: bỏ Pin trục còn lại thì trục đó lấy theo điểm click. Bỏ Pin góc "
                     + "thì leader end giữ nguyên (neo đối tượng), đoạn nghiêng dùng góc nhập ở trên.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 6, 0, 12)
            });

            var multiBtnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnRunMulti = new Button { Content = "Run", Width = 80, Margin = new Thickness(0, 0, 8, 0) };
            var btnCloseMulti = new Button { Content = "Đóng", Width = 80 };
            btnRunMulti.Click += OnRunMultiClick;
            btnCloseMulti.Click += (s2, e2) => Close();
            multiBtnPanel.Children.Add(btnRunMulti);
            multiBtnPanel.Children.Add(btnCloseMulti);
            multiRoot.Children.Add(multiBtnPanel);

            RoutedEventHandler liveMulti = (s2, e2) =>
            {
                bool axisZ = _rbAxisZ.IsChecked == true;
                DragTagLeaderSettings.MultiAxisZ = axisZ;
                DragTagLeaderSettings.MultiShiftMode = _rbMultiShift.IsChecked == true;
                DragTagLeaderSettings.MultiPinAngle = _chkPinAngle.IsChecked == true;
                DragTagLeaderSettings.MultiPinZ = _chkPinZ.IsChecked == true;
                // Nhãn "Pin trục còn lại" đổi theo phương đang chọn.
                _chkPinZ.Content = MultiPinPerpLabel(axisZ);
                // Ô góc chỉ dùng khi KHÔNG pin góc.
                _rowMultiAngle.IsEnabled = _chkPinAngle.IsChecked != true;
                // Dịch 1 đoạn chỉ chạy theo 1 phương => Pin trục còn lại không áp dụng.
                _chkPinZ.IsEnabled = _rbMultiShift.IsChecked != true;
            };
            _rbAxisX.Checked += liveMulti; _rbAxisZ.Checked += liveMulti;
            _rbMultiAlign.Checked += liveMulti; _rbMultiShift.Checked += liveMulti;
            _chkPinAngle.Checked += liveMulti; _chkPinAngle.Unchecked += liveMulti;
            _chkPinZ.Checked += liveMulti; _chkPinZ.Unchecked += liveMulti;
            _txtMultiAngle.TextChanged += (s2, e2) =>
            {
                if (TryParseDistance(_txtMultiAngle.Text, out double a) && a > 0 && a < 180)
                    DragTagLeaderSettings.MultiAngle = a;
            };
            _rowMultiAngle.IsEnabled = _chkPinAngle.IsChecked != true;
            _chkPinZ.IsEnabled = _rbMultiShift.IsChecked != true;

            // ===== TAB 3: TAG ĐỐI TƯỢNG =====
            var tagRoot = new StackPanel { Margin = new Thickness(16) };
            tagRoot.Children.Add(Hdr("TAG ĐỐI TƯỢNG (tạo tag mới)"));
            tagRoot.Children.Add(new TextBlock
            {
                Text = "Bấm Run, chọn nhiều phần tử, rồi click 1 điểm. Tag tạo bằng tag mặc "
                     + "định của category. Khoảng cách nhập số âm để đổi chiều.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 10)
            });

            tagRoot.Children.Add(Lbl("Chế độ đặt:"));
            _rbTagModePickZ = new RadioButton { Content = "Pick Z, pin X (Z theo pick; X = leader end + khoảng cách)", GroupName = "TagMode", IsChecked = DragTagLeaderSettings.TagPlaceMode == 0, Margin = new Thickness(18, 0, 0, 3) };
            _rbTagModePickX = new RadioButton { Content = "Pick X, pin Z (X theo pick; Z = leader end + khoảng cách)", GroupName = "TagMode", IsChecked = DragTagLeaderSettings.TagPlaceMode == 1, Margin = new Thickness(18, 0, 0, 3) };
            _rbTagModeBoth = new RadioButton { Content = "Pick cả X & Z (tag đúng điểm pick, bỏ qua khoảng cách)", GroupName = "TagMode", IsChecked = DragTagLeaderSettings.TagPlaceMode == 2, Margin = new Thickness(18, 0, 0, 6) };
            tagRoot.Children.Add(_rbTagModePickZ);
            tagRoot.Children.Add(_rbTagModePickX);
            tagRoot.Children.Add(_rbTagModeBoth);

            _txtTagDist = new TextBox { Width = 90, Text = DragTagLeaderSettings.TagDistance.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
            tagRoot.Children.Add(Row(Lbl("Khoảng cách:"), _txtTagDist));
            _txtTagAngle = new TextBox { Width = 60, Text = DragTagLeaderSettings.TagAngle.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
            tagRoot.Children.Add(Row(Lbl("Góc nghiêng (độ):"), _txtTagAngle));

            _chkTagGroupRebar = new CheckBox { Content = "Rebar cùng số hiệu: gộp chung 1 tag (nhiều leader)", IsChecked = DragTagLeaderSettings.TagGroupRebar, Margin = new Thickness(0, 12, 0, 6) };
            tagRoot.Children.Add(_chkTagGroupRebar);

            _chkTagMultiObject = new CheckBox { Content = "Tag nhiều đối tượng (tắt = chọn 1 đối tượng, tag luôn)", IsChecked = DragTagLeaderSettings.TagMultiObject, Margin = new Thickness(0, 6, 0, 6) };
            tagRoot.Children.Add(_chkTagMultiObject);
            _chkTagMultiOffset = new CheckBox { Content = "Offset tuần tự (pick hướng offset sau khi đặt)", IsChecked = DragTagLeaderSettings.TagMultiOffset, Margin = new Thickness(18, 0, 0, 6) };
            tagRoot.Children.Add(_chkTagMultiOffset);
            _txtTagOffsetX = new TextBox { Width = 80, Text = DragTagLeaderSettings.TagOffsetX.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
            _txtTagOffsetZ = new TextBox { Width = 80, Text = DragTagLeaderSettings.TagOffsetZ.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
            _rowTagOffset = Row(Lbl("Offset X:"), _txtTagOffsetX, Lbl("    Offset Z:"), _txtTagOffsetZ);
            tagRoot.Children.Add(_rowTagOffset);

            tagRoot.Children.Add(new TextBlock
            {
                Text = "Offset: tag gần điểm pick nhất đặt tại điểm pick; các tag còn lại lệch "
                     + "dần (Offset X, Z) theo thứ tự gần điểm pick.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 6, 0, 12)
            });

            var tagBtnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnRunTag = new Button { Content = "Run", Width = 80, Margin = new Thickness(0, 0, 8, 0) };
            var btnCloseTag = new Button { Content = "Đóng", Width = 80 };
            btnRunTag.Click += OnRunTagClick;
            btnCloseTag.Click += (s2, e2) => Close();
            tagBtnPanel.Children.Add(btnRunTag);
            tagBtnPanel.Children.Add(btnCloseTag);
            tagRoot.Children.Add(tagBtnPanel);

            RoutedEventHandler liveTag = (s2, e2) =>
            {
                DragTagLeaderSettings.TagPlaceMode = _rbTagModePickX.IsChecked == true ? 1
                    : _rbTagModeBoth.IsChecked == true ? 2 : 0;
                DragTagLeaderSettings.TagMultiObject = _chkTagMultiObject.IsChecked == true;
                DragTagLeaderSettings.TagMultiOffset = _chkTagMultiOffset.IsChecked == true;
                DragTagLeaderSettings.TagGroupRebar = _chkTagGroupRebar.IsChecked == true;
                // Offset CHỈ dành cho tag nhiều đối tượng.
                bool multi = _chkTagMultiObject.IsChecked == true;
                _chkTagMultiOffset.IsEnabled = multi;
                _rowTagOffset.IsEnabled = multi && _chkTagMultiOffset.IsChecked == true;
                // Chế độ "pick cả X & Z" bỏ qua khoảng cách.
                _txtTagDist.IsEnabled = _rbTagModeBoth.IsChecked != true;
            };
            _rbTagModePickZ.Checked += liveTag; _rbTagModePickX.Checked += liveTag; _rbTagModeBoth.Checked += liveTag;
            _chkTagMultiObject.Checked += liveTag; _chkTagMultiObject.Unchecked += liveTag;
            _chkTagMultiOffset.Checked += liveTag; _chkTagMultiOffset.Unchecked += liveTag;
            _chkTagGroupRebar.Checked += liveTag; _chkTagGroupRebar.Unchecked += liveTag;
            _txtTagDist.TextChanged += (s2, e2) => { if (TryParseDistance(_txtTagDist.Text, out double d)) DragTagLeaderSettings.TagDistance = d; };
            _txtTagAngle.TextChanged += (s2, e2) => { if (TryParseDistance(_txtTagAngle.Text, out double a) && a > 0 && a < 180) DragTagLeaderSettings.TagAngle = a; };
            _txtTagOffsetX.TextChanged += (s2, e2) => { if (TryParseDistance(_txtTagOffsetX.Text, out double d)) DragTagLeaderSettings.TagOffsetX = d; };
            _txtTagOffsetZ.TextChanged += (s2, e2) => { if (TryParseDistance(_txtTagOffsetZ.Text, out double d)) DragTagLeaderSettings.TagOffsetZ = d; };
            _chkTagMultiOffset.IsEnabled = _chkTagMultiObject.IsChecked == true;
            _rowTagOffset.IsEnabled = _chkTagMultiObject.IsChecked == true && _chkTagMultiOffset.IsChecked == true;
            _txtTagDist.IsEnabled = _rbTagModeBoth.IsChecked != true;

            // ===== TAB 4: TAG REBAR SECTION (tái dùng handler/settings có sẵn) =====
            var rsRoot = new StackPanel { Margin = new Thickness(16) };
            rsRoot.Children.Add(Hdr("TAG REBAR MẶT CẮT NGANG"));
            rsRoot.Children.Add(new TextBlock
            {
                Text = "Mở mặt cắt ngang dầm, chọn các rebar cần tag (hoặc bật quét toàn "
                     + "view), rồi bấm Run. Tag xếp theo hàng, slot đếm từ gần tâm ra xa.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 10)
            });

            _chkRsUseSelection = new CheckBox
            {
                Content = "Chỉ dùng rebar đang chọn (tắt = quét toàn bộ rebar trong view)",
                IsChecked = TagRebarSectionSettings.UseSelectionOnly,
                Margin = new Thickness(0, 0, 0, 10)
            };
            rsRoot.Children.Add(_chkRsUseSelection);

            TextBlock LblW(string t) => new TextBlock { Text = t, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Width = 190 };
            StackPanel RowRs(params UIElement[] kids)
            {
                var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
                foreach (var k in kids) p.Children.Add(k);
                return p;
            }
            _txtRsOffsetX = new TextBox { Width = 80, Text = TagRebarSectionSettings.OffsetX.ToString(CultureInfo.InvariantCulture) };
            _txtRsRowStep = new TextBox { Width = 80, Text = TagRebarSectionSettings.RowStepUp.ToString(CultureInfo.InvariantCulture) };
            _txtRsTol = new TextBox { Width = 80, Text = TagRebarSectionSettings.RowToleranceMm.ToString(CultureInfo.InvariantCulture) };
            _txtRsAngle = new TextBox { Width = 80, Text = TagRebarSectionSettings.TagAngle.ToString(CultureInfo.InvariantCulture) };
            rsRoot.Children.Add(RowRs(LblW("Offset X (dịch phải, mm):"), _txtRsOffsetX));
            rsRoot.Children.Add(RowRs(LblW("Offset Z mỗi slot (mm):"), _txtRsRowStep));
            rsRoot.Children.Add(RowRs(LblW("Dung sai cùng hàng (mm):"), _txtRsTol));
            rsRoot.Children.Add(RowRs(LblW("Góc nghiêng leader (độ):"), _txtRsAngle));

            // Bộ lọc loại thép: tick loại thép muốn tag. Trống = tag tất cả.
            var diaHeader = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 4) };
            diaHeader.Children.Add(new TextBlock { Text = "Chỉ tag loại thép (tick):", FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            var btnLoadDia = new Button { Content = "Tải danh sách", Width = 100, Margin = new Thickness(0, 0, 6, 0) };
            var btnAllDia = new Button { Content = "Tất cả", Width = 55, Margin = new Thickness(0, 0, 4, 0) };
            var btnNoneDia = new Button { Content = "Bỏ hết", Width = 55 };
            btnLoadDia.Click += (s2, e2) => _rebarTypeScanEvent?.Raise();
            btnAllDia.Click += (s2, e2) => { foreach (var c in _rsTypeChecks) c.IsChecked = true; };
            btnNoneDia.Click += (s2, e2) => { foreach (var c in _rsTypeChecks) c.IsChecked = false; };
            diaHeader.Children.Add(btnLoadDia);
            diaHeader.Children.Add(btnAllDia);
            diaHeader.Children.Add(btnNoneDia);
            rsRoot.Children.Add(diaHeader);

            _rsTypeList = new StackPanel();
            _rsTypeHint = new TextBlock
            {
                Text = "Bấm \"Tải danh sách\" để lấy các loại thép (Rebar Bar Type) có trong view "
                     + "hiện tại (hoặc trong rebar đang chọn). Không tick gì = tag tất cả loại.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray
            };
            _rsTypeList.Children.Add(_rsTypeHint);
            rsRoot.Children.Add(new Border
            {
                BorderBrush = System.Windows.Media.Brushes.LightGray,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 0, 8),
                Child = new ScrollViewer { MaxHeight = 160, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _rsTypeList }
            });

            rsRoot.Children.Add(new TextBlock
            {
                Text = "Slot đếm từ gần tâm dầm → xa tâm. Mỗi REBAR_NUMBER trong 1 hàng "
                     + "chiếm 1 slot; offset = slot × \"Offset Z mỗi slot\".",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 10, 0, 12)
            });

            var rsBtnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnRunRs = new Button { Content = "Run", Width = 80, Margin = new Thickness(0, 0, 8, 0) };
            var btnCloseRs = new Button { Content = "Đóng", Width = 80 };
            btnRunRs.Click += OnRunRebarSectionClick;
            btnCloseRs.Click += (s2, e2) => Close();
            rsBtnPanel.Children.Add(btnRunRs);
            rsBtnPanel.Children.Add(btnCloseRs);
            rsRoot.Children.Add(rsBtnPanel);

            // ===== Gộp các tab =====
            var tabs = new TabControl { Margin = new Thickness(6) };
            tabs.Items.Add(new TabItem { Header = "Modify Tag", Content = root });
            tabs.Items.Add(new TabItem { Header = "Modify MultiTag", Content = multiRoot });
            tabs.Items.Add(new TabItem { Header = "Tag", Content = tagRoot });
            tabs.Items.Add(new TabItem { Header = "Tag Rebar Section", Content = rsRoot });
            Content = tabs;

            UpdateEnabledState();
            RefreshTemplateLabel();

            // Tự nạp danh sách loại thép 1 lần khi mở (có thể bấm "Tải danh sách"
            // để nạp lại).
            Loaded += (s2, e2) => _rebarTypeScanEvent?.Raise();
        }

        /// <summary>Cập nhật nhãn hiển thị ID tag mẫu (gọi sau khi chọn xong).</summary>
        public void RefreshTemplateLabel()
        {
            long id = DragTagLeaderSettings.TemplateTagId;
            _lblTemplate.Text = id > 0 ? ("ID mẫu: " + id) : "Chưa chọn mẫu";
        }

        private void OnSelectTemplateClick(object sender, RoutedEventArgs e)
        {
            // Bật "Theo tag mẫu".
            _rbTagTpl.IsChecked = true;

            // Nếu đang trong vòng lặp pick (PickObject đang chờ): gửi Esc cho Revit
            // để HUỶ pick hiện tại -> vòng lặp kết thúc -> sự kiện chọn mẫu (Raise
            // bên dưới, đang xếp hàng) mới chạy được ngay mà không cần Esc tay.
            if (DragTagLeaderEventHandler.IsBusy)
                CancelCurrentPick();

            // PickObject chọn tag mẫu cần API context => raise ExternalEvent.
            _pickTplEvent?.Raise();
        }

        /// <summary>Gửi Esc cho cửa sổ Revit để huỷ PickObject đang chờ (kết thúc loop).</summary>
        private void CancelCurrentPick()
        {
            IntPtr revit = new System.Windows.Interop.WindowInteropHelper(this).Owner;
            if (revit != IntPtr.Zero)
            {
                PostMessage(revit, WM_KEYDOWN, (IntPtr)VK_ESCAPE, IntPtr.Zero);
                PostMessage(revit, WM_KEYUP, (IntPtr)VK_ESCAPE, IntPtr.Zero);
            }
        }

        /// <summary>Bọc 1 panel vào Border có viền + bo góc (để tô nền sáng/tối).</summary>
        private static Border WrapSection(UIElement child)
        {
            return new Border
            {
                BorderBrush = System.Windows.Media.Brushes.LightGray,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8),
                Margin = new Thickness(0, 0, 0, 10),
                Child = child
            };
        }

        private void UpdateEnabledState()
        {
            if (_sync) return;
            _sync = true;
            try
            {
                // Khử xung đột: CHỈ MỘT bên được "Theo Kc.X" (tránh vòng lặp vô lý).
                if (_rbTagDist.IsChecked == true && (_rbLeDist.IsChecked == true || _rbLeKeep.IsChecked == true))
                    _rbLePick.IsChecked = true;
                if (_rbLeDist.IsChecked == true && (_rbTagDist.IsChecked == true || _rbTagTpl.IsChecked == true))
                    _rbTagPick.IsChecked = true;

                bool tagDist = _rbTagDist.IsChecked == true;
                bool tagTpl = _rbTagTpl.IsChecked == true;
                bool leDist = _rbLeDist.IsChecked == true;
                bool lePick = _rbLePick.IsChecked == true;

                // Auto chỉ hợp lệ khi KHÔNG bên nào "Theo Kc.X".
                if (_chkAuto.IsChecked == true && (tagDist || leDist))
                    _chkAuto.IsChecked = false;
                bool auto = _chkAuto.IsChecked == true;

                // Hiện/ẩn hàng phụ TAG.
                _rowTagZ.Visibility = tagDist ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                _rowTpl.Visibility = tagTpl ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                _rowTplCopy.Visibility = tagTpl ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                _txtTagZ.IsEnabled = _rbTagZFixed.IsChecked == true;

                // Hàng "đổi trục" chỉ khi LE = Pick.
                _rowLeAxis.Visibility = lePick ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

                // Vô hiệu hoá lựa chọn xung đột cho rõ ràng.
                _rbLeDist.IsEnabled = !tagDist;
                _rbLeKeep.IsEnabled = !tagDist;
                _rbTagDist.IsEnabled = !leDist;
                _rbTagTpl.IsEnabled = !leDist;

                _chkAuto.IsEnabled = !(tagDist || leDist);
                _txtAngle.IsEnabled = !auto;

                // Khoảng cách X + Trái/Phải dùng khi có bên "Theo Kc.X" hoặc Auto.
                bool useDist = tagDist || leDist || auto;
                _txtDist.IsEnabled = useDist;
                _rbLeft.IsEnabled = useDist;
                _rbRight.IsEnabled = useDist;

                // Tô nền: panel cần pick thì sáng; LE "giữ nguyên" thì mờ.
                _tagBorder.Background = ActiveBrush;
                _leBorder.Background = (_rbLeKeep.IsChecked == true) ? InactiveBrush : ActiveBrush;
            }
            finally { _sync = false; }
        }

        /// <summary>
        /// Ghi lựa chọn hiện tại vào settings (best-effort, KHÔNG popup) để loop
        /// đang chạy áp dụng NGAY ở tag kế tiếp — không cần bấm Run.
        /// </summary>
        private void ApplyLive()
        {
            bool tagDist = _rbTagDist.IsChecked == true;
            bool tagTpl = _rbTagTpl.IsChecked == true;
            bool leDist = _rbLeDist.IsChecked == true;
            bool leKeep = _rbLeKeep.IsChecked == true;

            // Ánh xạ 2 panel -> chế độ nội bộ (handler đã xử lý theo các cờ này):
            if (tagDist)        // tag tính từ leader end đã pick
            {
                DragTagLeaderSettings.ManualMode = false;
                DragTagLeaderSettings.FixedXPickLeaderEnd = true;
                DragTagLeaderSettings.LeaderEndKeep = false;
            }
            else if (leDist)    // leader end tính từ tag đã pick
            {
                DragTagLeaderSettings.ManualMode = false;
                DragTagLeaderSettings.FixedXPickLeaderEnd = false;
                DragTagLeaderSettings.LeaderEndKeep = false;
            }
            else                // manual: tag pick/mẫu + leader end pick/giữ nguyên
            {
                DragTagLeaderSettings.ManualMode = true;
                DragTagLeaderSettings.FixedXPickLeaderEnd = false;
                DragTagLeaderSettings.LeaderEndKeep = leKeep;
            }

            DragTagLeaderSettings.UseTemplate = tagTpl;
            DragTagLeaderSettings.TemplateCopyX = _chkCopyTplX.IsChecked == true;
            DragTagLeaderSettings.TemplateCopyZ = _chkCopyTplZ.IsChecked == true;
            DragTagLeaderSettings.AngleAuto = _chkAuto.IsChecked == true;

            // Trục đổi của leader end (khi LE = Pick) -> LeaderMode.
            bool leX = _chkLeX.IsChecked == true;
            bool leZ = _chkLeZ.IsChecked == true;
            DragTagLeaderSettings.LeaderMode =
                (leX && leZ) ? LeaderEndMode.ChangeBoth :
                leX ? LeaderEndMode.ChangeX : LeaderEndMode.ChangeZ;

            DragTagLeaderSettings.TagZByPick = _rbTagZPick.IsChecked == true;
            DragTagLeaderSettings.LeaderOnLeft = _rbLeft.IsChecked == true;
            DragTagLeaderSettings.CheckTagPosition = _chkCheckPos.IsChecked == true;

            if (_rbAnchorLeft.IsChecked == true) DragTagLeaderSettings.TagAnchorMode = TagAnchor.Left;
            else if (_rbAnchorRight.IsChecked == true) DragTagLeaderSettings.TagAnchorMode = TagAnchor.Right;
            else DragTagLeaderSettings.TagAnchorMode = TagAnchor.Center;

            if (TryParseDistance(_txtDist.Text, out double d) && d >= 0)
                DragTagLeaderSettings.FixedXDistance = d;
            if (TryParseDistance(_txtAngle.Text, out double a) && a > 0 && a < 180)
                DragTagLeaderSettings.AngleDegrees = a;
            if (TryParseDistance(_txtTagZ.Text, out double tz))
                DragTagLeaderSettings.FixedTagZ = tz;
        }

        private void OnRunClick(object sender, RoutedEventArgs e)
        {
            bool tagDist = _rbTagDist.IsChecked == true;
            bool leDist = _rbLeDist.IsChecked == true;
            bool auto = _chkAuto.IsChecked == true;

            // Khoảng cách X cần khi có bên "Theo Kc.X" hoặc Auto.
            bool needDist = tagDist || leDist || auto;
            if (needDist && !(TryParseDistance(_txtDist.Text, out double d) && d >= 0))
            {
                MessageBox.Show("Khoảng cách X không hợp lệ. Nhập số ≥ 0.",
                    "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Góc cần hợp lệ khi KHÔNG bật Auto.
            if (!auto && !(TryParseDistance(_txtAngle.Text, out double ang) && ang > 0 && ang < 180))
            {
                MessageBox.Show("Góc nghiêng không hợp lệ. Nhập số trong khoảng (0, 180).",
                    "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Cao độ tag cố định (Tag = Theo Kc.X + Z cố định).
            if (tagDist && _rbTagZFixed.IsChecked == true && !TryParseDistance(_txtTagZ.Text, out _))
            {
                MessageBox.Show("Cao độ Z của tag không hợp lệ.",
                    "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Ghi toàn bộ lựa chọn (dùng chung với live-apply) rồi lưu ra file.
            ApplyLive();
            DragTagLeaderSettings.Save();

            // Nếu loop ĐANG chạy: gửi Esc huỷ pick hiện tại để loop kết thúc, rồi
            // Raise để KHỞI ĐỘNG LẠI ngay với setting mới (Raise xếp hàng, chạy sau
            // khi loop hiện tại thoát). Nếu chưa chạy: Raise để bắt đầu.
            if (DragTagLeaderEventHandler.IsBusy)
                CancelCurrentPick();
            _externalEvent?.Raise();
        }

        private void OnRunTagClick(object sender, RoutedEventArgs e)
        {
            bool both = _rbTagModeBoth.IsChecked == true;

            if (!both && !TryParseDistance(_txtTagDist.Text, out _))
            {
                MessageBox.Show("Khoảng cách không hợp lệ.",
                    "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!(TryParseDistance(_txtTagAngle.Text, out double ang) && ang > 0 && ang < 180))
            {
                MessageBox.Show("Góc nghiêng không hợp lệ. Nhập số trong khoảng (0, 180).",
                    "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            DragTagLeaderSettings.TagPlaceMode = _rbTagModePickX.IsChecked == true ? 1 : both ? 2 : 0;
            DragTagLeaderSettings.TagMultiObject = _chkTagMultiObject.IsChecked == true;
            DragTagLeaderSettings.TagMultiOffset = _chkTagMultiOffset.IsChecked == true;
            DragTagLeaderSettings.TagGroupRebar = _chkTagGroupRebar.IsChecked == true;
            DragTagLeaderSettings.TagAngle = ang;
            if (TryParseDistance(_txtTagDist.Text, out double dd)) DragTagLeaderSettings.TagDistance = dd;
            if (TryParseDistance(_txtTagOffsetX.Text, out double ox)) DragTagLeaderSettings.TagOffsetX = ox;
            if (TryParseDistance(_txtTagOffsetZ.Text, out double oz)) DragTagLeaderSettings.TagOffsetZ = oz;
            DragTagLeaderSettings.Save();

            if (DragTagLeaderEventHandler.IsBusy || MultiTagMoveHandler.IsBusy || TagObjectsHandler.IsBusy)
                CancelCurrentPick();
            _tagEvent?.Raise();
        }

        /// <summary>Đổ danh sách loại thép (RebarBarType) vào checklist, giữ lại các
        /// loại đã tick trước đó (theo settings).</summary>
        public void PopulateRebarTypes(List<string> typeNames)
        {
            Dispatcher.Invoke(() =>
            {
                var selected = TagRebarSectionHandler.ParseTypeNames(TagRebarSectionSettings.TagTypeNames);
                _rsTypeChecks.Clear();
                _rsTypeList.Children.Clear();
                if (typeNames == null || typeNames.Count == 0)
                {
                    _rsTypeHint.Text = "Không tìm thấy rebar nào trong view (hoặc selection trống).";
                    _rsTypeList.Children.Add(_rsTypeHint);
                    return;
                }
                foreach (string name in typeNames)
                {
                    var cb = new CheckBox
                    {
                        Content = name,
                        IsChecked = selected.Contains(name),
                        Tag = name,
                        Margin = new Thickness(0, 2, 0, 2)
                    };
                    _rsTypeChecks.Add(cb);
                    _rsTypeList.Children.Add(cb);
                }
            });
        }

        private void OnRunRebarSectionClick(object sender, RoutedEventArgs e)
        {
            if (!TryParseDistance(_txtRsOffsetX.Text, out double offsetX))
            { MessageBox.Show("Offset X không hợp lệ.", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!TryParseDistance(_txtRsRowStep.Text, out double rowStep))
            { MessageBox.Show("Offset Z mỗi slot không hợp lệ.", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!(TryParseDistance(_txtRsTol.Text, out double tol) && tol > 0))
            { MessageBox.Show("Dung sai cùng hàng phải > 0.", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!(TryParseDistance(_txtRsAngle.Text, out double angle) && angle > 0 && angle < 180))
            { MessageBox.Show("Góc nghiêng phải trong khoảng (0, 180).", "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning); return; }

            TagRebarSectionSettings.OffsetX = offsetX;
            TagRebarSectionSettings.RowStepUp = rowStep;
            TagRebarSectionSettings.RowToleranceMm = tol;
            TagRebarSectionSettings.TagAngle = angle;
            TagRebarSectionSettings.UseSelectionOnly = _chkRsUseSelection.IsChecked == true;
            // Loại thép đã tick (trống = tag tất cả).
            var ticked = _rsTypeChecks.Where(c => c.IsChecked == true).Select(c => (string)c.Tag);
            TagRebarSectionSettings.TagTypeNames = TagRebarSectionHandler.FormatTypeNames(ticked);
            TagRebarSectionSettings.Save();

            // Nếu đang có pick dở ở tab khác: huỷ trước rồi raise.
            if (DragTagLeaderEventHandler.IsBusy || MultiTagMoveHandler.IsBusy || TagObjectsHandler.IsBusy)
                CancelCurrentPick();
            _rebarSecEvent?.Raise();
        }

        /// <summary>Nhãn checkbox "Pin trục vuông góc" theo phương đang chọn.</summary>
        private static string MultiPinPerpLabel(bool axisZ)
        {
            return axisZ
                ? "Pin X (giữ nguyên vị trí ngang của từng tag)"
                : "Pin Z (giữ nguyên cao độ của từng tag)";
        }

        private void OnRunMultiClick(object sender, RoutedEventArgs e)
        {
            bool pinAngle = _chkPinAngle.IsChecked == true;

            // Không pin góc => cần góc hợp lệ.
            if (!pinAngle && !(TryParseDistance(_txtMultiAngle.Text, out double ang) && ang > 0 && ang < 180))
            {
                MessageBox.Show("Góc nghiêng không hợp lệ. Nhập số trong khoảng (0, 180).",
                    "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            DragTagLeaderSettings.MultiAxisZ = _rbAxisZ.IsChecked == true;
            DragTagLeaderSettings.MultiShiftMode = _rbMultiShift.IsChecked == true;
            DragTagLeaderSettings.MultiPinAngle = pinAngle;
            DragTagLeaderSettings.MultiPinZ = _chkPinZ.IsChecked == true;
            if (TryParseDistance(_txtMultiAngle.Text, out double a2) && a2 > 0 && a2 < 180)
                DragTagLeaderSettings.MultiAngle = a2;
            DragTagLeaderSettings.Save();

            // Nếu đang có pick (tab kia) đang chờ: gửi Esc huỷ trước rồi Raise.
            if (DragTagLeaderEventHandler.IsBusy || MultiTagMoveHandler.IsBusy)
                CancelCurrentPick();
            _multiEvent?.Raise();
        }

        private static bool TryParseDistance(string text, out double value)
        {
            if (double.TryParse(text, NumberStyles.Any, CultureInfo.CurrentCulture, out value))
                return true;
            return double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
        }
    }
}
