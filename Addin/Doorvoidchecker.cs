using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace ALADIN
{
    /// <summary>
    /// Logic tính toán lệch tâm Void/Cửa dùng CHUNG cho cả lần chạy lệnh đầu tiên
    /// (CheckDoorVoidCenterCommand) và cho nút "Cập nhật" trong bảng kết quả
    /// (DoorVoidCenterResultForm). Tách riêng ra đây để 2 nơi luôn cho kết quả nhất
    /// quán với cùng 1 công thức, và để nút "Cập nhật" có thể quét lại dữ liệu MỚI NHẤT
    /// từ document sau khi người dùng đã chỉnh sửa model.
    /// </summary>
    public static class DoorVoidChecker
    {
        // Sai số cho phép giữa tâm void và tâm cửa theo phương song song (mm).
        public const double ToleranceMm = 3.0;

        // Nới rộng bounding box của void một chút khi dò cửa gần đó.
        public const double BBoxPadFeet = 0.1; // ~30mm

        /// <summary>
        /// Quét lại toàn bộ void (theo các type đã chọn) + cửa trong view, đối chiếu và trả về
        /// danh sách các cặp bị lệch tâm quá sai số cho phép. Luôn đọc dữ liệu mới nhất tại
        /// thời điểm gọi (dùng được cả cho lần chạy đầu lẫn khi "Cập nhật").
        /// </summary>
        public static List<DoorVoidCheckResult> ComputeResults(
            Document doc,
            View view,
            ICollection<ElementId> selectedSymbolIds,
            out int skippedNoDoor)
        {
            skippedNoDoor = 0;
            var results = new List<DoorVoidCheckResult>();

            List<FamilyInstance> voidInstances = new FilteredElementCollector(doc, view.Id)
                .OfCategory(BuiltInCategory.OST_GenericModel)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Where(fi => selectedSymbolIds.Contains(fi.GetTypeId()))
                .ToList();

            if (voidInstances.Count == 0)
                return results;

            List<FamilyInstance> doorsInView = new FilteredElementCollector(doc, view.Id)
                .OfCategory(BuiltInCategory.OST_Doors)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .ToList();

            if (doorsInView.Count == 0)
            {
                skippedNoDoor = voidInstances.Count;
                return results;
            }

            double tolFeet = ToleranceMm / 304.8;

            foreach (FamilyInstance voidFi in voidInstances)
            {
                BoundingBoxXYZ voidBb = voidFi.get_BoundingBox(view) ?? voidFi.get_BoundingBox(null);
                if (voidBb == null) continue;

                FamilyInstance matchedDoor = FindOverlappingDoor(voidBb, doorsInView);
                if (matchedDoor == null) { skippedNoDoor++; continue; }

                XYZ doorCenter = GetInstanceCenter(matchedDoor);
                XYZ voidCenter = GetInstanceCenter(voidFi);
                if (doorCenter == null || voidCenter == null) continue;

                XYZ handDir = matchedDoor.HandOrientation;
                if (handDir == null || handDir.IsZeroLength()) continue;
                handDir = handDir.Normalize();

                XYZ delta = voidCenter - doorCenter;
                double offsetParallelFeet = delta.DotProduct(handDir);

                if (Math.Abs(offsetParallelFeet) > tolFeet)
                {
                    results.Add(new DoorVoidCheckResult
                    {
                        VoidInstance = voidFi,
                        DoorInstance = matchedDoor,
                        OffsetMm = offsetParallelFeet * 304.8
                    });
                }
            }

            return results;
        }

        private static FamilyInstance FindOverlappingDoor(BoundingBoxXYZ voidBb, List<FamilyInstance> doors)
        {
            XYZ pad = new XYZ(BBoxPadFeet, BBoxPadFeet, BBoxPadFeet);
            Outline paddedOutline = new Outline(voidBb.Min - pad, voidBb.Max + pad);
            XYZ voidCenter = (voidBb.Min + voidBb.Max) * 0.5;

            FamilyInstance best = null;
            double bestDist = double.MaxValue;

            foreach (FamilyInstance door in doors)
            {
                BoundingBoxXYZ doorBb = door.get_BoundingBox(null);
                if (doorBb == null) continue;

                Outline doorOutline = new Outline(doorBb.Min, doorBb.Max);
                if (!paddedOutline.Intersects(doorOutline, 0)) continue;

                XYZ doorCenter = (doorBb.Min + doorBb.Max) * 0.5;
                double d = doorCenter.DistanceTo(voidCenter);
                if (d < bestDist) { bestDist = d; best = door; }
            }
            return best;
        }

        private static XYZ GetInstanceCenter(FamilyInstance fi)
        {
            if (fi.Location is LocationPoint lp) return lp.Point;

            BoundingBoxXYZ bb = fi.get_BoundingBox(null);
            if (bb != null) return (bb.Min + bb.Max) * 0.5;

            return null;
        }
    }
}