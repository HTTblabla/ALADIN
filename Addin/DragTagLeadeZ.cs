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
    public class DragTagLeaderZOnlyCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            try
            {
                XYZ rightDir = view.RightDirection.Normalize();
                XYZ upDir = view.UpDirection.Normalize();
                XYZ viewDir = view.ViewDirection.Normalize();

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

                // Lấy TẤT CẢ reference được tag — tag có thể có nhiều leader
                // (nhiều đường chụm vào 1 tag, mỗi đường ứng với 1 reference
                // khác nhau trên đối tượng, ví dụ nhiều thanh thép trong 1
                // group). Mỗi reference sẽ được xử lý y như nhau.
                var taggedRefs = tag.GetTaggedReferences()?.ToList();
                if (taggedRefs == null || taggedRefs.Count == 0)
                {
                    TaskDialog.Show("Lỗi", "Tag này không có reference tới object nào (GetTaggedReferences rỗng).");
                    return Result.Failed;
                }

                // 2. Pick điểm — CHỈ lấy thành phần theo UpDirection của view
                // (đây là "Z" theo yêu cầu, không phải Z world thật). X (theo
                // RightDirection) và phần chiều sâu (theo ViewDirection) của
                // mỗi leader end vẫn giữ nguyên theo vị trí gốc của từng
                // reference — không đổi.
                XYZ zPickPt;
                try
                {
                    zPickPt = uidoc.Selection.PickPoint("Click vị trí để lấy cao độ (Z) cho leader end – Esc huỷ");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException) { return Result.Cancelled; }
                catch (Exception exPick)
                {
                    TaskDialog.Show("Exception (PickPoint Z)", exPick.ToString());
                    message = exPick.Message;
                    return Result.Failed;
                }
                double targetUp = zPickPt.DotProduct(upDir);

                // 2b. Pick điểm đặt Tag (TagHeadPosition)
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

                // 3. Set leader end (giữ X/Y gốc, đổi Z) + vị trí tag + elbow
                // 90° cho TỪNG reference, trong cùng 1 transaction.
                using (var tx = new Transaction(doc, "Kéo Leader (giữ X/Y, đổi Z) + Vị trí Tag"))
                {
                    tx.Start();

                    if (!tag.HasLeader)
                        tag.HasLeader = true;

                    // Lưu lại leader end GỐC của từng reference TRƯỚC khi sửa
                    // gì cả — cần làm điều này trước vì sau khi đổi
                    // LeaderEndCondition/SetLeaderEnd, giá trị gốc sẽ mất.
                    var originalLeaderEnds = new Dictionary<Reference, XYZ>();
                    foreach (var rf in taggedRefs)
                    {
                        XYZ orig;
                        try { orig = tag.GetLeaderEnd(rf); }
                        catch { continue; }
                        originalLeaderEnds[rf] = orig;
                    }

                    // Ép Free TRƯỚC, 1 LẦN DUY NHẤT cho toàn tag (đây là
                    // property chung cho cả tag, không theo từng reference
                    // trong version API đang dùng) — rồi Regenerate() để
                    // Revit CHỐT thật sự việc chuyển sang Free trước khi set
                    // từng leader end. Nếu không Regenerate ngay, SetLeaderEnd
                    // gọi ngay sau có thể vẫn bị Revit áp lại theo logic
                    // Attached cũ (đây chính là nguyên nhân leader không lên
                    // đúng 90° khi tag ban đầu là Attached).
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
                        message = exCond.Message;
                        return Result.Failed;
                    }

                    // Với mỗi reference: set lại leader end =
                    // (X/Y gốc giữ nguyên, Z đổi theo targetUp).
                    foreach (var rf in taggedRefs)
                    {
                        if (!originalLeaderEnds.TryGetValue(rf, out XYZ origEnd))
                            continue;

                        double origRight = origEnd.DotProduct(rightDir);
                        double origDepth = origEnd.DotProduct(viewDir);

                        XYZ newEnd = rightDir * origRight
                                   + upDir * targetUp
                                   + viewDir * origDepth;

                        try
                        {
                            tag.SetLeaderEnd(rf, newEnd);
                        }
                        catch (Exception exSet)
                        {
                            tx.RollBack();
                            TaskDialog.Show("Exception (SetLeaderEnd)", exSet.ToString());
                            message = exSet.Message;
                            return Result.Failed;
                        }
                    }

                    // Đặt vị trí tag (text)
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

                    doc.Regenerate();

                    // Lấy bounding box CHỈ riêng khung text (tạm tắt leader
                    // để box không bị lẫn đường leader vào, đã xác nhận qua
                    // debug ở command trước: get_BoundingBox khi đang có
                    // leader sẽ bị kéo dài tới tận leader end).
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
                    }
                    finally
                    {
                        tag.HasLeader = hadLeaderBefore;
                        if (!tag.HasLeader) tag.HasLeader = true;
                        doc.Regenerate();
                    }

                    // Set elbow 90° cho TỪNG reference: đoạn LeaderEnd→Elbow
                    // đi dọc (giữ right của leader end riêng từng ref), đoạn
                    // Elbow→TagHead đi ngang (up = tâm khung text, dùng chung
                    // cho mọi elbow vì chúng đều nối vào cùng 1 tag).
                    foreach (var rf in taggedRefs)
                    {
                        XYZ actualEnd;
                        try { actualEnd = tag.GetLeaderEnd(rf); }
                        catch { continue; }

                        double endRight = actualEnd.DotProduct(rightDir);
                        double endDepth = actualEnd.DotProduct(viewDir);

                        XYZ elbow = rightDir * endRight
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
                            message = exElbow.Message;
                            return Result.Failed;
                        }
                    }

                    tx.Commit();
                }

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
}