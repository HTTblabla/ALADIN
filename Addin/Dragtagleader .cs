using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Linq;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class DragTagLeaderEndCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            try
            {
                // 1. Pick 1 tag
                Reference tagRef;
                try
                {
                    tagRef = uidoc.Selection.PickObject(ObjectType.Element,
                        new IndependentTagSelectionFilter(),
                        "Pick 1 Tag cần kéo leader");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }

                IndependentTag tag = doc.GetElement(tagRef.ElementId) as IndependentTag;
                if (tag == null)
                {
                    TaskDialog.Show("Lỗi", "Element pick được không phải IndependentTag.");
                    return Result.Failed;
                }

                // Lấy reference của object được tag — SetLeaderEnd cần reference
                // này (không phải reference của tag) để biết đang set leader
                // end cho QUAN HỆ tag→object nào (1 tag có thể tag nhiều object
                // từ Revit 2022, nên không thể chỉ set "leader end" chung).
                var taggedRefs = tag.GetTaggedReferences();
                if (taggedRefs == null || taggedRefs.Count == 0)
                {
                    TaskDialog.Show("Lỗi", "Tag này không có reference tới object nào (GetTaggedReferences rỗng).");
                    return Result.Failed;
                }
                Reference taggedRef = taggedRefs.First();

                // 2. Pick điểm muốn kéo leader end (đầu mũi tên chạm object) đến
                XYZ leaderEndPt;
                try
                {
                    leaderEndPt = uidoc.Selection.PickPoint("Click vị trí muốn đặt leader end (đầu chạm object) – Esc huỷ");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
                catch (Exception exPick)
                {
                    TaskDialog.Show("Exception (PickPoint)", exPick.ToString());
                    message = exPick.Message;
                    return Result.Failed;
                }

                // 2b. Pick điểm muốn đặt tag (TagHeadPosition – vị trí text/đầu
                // tag). PickPoint phải gọi trước khi mở transaction, nên tách
                // riêng bước pick này khỏi bước set ở dưới.
                XYZ tagHeadPt;
                try
                {
                    tagHeadPt = uidoc.Selection.PickPoint("Click vị trí muốn đặt Tag (đầu text) – Esc huỷ");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
                catch (Exception exPick)
                {
                    TaskDialog.Show("Exception (PickPoint Tag Head)", exPick.ToString());
                    message = exPick.Message;
                    return Result.Failed;
                }

                // 3. Set leader end + vị trí tag trong cùng 1 transaction
                using (var tx = new Transaction(doc, "Kéo Leader End + Vị trí Tag"))
                {
                    tx.Start();

                    if (!tag.HasLeader)
                        tag.HasLeader = true;

                    // Nếu leader end đang ở chế độ Attached (Revit tự tính vị
                    // trí theo hình học object, không cho set tay), phải ép về
                    // Free trước — nếu không SetLeaderEnd sẽ throw exception
                    // hoặc bị Revit bỏ qua không áp dụng.
                    try
                    {
                        if (tag.LeaderEndCondition != LeaderEndCondition.Free)
                            tag.LeaderEndCondition = LeaderEndCondition.Free;
                    }
                    catch (Exception exCond)
                    {
                        tx.RollBack();
                        TaskDialog.Show("Exception (LeaderEndCondition)", exCond.ToString());
                        message = exCond.Message;
                        return Result.Failed;
                    }

                    try
                    {
                        tag.SetLeaderEnd(taggedRef, leaderEndPt);
                    }
                    catch (Exception exSet)
                    {
                        tx.RollBack();
                        TaskDialog.Show("Exception (SetLeaderEnd)", exSet.ToString());
                        message = exSet.Message;
                        return Result.Failed;
                    }

                    // Đặt vị trí tag (text) — set TagHeadPosition sẽ di chuyển
                    // toàn bộ phần text/elbow theo điểm pick, leader end vừa
                    // set ở trên không bị ảnh hưởng (đã ở chế độ Free).
                    try
                    {
                        tag.TagHeadPosition = tagHeadPt;
                    }
                    catch (Exception exHead)
                    {
                        tx.RollBack();
                        TaskDialog.Show("Exception (TagHeadPosition)", exHead.ToString());
                        message = exHead.Message;
                        return Result.Failed;
                    }

                    // Ép leader gấp 90° tại elbow: đoạn LeaderEnd→Elbow đi
                    // DỌC theo view (cùng vị trí theo RightDirection với
                    // leader end THẬT), đoạn Elbow→TagHead đi NGANG theo view
                    // (cùng vị trí theo UpDirection với vị trí tag THẬT).
                    // Tính theo hệ trục của VIEW (RightDirection/UpDirection),
                    // không phải XYZ world, để đúng "ngang/dọc" như người
                    // dùng nhìn thấy trên màn hình kể cả khi view bị xoay
                    // hoặc là Section/Elevation.
                    //
                    // QUAN TRỌNG: không dùng leaderEndPt/tagHeadPt (điểm pick
                    // gốc) để tính elbow — sau khi SetLeaderEnd/TagHeadPosition,
                    // Revit có thể tự điều chỉnh vị trí thật (lệch khỏi điểm
                    // pick, do snap vào geometry, TagOrientation, alignment
                    // nội bộ...). Phải Regenerate() rồi đọc lại
                    // tag.TagHeadPosition và tag.GetLeaderEnd(taggedRef) để
                    // lấy toạ độ THẬT, nếu không elbow sẽ tính theo điểm sai
                    // và góc 90° bị lệch như quan sát thực tế.
                    //
                    // Set elbow SAU CÙNG (sau SetLeaderEnd + TagHeadPosition)
                    // vì Revit có thể tự tính lại elbow khi 2 thuộc tính kia
                    // thay đổi — set sau cùng để giá trị elbow không bị ghi
                    // đè lại.
                    try
                    {
                        doc.Regenerate();
                        XYZ actualLeaderEndPt = tag.GetLeaderEnd(taggedRef);

                        XYZ rightDir = view.RightDirection.Normalize();
                        XYZ upDir = view.UpDirection.Normalize();
                        XYZ viewDir = view.ViewDirection.Normalize();

                        // KHÔNG dùng TagHeadPosition trực tiếp, và KHÔNG dùng
                        // get_BoundingBox(view) khi tag đang CÓ leader — đã
                        // xác nhận qua debug: BB.Min trùng khít LeaderEnd.up,
                        // nghĩa là bounding box bị bao gồm CẢ đường leader,
                        // không chỉ riêng khung text, nên BB.mid sai (bị kéo
                        // xuống gần leader end).
                        //
                        // Cách lấy đúng: tạm tắt HasLeader (Revit lúc đó vẽ
                        // CHỈ khung text, không leader), đọc bounding box lúc
                        // này để có đúng box của riêng text, rồi bật lại
                        // HasLeader và set leader end/elbow như bình thường.
                        double upComponent;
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
                                upComponent = (upMin + upMax) * 0.5;
                            }
                            else
                            {
                                upComponent = tag.TagHeadPosition.DotProduct(upDir);
                            }
                        }
                        finally
                        {
                            // Luôn bật lại leader trước khi tiếp tục, bất kể
                            // có lỗi xảy ra trong khối try ở trên hay không.
                            tag.HasLeader = hadLeaderBefore;
                            if (!tag.HasLeader) tag.HasLeader = true;
                            doc.Regenerate();
                        }

                        double rightComponent = actualLeaderEndPt.DotProduct(rightDir);

                        // Phần còn lại (theo ViewDirection, tức "chiều sâu"
                        // của view) lấy từ leader end thật để elbow vẫn nằm
                        // đúng trên mặt phẳng view, không bị lệch ra ngoài.
                        double depthComponent = actualLeaderEndPt.DotProduct(viewDir);

                        XYZ elbow = rightDir * rightComponent
                                  + upDir * upComponent
                                  + viewDir * depthComponent;

                        tag.SetLeaderElbow(taggedRef, elbow);
                    }
                    catch (Exception exElbow)
                    {
                        tx.RollBack();
                        TaskDialog.Show("Exception (SetLeaderElbow)", exElbow.ToString());
                        message = exElbow.Message;
                        return Result.Failed;
                    }

                    tx.Commit();
                }

                // Debug: đọc lại giá trị THẬT sau khi commit (Commit() đã tự
                // regenerate ngầm, không cần gọi Regenerate() lại — và gọi ở
                // đây sẽ lỗi vì transaction đã đóng), để so sánh với elbow đã
                // tính, xác định Revit có giữ đúng elbow không hay tự điều
                // chỉnh lại.
                XYZ finalTagHead = tag.TagHeadPosition;
                XYZ finalLeaderEnd = tag.GetLeaderEnd(taggedRef);
                XYZ finalElbow = tag.GetLeaderElbow(taggedRef);
                BoundingBoxXYZ finalBb = tag.get_BoundingBox(view);

                XYZ rd = view.RightDirection.Normalize();
                XYZ ud = view.UpDirection.Normalize();

                string bbInfo = "BB(with leader): null";
                if (finalBb != null)
                {
                    double bbUpMin = finalBb.Min.DotProduct(ud) * 304.8;
                    double bbUpMax = finalBb.Max.DotProduct(ud) * 304.8;
                    double bbUpMid = (bbUpMin + bbUpMax) * 0.5;
                    bbInfo = $"BB(with leader): up min={bbUpMin:F1}mm, max={bbUpMax:F1}mm, mid={bbUpMid:F1}mm";
                }

                TaskDialog.Show("Debug Leader",
                    $"TagHead: right={finalTagHead.DotProduct(rd) * 304.8:F1}mm, up={finalTagHead.DotProduct(ud) * 304.8:F1}mm\n" +
                    $"LeaderEnd: right={finalLeaderEnd.DotProduct(rd) * 304.8:F1}mm, up={finalLeaderEnd.DotProduct(ud) * 304.8:F1}mm\n" +
                    $"Elbow: right={finalElbow.DotProduct(rd) * 304.8:F1}mm, up={finalElbow.DotProduct(ud) * 304.8:F1}mm\n" +
                    $"{bbInfo}\n" +
                    $"(BB ở trên lấy LÚC ĐÃ CÓ leader nên bị lẫn leader vào box,\n" +
                    $"chỉ để tham khảo — Elbow.up thực tế được tính từ box lúc\n" +
                    $"TẮT leader, nên có thể khác BB.mid hiển thị ở đây.\n" +
                    $"Hãy nhìn hình vẽ thực tế trên view để đánh giá đã 90° chưa.)");

                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
            catch (Exception ex)
            {
                message = ex.Message;
                TaskDialog.Show("Exception", ex.ToString());
                return Result.Failed;
            }
        }
    }

    public class IndependentTagSelectionFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem) => elem is IndependentTag;
        public bool AllowReference(Reference r, XYZ p) => false;
    }
}