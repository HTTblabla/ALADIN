using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class CountRebarRowCommand : IExternalCommand
    {
        private const double GeometryTolerance = 0.00328084;
        private const string CountParameterName = "count";

        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uiDoc =
                commandData.Application.ActiveUIDocument;

            Document doc =
                uiDoc.Document;

            List<Rebar> rebars =
                CollectTargetRebars(doc, uiDoc);

            if (rebars.Count == 0)
            {
                TaskDialog.Show(
                    "ALADIN",
                    "Select rebar first.");

                return Result.Cancelled;
            }

            List<DiameterEntry> diameters =
                GetAvailableDiameters(doc, rebars);

            RebarRoleDialog dialog =
                new RebarRoleDialog(diameters);

            if (dialog.ShowDialog() !=
                System.Windows.Forms.DialogResult.OK)
            {
                return Result.Cancelled;
            }

            HashSet<string> exclude =
                dialog.ExcludeDiameterKeys;

            HashSet<string> support =
                dialog.SupportDiameterKeys;

            List<Rebar> mainBars =
                new List<Rebar>();

            List<Rebar> supportBars =
                new List<Rebar>();

            foreach (Rebar rb in rebars)
            {
                string key =
                    GetDiameterKey(rb);

                if (exclude.Contains(key))
                    continue;

                if (support.Contains(key))
                    supportBars.Add(rb);
                else
                    mainBars.Add(rb);
            }

            List<RebarDescriptor> mainDesc =
                BuildMainDescriptors(mainBars);

            Dictionary<string, int> mainCounts =
                mainDesc
                .GroupBy(x => x.RowKey)
                .ToDictionary(
                    g => g.Key,
                    g => g.Count());

            List<RebarDescriptor> supportDesc =
                BuildSupportDescriptors(supportBars);

            Dictionary<string, int> supportCounts =
                supportDesc
                .GroupBy(x => x.RowKey)
                .ToDictionary(
                    g => g.Key,
                    g => g.Count());

            using (Transaction t =
                new Transaction(doc, "ALADIN Count"))
            {
                t.Start();

                foreach (RebarDescriptor d in mainDesc)
                {
                    if (mainCounts.TryGetValue(
                        d.RowKey,
                        out int cnt))
                    {
                        TryWriteCount(
                            d.Rebar,
                            cnt);
                    }
                }

                foreach (RebarDescriptor d in supportDesc)
                {
                    if (supportCounts.TryGetValue(
                        d.RowKey,
                        out int cnt))
                    {
                        TryWriteCount(
                            d.Rebar,
                            cnt);
                    }
                }

                t.Commit();
            }

            TaskDialog.Show(
                "ALADIN",
                $"Main groups: {mainCounts.Count}\n" +
                $"Support groups: {supportCounts.Count}");

            return Result.Succeeded;
        }

        // ======================================================
        // MAIN
        // ======================================================

        private static List<RebarDescriptor>
            BuildMainDescriptors(
                IEnumerable<Rebar> rebars)
        {
            List<RebarDescriptor> list =
                new List<RebarDescriptor>();

            foreach (Rebar rb in rebars)
            {
                RebarDescriptor d =
                    TryCreateMainDescriptor(rb);

                if (d != null)
                    list.Add(d);
            }

            return list;
        }

        private static RebarDescriptor
            TryCreateMainDescriptor(
                Rebar rebar)
        {
            string number =
                GetRebarNumber(rebar);

            if (string.IsNullOrWhiteSpace(number))
                return null;

            IList<Curve> curves =
                rebar.GetCenterlineCurves(
                    false,
                    false,
                    false,
                    MultiplanarOption.IncludeAllMultiplanarCurves,
                    0);

            if (curves.Count == 0)
                return null;

            Curve mainCurve =
                curves
                .OrderByDescending(x =>
                    ProjectToPlan(
                        x.GetEndPoint(1) -
                        x.GetEndPoint(0))
                    .GetLength())
                .First();

            XYZ start =
                mainCurve.GetEndPoint(0);

            XYZ end =
                mainCurve.GetEndPoint(1);

            XYZ dir =
                ProjectToPlan(end - start);

            if (dir.GetLength() < GeometryTolerance)
                return null;

            dir = dir.Normalize();

            double span =
                ProjectToPlan(end)
                .DistanceTo(ProjectToPlan(start));

            string geo =
                BuildDirectionalGeometrySignature(
                    curves,
                    dir);

            string reverseGeo =
                BuildDirectionalGeometrySignature(
                    ReverseCurves(curves),
                    dir.Negate());

            string finalGeo =
                string.CompareOrdinal(
                    geo,
                    reverseGeo) < 0
                    ? geo
                    : reverseGeo;

            string rowKey =
                string.Join("|",
                    number,
                    Quantize(span),
                    finalGeo);

            return new RebarDescriptor(
                rebar,
                rowKey);
        }

        // ======================================================
        // SUPPORT
        // ======================================================

        private static List<RebarDescriptor>
            BuildSupportDescriptors(
                IEnumerable<Rebar> rebars)
        {
            List<RebarDescriptor> list =
                new List<RebarDescriptor>();

            foreach (Rebar rb in rebars)
            {
                RebarDescriptor d =
                    TryCreateSupportDescriptor(rb);

                if (d != null)
                    list.Add(d);
            }

            return list;
        }

        private static RebarDescriptor
            TryCreateSupportDescriptor(
                Rebar rebar)
        {
            string number =
                GetRebarNumber(rebar);

            if (string.IsNullOrWhiteSpace(number))
                return null;

            IList<Curve> curves =
                rebar.GetCenterlineCurves(
                    false,
                    false,
                    false,
                    MultiplanarOption.IncludeAllMultiplanarCurves,
                    0);

            if (curves.Count == 0)
                return null;

            string geo =
                BuildSupportGeometrySignature(curves);

            string rowKey =
                string.Join("|",
                    number,
                    geo);

            return new RebarDescriptor(
                rebar,
                rowKey);
        }

        // ======================================================
        // GEOMETRY
        // ======================================================

        private static string
            BuildDirectionalGeometrySignature(
                IEnumerable<Curve> curves,
                XYZ mainDir)
        {
            List<string> parts =
                new List<string>();

            foreach (Curve c in curves)
            {
                XYZ p0 =
                    c.GetEndPoint(0);

                XYZ p1 =
                    c.GetEndPoint(1);

                XYZ v =
                    ProjectToPlan(p1 - p0);

                double len =
                    v.GetLength();

                double sign = 0;

                if (len >= GeometryTolerance)
                {
                    XYZ n = v.Normalize();

                    sign =
                        n.DotProduct(mainDir);
                }

                parts.Add(
                    $"{c.GetType().Name}_" +
                    $"{Quantize(c.Length)}_" +
                    $"{Quantize(sign)}");
            }

            return string.Join(";", parts);
        }

        private static IList<Curve>
            ReverseCurves(
                IList<Curve> curves)
        {
            List<Curve> reversed =
                new List<Curve>();

            for (int i = curves.Count - 1;
                i >= 0;
                i--)
            {
                reversed.Add(
                    curves[i]
                    .CreateReversed());
            }

            return reversed;
        }

        private static string
            BuildSupportGeometrySignature(
                IEnumerable<Curve> curves)
        {
            List<string> parts =
                new List<string>();

            foreach (Curve c in curves)
            {
                parts.Add(
                    $"{c.GetType().Name}_" +
                    $"{Quantize(c.Length)}");
            }

            parts.Sort();

            return string.Join(";", parts);
        }

        // ======================================================
        // HELPERS
        // ======================================================

        private static XYZ ProjectToPlan(
            XYZ p)
        {
            return new XYZ(
                p.X,
                p.Y,
                0);
        }

        private static string Quantize(
            double v)
        {
            return Math.Round(
                v / GeometryTolerance)
                .ToString(
                    CultureInfo.InvariantCulture);
        }

        private static string
            GetRebarNumber(
                Rebar rb)
        {
            Parameter p =
                rb.get_Parameter(
                    BuiltInParameter.REBAR_NUMBER);

            if (p == null)
                return "";

            return p.AsString();
        }

        private static bool TryWriteCount(
            Rebar rb,
            int count)
        {
            Parameter p =
                rb.LookupParameter(
                    CountParameterName);

            if (p == null ||
                p.IsReadOnly)
                return false;

            if (p.StorageType ==
                StorageType.Integer)
            {
                return p.Set(count);
            }

            if (p.StorageType ==
                StorageType.String)
            {
                return p.Set(
                    count.ToString());
            }

            return false;
        }

        // ======================================================
        // COLLECTION
        // ======================================================

        private static List<Rebar>
            CollectTargetRebars(
                Document doc,
                UIDocument uiDoc)
        {
            List<Rebar> list =
                new List<Rebar>();

            foreach (ElementId id
                in uiDoc.Selection
                .GetElementIds())
            {
                Element e =
                    doc.GetElement(id);

                if (e is Rebar rb)
                {
                    list.Add(rb);
                }
            }

            return list;
        }

        // ======================================================
        // DIAMETER
        // ======================================================

        private static List<DiameterEntry>
            GetAvailableDiameters(
                Document doc,
                IEnumerable<Rebar> rebars)
        {
            Dictionary<string,
                DiameterEntry> map =
                new Dictionary<string,
                    DiameterEntry>();

            foreach (Rebar rb in rebars)
            {
                string key =
                    GetDiameterKey(rb);

                if (!map.ContainsKey(key))
                {
                    map[key] =
                        new DiameterEntry(
                            key,
                            key);
                }
            }

            return map.Values.ToList();
        }

        private static string
            GetDiameterKey(
                Rebar rb)
        {
            return rb.GetTypeId()
                .IntegerValue
                .ToString();
        }

        // ======================================================
        // INNER
        // ======================================================

        private class RebarDescriptor
        {
            public RebarDescriptor(
                Rebar rebar,
                string rowKey)
            {
                Rebar = rebar;
                RowKey = rowKey;
            }

            public Rebar Rebar { get; }

            public string RowKey { get; }
        }
    }

    // ==========================================================
    // DIAMETER ENTRY
    // ==========================================================

    public class DiameterEntry
    {
        public DiameterEntry(
            string key,
            string label)
        {
            Key = key;
            Label = label;
        }

        public string Key { get; }

        public string Label { get; }

        public override string ToString()
        {
            return Label;
        }
    }

    // ==========================================================
    // DIALOG
    // ==========================================================

    public class RebarRoleDialog :
        System.Windows.Forms.Form
    {
        private System.Windows.Forms.CheckedListBox
            _exclude;

        private System.Windows.Forms.CheckedListBox
            _support;

        public HashSet<string>
            ExcludeDiameterKeys
        { get; private set; }

        public HashSet<string>
            SupportDiameterKeys
        { get; private set; }

        public RebarRoleDialog(
            List<DiameterEntry> entries)
        {
            this.Width = 500;
            this.Height = 400;

            _exclude =
                new System.Windows.Forms.CheckedListBox
                {
                    Left = 10,
                    Top = 10,
                    Width = 200,
                    Height = 300
                };

            _support =
                new System.Windows.Forms.CheckedListBox
                {
                    Left = 240,
                    Top = 10,
                    Width = 200,
                    Height = 300
                };

            foreach (DiameterEntry e in entries)
            {
                _exclude.Items.Add(e);
                _support.Items.Add(e);
            }

            System.Windows.Forms.Button ok =
                new System.Windows.Forms.Button
                {
                    Text = "OK",
                    Left = 350,
                    Top = 320
                };

            ok.Click += OnOk;

            this.Controls.Add(_exclude);
            this.Controls.Add(_support);
            this.Controls.Add(ok);
        }

        private void OnOk(
            object sender,
            EventArgs e)
        {
            ExcludeDiameterKeys =
                new HashSet<string>();

            SupportDiameterKeys =
                new HashSet<string>();

            foreach (DiameterEntry d
                in _exclude.CheckedItems)
            {
                ExcludeDiameterKeys
                    .Add(d.Key);
            }

            foreach (DiameterEntry d
                in _support.CheckedItems)
            {
                SupportDiameterKeys
                    .Add(d.Key);
            }

            this.DialogResult =
                System.Windows.Forms.DialogResult.OK;

            this.Close();
        }
    }
}