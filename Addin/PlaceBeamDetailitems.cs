using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

namespace ALADIN
{
    [Transaction(TransactionMode.Manual)]
    public class PlaceFramingSectionDetails : IExternalCommand
    {
        public Result Execute(
            ExternalCommandData commandData,
            ref string message,
            ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;
            View view = doc.ActiveView;

            if (!(view is ViewSection))
            {
                TaskDialog.Show("Error", "Run command in Section View.");
                return Result.Failed;
            }

            try
            {
                // ── 1. Pick dầm chính ─────────────────────────────────────
                IList<Reference> mainRefs = uidoc.Selection.PickObjects(
                    ObjectType.Element,
                    new BeamSelectionFilter(),
                    "Select main beam(s)");

                List<FamilyInstance> mainBeams =
                    mainRefs
                        .Select(x => doc.GetElement(x))
                        .OfType<FamilyInstance>()
                        .ToList();

                if (mainBeams.Count == 0)
                {
                    message = "No beam selected.";
                    return Result.Failed;
                }

                // ── 2. Lấy tất cả dầm trong model ────────────────────────
                List<FamilyInstance> allBeams =
                    new FilteredElementCollector(doc)
                        .OfCategory(BuiltInCategory.OST_StructuralFraming)
                        .WhereElementIsNotElementType()
                        .OfType<FamilyInstance>()
                        .ToList();

                // ── 3. Gọi SelectIntersectingBeams.BeamsIntersect ─────────
                HashSet<ElementId> mainBeamIds =
                    new HashSet<ElementId>(
                        mainBeams.Select(x => x.Id));

                List<FamilyInstance> intersectingBeams =
                    allBeams
                        .Where(b =>
                            !mainBeamIds.Contains(b.Id) &&
                            mainBeams.Any(mainBeam =>
                                SelectIntersectingBeams.BeamsIntersect(mainBeam, b)))
                        .ToList();

                if (intersectingBeams.Count == 0)
                {
                    TaskDialog.Show("Error", "No intersecting beams found.");
                    return Result.Failed;
                }

                List<BeamFamilyChoice> familyChoices =
                    intersectingBeams
                        .GroupBy(GetBeamFamilyName)
                        .OrderBy(x => x.Key)
                        .Select(x => new BeamFamilyChoice(x.Key, x.Count()))
                        .ToList();

                using (BeamFamilySelectionDialog dialog =
                    new BeamFamilySelectionDialog(familyChoices))
                {
                    if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
                        return Result.Cancelled;

                    HashSet<string> selectedFamilyNames =
                        new HashSet<string>(
                            dialog.SelectedFamilyNames,
                            StringComparer.OrdinalIgnoreCase);

                    intersectingBeams =
                        intersectingBeams
                            .Where(x => selectedFamilyNames.Contains(GetBeamFamilyName(x)))
                            .ToList();
                }

                if (intersectingBeams.Count == 0)
                {
                    TaskDialog.Show("Error", "No beam family selected.");
                    return Result.Cancelled;
                }

                // ── 4. Phần còn lại giữ nguyên từ tool gốc ───────────────
                string familyName = "FramingSection2D_Center";

                FamilySymbol detailSymbol =
                    new FilteredElementCollector(doc)
                    .OfClass(typeof(FamilySymbol))
                    .OfCategory(BuiltInCategory.OST_DetailComponents)
                    .Cast<FamilySymbol>()
                    .FirstOrDefault(x =>
                        x.Family.Name.Equals(
                            familyName,
                            StringComparison.OrdinalIgnoreCase));

                if (detailSymbol == null)
                {
                    TaskDialog.Show("Error", "Cannot find detail family: " + familyName);
                    return Result.Failed;
                }

                XYZ viewDir = view.ViewDirection.Normalize();

                int successCount = 0;

                using (Transaction trans = new Transaction(doc, "Place Framing Details"))
                {
                    trans.Start();

                    if (!detailSymbol.IsActive)
                        detailSymbol.Activate();

                    foreach (FamilyInstance framing in intersectingBeams)
                    {
                        try
                        {
                            if (framing.Category == null)
                                continue;

                            if (framing.Category.Id.IntegerValue != (int)BuiltInCategory.OST_StructuralFraming)
                                continue;

                            LocationCurve lc = framing.Location as LocationCurve;

                            if (lc == null)
                                continue;

                            Curve curve = lc.Curve;

                            XYZ p0 = curve.GetEndPoint(0);
                            XYZ p1 = curve.GetEndPoint(1);

                            XYZ beamDir = (p1 - p0).Normalize();

                            double dot = Math.Abs(beamDir.DotProduct(viewDir));

                            // Beam must be perpendicular to section plane
                            if (dot < 0.99)
                                continue;

                            XYZ center = (p0 + p1) * 0.5;

                            ElementType framingType = doc.GetElement(framing.GetTypeId()) as ElementType;

                            if (framingType == null)
                                continue;

                            double width = 0;
                            double height = 0;

                            Parameter bParam = framingType.LookupParameter("中央 梁幅");
                            Parameter hParam = framingType.LookupParameter("中央 梁せい");

                            if (bParam == null)
                                bParam = framingType.LookupParameter("Width");

                            if (hParam == null)
                                hParam = framingType.LookupParameter("Height");

                            if (bParam != null)
                                width = bParam.AsDouble();

                            if (hParam != null)
                                height = hParam.AsDouble();

                            if (width <= 0 || height <= 0)
                                continue;

                            FamilyInstance detail = doc.Create.NewFamilyInstance(center, detailSymbol, view);

                            Parameter pW = detail.LookupParameter("W");
                            Parameter pH = detail.LookupParameter("H");

                            if (pW != null && !pW.IsReadOnly)
                                pW.Set(width);

                            if (pH != null && !pH.IsReadOnly)
                                pH.Set(height);

                            successCount++;
                        }
                        catch
                        {
                            // skip bad beam
                        }
                    }

                    trans.Commit();
                }

                TaskDialog.Show("Done", $"Created {successCount} detail(s).");

                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                message = ex.ToString();
                return Result.Failed;
            }
        }

