using System.Collections.Concurrent;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace ALADIN
{
    public enum AxisAlignmentMode
    {
        Scan,
        Fix
    }

    /// <summary>Một yêu cầu (job) gửi từ cửa sổ modeless xuống API context.</summary>
    public class AxisJob
    {
        public AxisAlignmentMode Mode { get; set; }
        public List<BuiltInCategory> Categories { get; set; } = new List<BuiltInCategory>();
        public int Decimals { get; set; } = 1;
        public double Step { get; set; }
        public List<AlignmentRow> FixRows { get; set; } = new List<AlignmentRow>();
    }

    /// <summary>
    /// Xử lý các thao tác cần API context (quét / fix) cho cửa sổ modeless qua ExternalEvent,
    /// đồng thời cầu nối sự kiện Idling để đồng bộ 2 chiều: lựa chọn trên model ⇄ cột Fix.
    /// </summary>
    public class AxisAlignmentHandler : IExternalEventHandler
    {
        private readonly ConcurrentQueue<AxisJob> _jobs = new ConcurrentQueue<AxisJob>();

        // Trục tham chiếu cố định cho cả phiên.
        public AxisRef? AxisX { get; set; }
        public AxisRef? AxisY { get; set; }

        // Cửa sổ để đẩy kết quả về (cập nhật trên UI thread qua Dispatcher).
        public AxisAlignmentWindow? Window { get; set; }

        public void Enqueue(AxisJob job) => _jobs.Enqueue(job);

        public void Execute(UIApplication app)
        {
            UIDocument uiDoc = app.ActiveUIDocument;

            if (uiDoc == null)
                return;

            Document doc = uiDoc.Document;

            while (_jobs.TryDequeue(out AxisJob? job))
            {
                if (job == null)
                    continue;

                switch (job.Mode)
                {
                    case AxisAlignmentMode.Scan:
                        {
                            List<AlignmentRow> found = RunScan(doc, job);
                            SelectRows(uiDoc, found);

                            AxisAlignmentWindow? window = Window;

                            if (window != null && window.IsLoaded)
                                window.OnScanDone(found);

                            break;
                        }

                    case AxisAlignmentMode.Fix:
                        {
                            int n = AxisAlignmentChecker.Fix(doc, job.FixRows);

                            uiDoc.RefreshActiveView();

                            List<AlignmentRow> afterFix = RunScan(doc, job);
                            SelectRows(uiDoc, afterFix);

                            AxisAlignmentWindow? window = Window;

                            if (window != null && window.IsLoaded)
                                window.OnFixDone(n, afterFix);

                            break;
                        }
                }
            }
        }

        /// <summary>
        /// Idling chạy trên main thread của Revit (cũng là UI thread của cửa sổ modeless):
        /// có thể đọc/ghi selection và chạm _rows trực tiếp, không cần Dispatcher.
        /// </summary>
        public void OnIdling(object sender, IdlingEventArgs e)
        {
            // Không gọi SetRaiseWithoutDelay để tránh ghim CPU; Idling mặc định đủ nhạy.
            if (Window == null || !Window.IsLoaded)
                return;

            if (sender is not UIApplication app)
                return;

            UIDocument uiDoc = app.ActiveUIDocument;
            if (uiDoc == null)
                return;

            Window.SyncSelection(uiDoc);
        }

        private List<AlignmentRow> RunScan(Document doc, AxisJob job)
        {
            if (AxisX == null || AxisY == null)
                return new List<AlignmentRow>();

            return AxisAlignmentChecker.Scan(
                doc, doc.ActiveView, job.Categories, AxisX, AxisY, job.Decimals, job.Step);
        }

        private static void SelectRows(UIDocument uiDoc, IEnumerable<AlignmentRow> rows)
        {
            var ids = new List<ElementId>();
            foreach (AlignmentRow r in rows)
            {
                if (r.Id != ElementId.InvalidElementId)
                    ids.Add(r.Id);
            }
            uiDoc.Selection.SetElementIds(ids);
        }

        public string GetName() => "ALADIN Axis Alignment Handler";
    }
}
