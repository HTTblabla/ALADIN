using System.Collections.Generic;

namespace ALADIN
{
    /// <summary>
    /// Loại thép: trên hoặc dưới
    /// </summary>
    public enum RebarPosition { Top, Bottom }

    /// <summary>
    /// Thông số đầu vào cho bài toán cắt thép
    /// </summary>
    public class RebarCutInput
    {
        /// <summary>Chiều dài tối đa 1 cây thép (đơn vị feet - Revit internal)</summary>
        public double MaxBarLength { get; set; }

        /// <summary>Chiều dài hook (mỗi đầu)</summary>
        public double HookLength { get; set; }

        /// <summary>Chiều dài nối chồng</summary>
        public double LapLength { get; set; }

        /// <summary>Thép trên hay dưới</summary>
        public RebarPosition Position { get; set; }

        /// <summary>Danh sách chiều dài các nhịp (feet), từ trái sang phải</summary>
        public List<double> SpanLengths { get; set; } = new List<double>();

        /// <summary>Tổng chiều dài thanh thép gốc (feet)</summary>
        public double TotalLength { get; set; }
    }

    /// <summary>
    /// 1 vùng cho phép cắt/nối
    /// </summary>
    public class AllowedZone
    {
        public double Start { get; set; }
        public double End { get; set; }
        public double Length => End - Start;

        public bool Contains(double x) => x >= Start && x <= End;

        /// <summary>Đoạn [a, b] có nằm hoàn toàn trong zone này không</summary>
        public bool ContainsSegment(double a, double b) => a >= Start && b <= End;

        public override string ToString() => $"[{Start:F3}, {End:F3}]";
    }

    /// <summary>
    /// Kết quả cắt 1 thanh thép
    /// </summary>
    public class RebarCutResult
    {
        /// <summary>Các điểm cắt trên thanh thép gốc (tọa độ dọc theo thanh, feet)</summary>
        public List<double> CutPoints { get; set; } = new List<double>();

        /// <summary>Chiều dài từng đoạn sau khi cắt</summary>
        public List<double> SegmentLengths { get; set; } = new List<double>();

        /// <summary>Số cây nguyên 14m</summary>
        public int FullBarCount { get; set; }

        /// <summary>Debug info</summary>
        public string DebugInfo { get; set; }

        public bool IsValid { get; set; }
    }
}
