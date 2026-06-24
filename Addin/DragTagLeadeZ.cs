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

                _window = new DragTagLeaderSettingsWindow(_externalEvent, _pickTplEvent);
                _pickTplHandler.Window = _window;   // để handler cập nhật nhãn ID sau khi chọn
                new System.Windows.Interop.WindowInteropHelper(_window)
                {
                    Owner = commandData.Application.MainWindowHandle
                };
                _window.Closed += (s, e) =>
                {
                    _externalEvent?.Dispose();
                    _pickTplEvent?.Dispose();
                    _externalEvent = null;
                    _pickTplEvent = null;
                    _handler = null;
                    _pickTplHandler = null;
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
                        // Pick điểm cho leader end. Esc => skipZ: GIỮ NGUYÊN leader end cũ.
                        skipZ = false;
                        XYZ zPickPt = null;
                        try
                        {
                            zPickPt = uidoc.Selection.PickPoint(
                                "Click vị trí leader end – Esc để GIỮ NGUYÊN leader end cũ");
                        }
                        catch (Autodesk.Revit.Exceptions.OperationCanceledException) { skipZ = true; }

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

                    // Pick-leader-end: việc tắt/bật leader + dịch tag khi canh neo
                    // (Trái/Phải) có thể làm leader end lệch khỏi điểm đã pick. ĐẶT
                    // LẠI leader end đúng điểm pick SAU khi canh neo xong.
                    if (exactLeaderEnd != null && !skipZ)
                    {
                        foreach (var rf in taggedRefs)
                        {
                            try { tag.SetLeaderEnd(rf, exactLeaderEnd); }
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
                        case "LeaderOnLeft": LeaderOnLeft = v == "1"; break;
                        case "AngleAuto": AngleAuto = v == "1"; break;
                        case "FixedXPickLeaderEnd": FixedXPickLeaderEnd = v == "1"; break;
                        case "TagZByPick": TagZByPick = v == "1"; break;
                        case "CheckTagPosition": CheckTagPosition = v == "1"; break;
                        case "UseTemplate": UseTemplate = v == "1"; break;
                        case "TemplateCopyX": TemplateCopyX = v == "1"; break;
                        case "TemplateCopyZ": TemplateCopyZ = v == "1"; break;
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
                    "LeaderMode=" + LeaderMode.ToString(),
                    "LeaderOnLeft=" + (LeaderOnLeft ? "1" : "0"),
                    "AngleAuto=" + (AngleAuto ? "1" : "0"),
                    "FixedXPickLeaderEnd=" + (FixedXPickLeaderEnd ? "1" : "0"),
                    "TagZByPick=" + (TagZByPick ? "1" : "0"),
                    "CheckTagPosition=" + (CheckTagPosition ? "1" : "0"),
                    "UseTemplate=" + (UseTemplate ? "1" : "0"),
                    "TemplateCopyX=" + (TemplateCopyX ? "1" : "0"),
                    "TemplateCopyZ=" + (TemplateCopyZ ? "1" : "0"),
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

        private readonly ExternalEvent _externalEvent;
        private readonly ExternalEvent _pickTplEvent;
        private readonly RadioButton _rbModeManual;
        private readonly RadioButton _rbModeFixed;
        private readonly Border _manualBorder;
        private readonly Border _fixedBorder;
        private readonly RadioButton _rbZ;
        private readonly RadioButton _rbX;
        private readonly RadioButton _rbBoth;
        private readonly TextBox _txtDist;
        private readonly RadioButton _rbLeft;
        private readonly RadioButton _rbRight;
        private readonly RadioButton _rbPickTag;
        private readonly RadioButton _rbPickLeaderEnd;
        private readonly RadioButton _rbTagZPick;
        private readonly RadioButton _rbTagZFixed;
        private readonly TextBox _txtTagZ;
        private readonly RadioButton _rbAnchorLeft;
        private readonly RadioButton _rbAnchorRight;
        private readonly TextBox _txtAngle;
        private readonly CheckBox _chkAuto;
        private readonly CheckBox _chkCheckPos;
        private readonly CheckBox _chkUseTemplate;
        private readonly CheckBox _chkCopyTplX;
        private readonly CheckBox _chkCopyTplZ;
        private readonly Button _btnSelectTpl;
        private readonly TextBlock _lblTemplate;

        /// <summary>true = chế độ manual (pick leader end + tag); false = khoảng cách X cố định.</summary>
        public bool ManualMode { get; private set; }

        /// <summary>Cách đổi leader end ở chế độ manual.</summary>
        public LeaderEndMode LeaderMode { get; private set; }

        /// <summary>Khoảng cách X (đơn vị project) từ tag tới leader end.</summary>
        public double FixedXDistance { get; private set; }

        /// <summary>true = leader end nằm bên trái tag; false = bên phải.</summary>
        public bool LeaderOnLeft { get; private set; }

        /// <summary>Điểm neo khi đặt tag theo điểm pick (Giữa/Trái/Phải).</summary>
        public TagAnchor TagAnchorMode { get; private set; }

        /// <summary>Góc nghiêng (độ) của đoạn leader end → elbow so với phương ngang. 90 = thẳng đứng.</summary>
        public double AngleDegrees { get; private set; } = 90.0;

        /// <summary>Cảnh báo khi leader end nằm ngoài đối tượng được tag.</summary>
        public bool CheckTagPosition { get; private set; }

        public DragTagLeaderSettingsWindow(ExternalEvent externalEvent, ExternalEvent pickTplEvent)
        {
            _externalEvent = externalEvent;
            _pickTplEvent = pickTplEvent;
            DragTagLeaderSettings.Load();

            Title = "Adjust Tag";
            Width = 430;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            // Owner là HWND (Revit) nên dùng CenterScreen thay vì CenterOwner.
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            var root = new StackPanel { Margin = new Thickness(16) };

            // ===== Hai chế độ CÙNG CẤP (chọn 1 trong 2 bằng radio header) =====

            // ----- Chế độ 1: Di chuyển Leader End -----
            var manualPanel = new StackPanel();
            _rbModeManual = new RadioButton
            {
                Content = "Di chuyển Leader End",
                GroupName = "Mode",
                FontWeight = FontWeights.Bold,
                FontSize = 13,
                IsChecked = DragTagLeaderSettings.ManualMode,
                Margin = new Thickness(0, 0, 0, 8)
            };
            _rbModeManual.Checked += (s, e) => UpdateEnabledState();
            _rbModeManual.Unchecked += (s, e) => UpdateEnabledState();
            manualPanel.Children.Add(_rbModeManual);

            _rbZ = new RadioButton
            {
                Content = "Chỉ đổi cao độ (Z) — giữ X gốc",
                GroupName = "LeaderMode",
                IsChecked = DragTagLeaderSettings.LeaderMode == LeaderEndMode.ChangeZ,
                Margin = new Thickness(18, 0, 0, 4)
            };
            _rbX = new RadioButton
            {
                Content = "Chỉ đổi X — giữ Z gốc",
                GroupName = "LeaderMode",
                IsChecked = DragTagLeaderSettings.LeaderMode == LeaderEndMode.ChangeX,
                Margin = new Thickness(18, 0, 0, 4)
            };
            _rbBoth = new RadioButton
            {
                Content = "Đổi cả X và Z theo điểm pick",
                GroupName = "LeaderMode",
                IsChecked = DragTagLeaderSettings.LeaderMode == LeaderEndMode.ChangeBoth,
                Margin = new Thickness(18, 0, 0, 0)
            };
            manualPanel.Children.Add(_rbZ);
            manualPanel.Children.Add(_rbX);
            manualPanel.Children.Add(_rbBoth);
            _manualBorder = WrapSection(manualPanel);
            root.Children.Add(_manualBorder);

            // ----- Chế độ 2: Khoảng cách X cố định (cùng cấp với chế độ 1) -----
            var fixedPanel = new StackPanel();
            _rbModeFixed = new RadioButton
            {
                Content = "Khoảng cách X cố định (chỉ pick vị trí tag)",
                GroupName = "Mode",
                FontWeight = FontWeights.Bold,
                FontSize = 13,
                IsChecked = !DragTagLeaderSettings.ManualMode,
                Margin = new Thickness(0, 0, 0, 8)
            };
            _rbModeFixed.Checked += (s, e) => UpdateEnabledState();
            _rbModeFixed.Unchecked += (s, e) => UpdateEnabledState();
            fixedPanel.Children.Add(_rbModeFixed);

            var distPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(18, 0, 0, 4)
            };
            distPanel.Children.Add(new TextBlock
            {
                Text = "Khoảng cách X:",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            _txtDist = new TextBox
            {
                Width = 100,
                Text = DragTagLeaderSettings.FixedXDistance.ToString(CultureInfo.InvariantCulture)
            };
            distPanel.Children.Add(_txtDist);
            fixedPanel.Children.Add(distPanel);

            var sidePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(18, 0, 0, 0)
            };
            sidePanel.Children.Add(new TextBlock
            {
                Text = "Leader end ở:",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            _rbLeft = new RadioButton
            {
                Content = "Trái",
                GroupName = "Side",
                IsChecked = DragTagLeaderSettings.LeaderOnLeft,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _rbRight = new RadioButton
            {
                Content = "Phải",
                GroupName = "Side",
                IsChecked = !DragTagLeaderSettings.LeaderOnLeft,
                VerticalAlignment = VerticalAlignment.Center
            };
            sidePanel.Children.Add(_rbLeft);
            sidePanel.Children.Add(_rbRight);
            fixedPanel.Children.Add(sidePanel);

            // Pick gì: vị trí tag (mặc định) hay vị trí leader end (tag tự đặt).
            var pickWhatPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(18, 6, 0, 0)
            };
            pickWhatPanel.Children.Add(new TextBlock
            {
                Text = "Pick:",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            _rbPickTag = new RadioButton
            {
                Content = "Vị trí tag",
                GroupName = "FxPick",
                IsChecked = !DragTagLeaderSettings.FixedXPickLeaderEnd,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _rbPickLeaderEnd = new RadioButton
            {
                Content = "Vị trí leader end (tag tự đặt)",
                GroupName = "FxPick",
                IsChecked = DragTagLeaderSettings.FixedXPickLeaderEnd,
                VerticalAlignment = VerticalAlignment.Center
            };
            _rbPickTag.Checked += (s, e) => UpdateEnabledState();
            _rbPickLeaderEnd.Checked += (s, e) => UpdateEnabledState();
            pickWhatPanel.Children.Add(_rbPickTag);
            pickWhatPanel.Children.Add(_rbPickLeaderEnd);
            fixedPanel.Children.Add(pickWhatPanel);

            // Z của tag (chỉ dùng khi pick vị trí leader end).
            var tagZPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(18, 4, 0, 0)
            };
            tagZPanel.Children.Add(new TextBlock
            {
                Text = "Z của tag:",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            _rbTagZPick = new RadioButton
            {
                Content = "Pick",
                GroupName = "TagZ",
                IsChecked = DragTagLeaderSettings.TagZByPick,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _rbTagZFixed = new RadioButton
            {
                Content = "Cố định",
                GroupName = "TagZ",
                IsChecked = !DragTagLeaderSettings.TagZByPick,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _txtTagZ = new TextBox
            {
                Width = 80,
                Text = DragTagLeaderSettings.FixedTagZ.ToString(CultureInfo.InvariantCulture),
                VerticalAlignment = VerticalAlignment.Center
            };
            _rbTagZPick.Checked += (s, e) => UpdateEnabledState();
            _rbTagZFixed.Checked += (s, e) => UpdateEnabledState();
            tagZPanel.Children.Add(_rbTagZPick);
            tagZPanel.Children.Add(_rbTagZFixed);
            tagZPanel.Children.Add(_txtTagZ);
            fixedPanel.Children.Add(tagZPanel);

            _fixedBorder = WrapSection(fixedPanel);
            root.Children.Add(_fixedBorder);

            // ===== Điểm neo khi đặt tag (áp dụng cho mọi chế độ) =====
            root.Children.Add(new TextBlock
            {
                Text = "Đặt tag theo điểm pick tại:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 6)
            });
            var anchorPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(8, 0, 0, 12)
            };
            var rbAnchorCenter = new RadioButton
            {
                Content = "Giữa",
                GroupName = "Anchor",
                IsChecked = DragTagLeaderSettings.TagAnchorMode == TagAnchor.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            _rbAnchorLeft = new RadioButton
            {
                Content = "Mép trái",
                GroupName = "Anchor",
                IsChecked = DragTagLeaderSettings.TagAnchorMode == TagAnchor.Left,
                Margin = new Thickness(0, 0, 12, 0)
            };
            _rbAnchorRight = new RadioButton
            {
                Content = "Mép phải",
                GroupName = "Anchor",
                IsChecked = DragTagLeaderSettings.TagAnchorMode == TagAnchor.Right
            };
            anchorPanel.Children.Add(rbAnchorCenter);
            anchorPanel.Children.Add(_rbAnchorLeft);
            anchorPanel.Children.Add(_rbAnchorRight);
            root.Children.Add(anchorPanel);

            // ===== Góc nghiêng leader =====
            var anglePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 12)
            };
            anglePanel.Children.Add(new TextBlock
            {
                Text = "Góc nghiêng leader (độ):",
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            _txtAngle = new TextBox
            {
                Width = 60,
                Text = DragTagLeaderSettings.AngleDegrees.ToString(CultureInfo.InvariantCulture)
            };
            anglePanel.Children.Add(_txtAngle);
            _chkAuto = new CheckBox
            {
                Content = "Auto (theo Kc.X)",
                IsChecked = DragTagLeaderSettings.AngleAuto,
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Bật: pick leader end (theo option) + pick tag; elbow đặt "
                        + "cách tag = Khoảng cách X rồi nối tới leader end (góc tự động)."
            };
            _chkAuto.Checked += (s, e) => UpdateEnabledState();
            _chkAuto.Unchecked += (s, e) => UpdateEnabledState();
            anglePanel.Children.Add(_chkAuto);
            root.Children.Add(anglePanel);

            // ===== Kiểm tra vị trí tag =====
            _chkCheckPos = new CheckBox
            {
                Content = "Cảnh báo khi leader end ra ngoài đối tượng",
                FontWeight = FontWeights.Bold,
                IsChecked = DragTagLeaderSettings.CheckTagPosition,
                Margin = new Thickness(0, 0, 0, 12)
            };
            root.Children.Add(_chkCheckPos);

            // ===== Tag mẫu (template) =====
            _chkUseTemplate = new CheckBox
            {
                Content = "Dùng tag mẫu (chuẩn)",
                FontWeight = FontWeights.Bold,
                IsChecked = DragTagLeaderSettings.UseTemplate,
                Margin = new Thickness(0, 0, 0, 6)
            };
            root.Children.Add(_chkUseTemplate);

            // Hàng chọn tag mẫu: nút Select + nhãn ID.
            var tplSelPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(18, 0, 0, 4)
            };
            _btnSelectTpl = new Button
            {
                Content = "Select tag mẫu",
                Width = 110,
                Margin = new Thickness(0, 0, 8, 0)
            };
            _btnSelectTpl.Click += OnSelectTemplateClick;
            _lblTemplate = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            tplSelPanel.Children.Add(_btnSelectTpl);
            tplSelPanel.Children.Add(_lblTemplate);
            root.Children.Add(tplSelPanel);

            var tplPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(18, 0, 0, 12)
            };
            tplPanel.Children.Add(new TextBlock
            {
                Text = "Copy theo mẫu:",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            });
            _chkCopyTplX = new CheckBox
            {
                Content = "X (vị trí ngang)",
                IsChecked = DragTagLeaderSettings.TemplateCopyX,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _chkCopyTplZ = new CheckBox
            {
                Content = "Z (cao độ)",
                IsChecked = DragTagLeaderSettings.TemplateCopyZ,
                VerticalAlignment = VerticalAlignment.Center
            };
            tplPanel.Children.Add(_chkCopyTplX);
            tplPanel.Children.Add(_chkCopyTplZ);
            root.Children.Add(tplPanel);

            // ===== Ghi chú =====
            root.Children.Add(new TextBlock
            {
                Text = "Bấm Run rồi pick liên tục. Esc ở bước pick điểm để GIỮ NGUYÊN; "
                     + "Esc khi chọn tag để KẾT THÚC.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 12)
            });

            // ===== Nút =====
            var btnPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var btnRun = new Button
            {
                Content = "Run",
                Width = 80,
                Margin = new Thickness(0, 0, 8, 0),
                IsDefault = true
            };
            var btnClose = new Button { Content = "Đóng", Width = 80 };
            btnRun.Click += OnRunClick;
            btnClose.Click += (s, e) => Close();
            btnPanel.Children.Add(btnRun);
            btnPanel.Children.Add(btnClose);
            root.Children.Add(btnPanel);

            // Live-apply: đổi BẤT KỲ control nào cũng cập nhật settings ngay; loop
            // đang chạy đọc lại mỗi tag nên áp dụng từ tag kế tiếp (khỏi bấm Run).
            RoutedEventHandler live = (s, e) => { UpdateEnabledState(); ApplyLive(); };
            _rbModeManual.Checked += live;
            _rbModeFixed.Checked += live;
            _rbZ.Checked += live; _rbX.Checked += live; _rbBoth.Checked += live;
            _rbLeft.Checked += live; _rbRight.Checked += live;
            _rbPickTag.Checked += live; _rbPickLeaderEnd.Checked += live;
            _rbTagZPick.Checked += live; _rbTagZFixed.Checked += live;
            rbAnchorCenter.Checked += live; _rbAnchorLeft.Checked += live; _rbAnchorRight.Checked += live;
            _chkAuto.Checked += live; _chkAuto.Unchecked += live;
            _chkCheckPos.Checked += live; _chkCheckPos.Unchecked += live;
            _chkUseTemplate.Checked += live; _chkUseTemplate.Unchecked += live;
            _chkCopyTplX.Checked += live; _chkCopyTplX.Unchecked += live;
            _chkCopyTplZ.Checked += live; _chkCopyTplZ.Unchecked += live;
            _txtDist.TextChanged += (s, e) => ApplyLive();
            _txtAngle.TextChanged += (s, e) => ApplyLive();
            _txtTagZ.TextChanged += (s, e) => ApplyLive();

            // Lưu ra file khi đóng cửa sổ (giữ lựa chọn cho lần sau).
            Closed += (s, e) => DragTagLeaderSettings.Save();

            Content = root;

            // Áp trạng thái bật/tắt + tô nền theo giá trị đã nạp (set IsChecked lúc
            // tạo control không kích hoạt sự kiện Checked/Unchecked).
            UpdateEnabledState();
            RefreshTemplateLabel();
        }

        /// <summary>Cập nhật nhãn hiển thị ID tag mẫu (gọi sau khi chọn xong).</summary>
        public void RefreshTemplateLabel()
        {
            long id = DragTagLeaderSettings.TemplateTagId;
            _lblTemplate.Text = id > 0 ? ("ID mẫu: " + id) : "Chưa chọn mẫu";
        }

        private void OnSelectTemplateClick(object sender, RoutedEventArgs e)
        {
            // Bật "dùng mẫu" rồi raise event chọn tag (PickObject cần API context).
            _chkUseTemplate.IsChecked = true;
            _pickTplEvent?.Raise();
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
            bool auto = _chkAuto.IsChecked == true;
            bool manual = _rbModeManual.IsChecked == true;

            // Auto => CẢ HAI vùng đều sáng & bật (pick leader end + dùng Khoảng cách X).
            bool manualActive = auto || manual;
            bool fixedActive = auto || !manual;

            _manualBorder.Background = manualActive ? ActiveBrush : InactiveBrush;
            _rbZ.IsEnabled = manualActive;
            _rbX.IsEnabled = manualActive;
            _rbBoth.IsEnabled = manualActive;

            _fixedBorder.Background = fixedActive ? ActiveBrush : InactiveBrush;
            _txtDist.IsEnabled = fixedActive;
            _rbLeft.IsEnabled = fixedActive;
            _rbRight.IsEnabled = fixedActive;

            // "Pick gì" + "Z của tag" chỉ áp dụng ở chế độ Khoảng cách X CỐ ĐỊNH
            // thuần (không Auto, không manual).
            bool fixedPure = !auto && !manual;
            _rbPickTag.IsEnabled = fixedPure;
            _rbPickLeaderEnd.IsEnabled = fixedPure;
            bool pickLE = _rbPickLeaderEnd.IsChecked == true;
            _rbTagZPick.IsEnabled = fixedPure && pickLE;
            _rbTagZFixed.IsEnabled = fixedPure && pickLE;
            _txtTagZ.IsEnabled = fixedPure && pickLE && (_rbTagZFixed.IsChecked == true);

            // Auto tự tính góc => khoá ô nhập góc.
            _txtAngle.IsEnabled = !auto;

            // Copy X/Z chỉ bật khi dùng tag mẫu.
            bool tpl = _chkUseTemplate.IsChecked == true;
            _chkCopyTplX.IsEnabled = tpl;
            _chkCopyTplZ.IsEnabled = tpl;
        }

        /// <summary>
        /// Ghi lựa chọn hiện tại vào settings (best-effort, KHÔNG popup) để loop
        /// đang chạy áp dụng NGAY ở tag kế tiếp — không cần bấm Run.
        /// </summary>
        private void ApplyLive()
        {
            DragTagLeaderSettings.ManualMode = _rbModeManual.IsChecked == true;
            DragTagLeaderSettings.AngleAuto = _chkAuto.IsChecked == true;

            if (_rbX.IsChecked == true) DragTagLeaderSettings.LeaderMode = LeaderEndMode.ChangeX;
            else if (_rbBoth.IsChecked == true) DragTagLeaderSettings.LeaderMode = LeaderEndMode.ChangeBoth;
            else DragTagLeaderSettings.LeaderMode = LeaderEndMode.ChangeZ;

            DragTagLeaderSettings.LeaderOnLeft = _rbLeft.IsChecked == true;
            DragTagLeaderSettings.CheckTagPosition = _chkCheckPos.IsChecked == true;
            DragTagLeaderSettings.FixedXPickLeaderEnd = _rbPickLeaderEnd.IsChecked == true;
            DragTagLeaderSettings.TagZByPick = _rbTagZPick.IsChecked == true;
            DragTagLeaderSettings.UseTemplate = _chkUseTemplate.IsChecked == true;
            DragTagLeaderSettings.TemplateCopyX = _chkCopyTplX.IsChecked == true;
            DragTagLeaderSettings.TemplateCopyZ = _chkCopyTplZ.IsChecked == true;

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
            ManualMode = _rbModeManual.IsChecked == true;
            bool auto = _chkAuto.IsChecked == true;

            if (_rbX.IsChecked == true) LeaderMode = LeaderEndMode.ChangeX;
            else if (_rbBoth.IsChecked == true) LeaderMode = LeaderEndMode.ChangeBoth;
            else LeaderMode = LeaderEndMode.ChangeZ;

            LeaderOnLeft = _rbLeft.IsChecked == true;
            CheckTagPosition = _chkCheckPos.IsChecked == true;

            if (_rbAnchorLeft.IsChecked == true) TagAnchorMode = TagAnchor.Left;
            else if (_rbAnchorRight.IsChecked == true) TagAnchorMode = TagAnchor.Right;
            else TagAnchorMode = TagAnchor.Center;

            // Khoảng cách X được dùng ở chế độ "Khoảng cách X cố định" VÀ ở Auto.
            bool needDist = auto || !ManualMode;
            bool distOk = TryParseDistance(_txtDist.Text, out double d) && d >= 0;
            if (needDist && !distOk)
            {
                MessageBox.Show("Khoảng cách X không hợp lệ. Nhập số ≥ 0.",
                    "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (distOk) FixedXDistance = d;

            // Góc chỉ cần hợp lệ khi KHÔNG bật Auto (Auto tự tính góc).
            bool angOk = TryParseDistance(_txtAngle.Text, out double ang) && ang > 0 && ang < 180;
            if (!auto && !angOk)
            {
                MessageBox.Show("Góc nghiêng không hợp lệ. Nhập số trong khoảng (0, 180).",
                    "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (angOk) AngleDegrees = ang;

            // Chế độ Khoảng cách X cố định: pick gì + Z của tag.
            bool pickLeaderEnd = _rbPickLeaderEnd.IsChecked == true;
            bool tagZByPick = _rbTagZPick.IsChecked == true;
            bool fixedPure = !auto && !ManualMode;
            bool tagZOk = TryParseDistance(_txtTagZ.Text, out double tz);
            if (fixedPure && pickLeaderEnd && !tagZByPick && !tagZOk)
            {
                MessageBox.Show("Cao độ Z của tag không hợp lệ.",
                    "Lỗi", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Ghi toàn bộ lựa chọn (dùng chung với live-apply) rồi lưu ra file.
            ApplyLive();
            DragTagLeaderSettings.Save();

            // Modeless: KHÔNG set DialogResult.
            //  - Nếu loop ĐANG chạy: chỉ vừa lưu settings ở trên là đủ — loop đọc
            //    lại mỗi tag nên áp dụng ngay từ tag kế tiếp; KHÔNG Raise nữa (tránh
            //    tự khởi động thêm 1 loop sau khi loop hiện tại kết thúc).
            //  - Nếu chưa chạy: Raise để handler bắt đầu vòng lặp pick.
            if (!DragTagLeaderEventHandler.IsBusy)
                _externalEvent?.Raise();
        }

        private static bool TryParseDistance(string text, out double value)
        {
            if (double.TryParse(text, NumberStyles.Any, CultureInfo.CurrentCulture, out value))
                return true;
            return double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
        }
    }
}