        private static string GetBeamFamilyName(
            FamilyInstance beam)
        {
            FamilySymbol symbol =
                beam.Symbol;

            if (symbol != null &&
                symbol.Family != null &&
                !string.IsNullOrWhiteSpace(symbol.Family.Name))
            {
                return symbol.Family.Name;
            }

            ElementType type =
                beam.Document.GetElement(beam.GetTypeId()) as ElementType;

            if (type != null &&
                !string.IsNullOrWhiteSpace(type.FamilyName))
            {
                return type.FamilyName;
            }

            return "<No Family>";
        }
    }

    internal class BeamFamilyChoice
    {
        public BeamFamilyChoice(
            string familyName,
            int beamCount)
        {
            FamilyName = familyName;
            BeamCount = beamCount;
        }

        public string FamilyName { get; private set; }

        public int BeamCount { get; private set; }

        public override string ToString()
        {
            return string.Format(
                "{0} ({1})",
                FamilyName,
                BeamCount);
        }
    }

    internal class BeamFamilySelectionDialog
        : System.Windows.Forms.Form
    {
        private readonly System.Windows.Forms.CheckedListBox _familyList;

        public BeamFamilySelectionDialog(
            IList<BeamFamilyChoice> familyChoices)
        {
            Text = "Select Beam Family";
            Width = 420;
            Height = 420;
            MinimizeBox = false;
            MaximizeBox = false;
            FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog;
            StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;

            System.Windows.Forms.Label label =
                new System.Windows.Forms.Label
                {
                    Text = "Select beam family to place detail items:",
                    Left = 12,
                    Top = 12,
                    Width = 380,
                    Height = 22
                };

            _familyList =
                new System.Windows.Forms.CheckedListBox
                {
                    Left = 12,
                    Top = 40,
                    Width = 380,
                    Height = 270,
                    CheckOnClick = true
                };

            foreach (BeamFamilyChoice choice in familyChoices)
            {
                _familyList.Items.Add(choice, true);
            }

            System.Windows.Forms.Button selectAllButton =
                new System.Windows.Forms.Button
                {
                    Text = "Select All",
                    Left = 12,
                    Top = 320,
                    Width = 90,
                    Height = 28
                };

            selectAllButton.Click += (sender, args) =>
            {
                for (int i = 0; i < _familyList.Items.Count; i++)
                    _familyList.SetItemChecked(i, true);
            };

            System.Windows.Forms.Button clearButton =
                new System.Windows.Forms.Button
                {
                    Text = "Clear",
                    Left = 108,
                    Top = 320,
                    Width = 90,
                    Height = 28
                };

            clearButton.Click += (sender, args) =>
            {
                for (int i = 0; i < _familyList.Items.Count; i++)
                    _familyList.SetItemChecked(i, false);
            };

            System.Windows.Forms.Button okButton =
                new System.Windows.Forms.Button
                {
                    Text = "OK",
                    Left = 220,
                    Top = 320,
                    Width = 80,
                    Height = 28,
                    DialogResult = System.Windows.Forms.DialogResult.OK
                };

            okButton.Click += (sender, args) =>
            {
                if (_familyList.CheckedItems.Count == 0)
                {
                    System.Windows.Forms.MessageBox.Show(
                        "Select at least one beam family.",
                        "ALADIN",
                        System.Windows.Forms.MessageBoxButtons.OK,
                        System.Windows.Forms.MessageBoxIcon.Warning);

                    DialogResult = System.Windows.Forms.DialogResult.None;
                }
            };

            System.Windows.Forms.Button cancelButton =
                new System.Windows.Forms.Button
                {
                    Text = "Cancel",
                    Left = 306,
                    Top = 320,
                    Width = 86,
                    Height = 28,
                    DialogResult = System.Windows.Forms.DialogResult.Cancel
                };

            AcceptButton = okButton;
            CancelButton = cancelButton;

            Controls.AddRange(
                new System.Windows.Forms.Control[]
                {
                    label,
                    _familyList,
                    selectAllButton,
                    clearButton,
                    okButton,
                    cancelButton
                });
        }

        public IList<string> SelectedFamilyNames
        {
            get
            {
                return _familyList.CheckedItems
                    .OfType<BeamFamilyChoice>()
                    .Select(x => x.FamilyName)
                    .ToList();
            }
        }
    }
}
