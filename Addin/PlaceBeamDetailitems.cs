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
                Reference mainRef = uidoc.Selection.PickObject(
                    ObjectType.Element,
                    new BeamSelectionFilter(),
                    "Select main beam");

                FamilyInstance mainBeam =
                    doc.GetElement(mainRef) as FamilyInstance;

                if (mainBeam == null)
                {
                    message = "Selected element is not a beam.";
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
                ICollection<ElementId> selectedIds =
                    allBeams
                        .Where(b =>
                            b.Id != mainBeam.Id &&
                            SelectIntersectingBeams.BeamsIntersect(mainBeam, b))
                        .Select(b => b.Id)
                        .ToList();

                if (selectedIds.Count == 0)
                {
                    TaskDialog.Show("Error", "No intersecting beams found.");
                    return Result.Failed;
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

                    foreach (ElementId id in selectedIds)
                    {
                        try
                        {
                            Element elem = doc.GetElement(id);

                            if (elem.Category == null)
                                continue;

                            if (elem.Category.Id.IntegerValue != (int)BuiltInCategory.OST_StructuralFraming)
                                continue;

                            FamilyInstance framing = elem as FamilyInstance;

                            if (framing == null)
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
    }
}