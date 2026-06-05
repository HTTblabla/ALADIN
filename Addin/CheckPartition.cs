//using Autodesk.Revit.Attributes;
//using Autodesk.Revit.DB;
//using Autodesk.Revit.UI;
//using Autodesk.Revit.UI.Selection;
//using System;
//using System.Collections.Generic;
//using System.Linq;
//using Autodesk.Revit.DB.Structure;
//namespace ALADIN
//{
//    [Transaction(TransactionMode.Manual)]
//    public class CheckPartition : IExternalCommand
//    { public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
//        {
//            UIApplication uiApp = commandData.Application;
//            UIDocument uiDoc = uiApp.ActiveUIDocument;
//            Document doc = uiDoc.Document;
//            try
//            {
//                FilteredElementCollector collector =
//            new FilteredElementCollector(doc, doc.ActiveView.Id).OfClass(typeof(Rebar));
//                HashSet<ElementId> groupIds = new HashSet<ElementId>();

//                foreach (Rebar rebar in collector)
//                {
//                    if (rebar.GroupId != ElementId.InvalidElementId)
//                    {
//                        groupIds.Add(rebar.GroupId);
//                    }
//                }
//                return Result.Succeeded;
//            }
//            catch
//        }
//    } }}