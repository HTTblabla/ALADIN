using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Media;
using Transform = Autodesk.Revit.DB.Transform;

namespace ALADIN
{
    public static class vectorUtil
    {
        public static XYZ AdjustVectorDirection(XYZ vector)
        {
            const double TOLERANCE = 1e-6;

            if (Math.Abs(vector.Y) < TOLERANCE)
            {
                return XYZ.BasisX;
            }
            else if (Math.Abs(vector.X) < TOLERANCE)
            {
                return XYZ.BasisY;
            }

            return vector;
        }
        public static Plane GetXYPlane()
        {
            XYZ normal = new XYZ(0, 0, 1);
            XYZ origin = new XYZ(0, 0, 0);
            Plane xzPlane = Plane.CreateByNormalAndOrigin(normal, origin);
            return xzPlane;
        }
        public static Plane GetXZPlane()
        {
            XYZ normal = new XYZ(0, 1, 0);
            XYZ origin = new XYZ(0, 0, 0);
            Plane xzPlane = Plane.CreateByNormalAndOrigin(normal, origin);
            return xzPlane;
        }
        public static Plane GetYZPlane()
        {
            XYZ normal = new XYZ(1, 0, 0);
            XYZ origin = new XYZ(0, 0, 0);
            Plane yzPlane = Plane.CreateByNormalAndOrigin(normal, origin);

            return yzPlane;
        }
        public static bool IsVectorParallelToPlane(XYZ vector, XYZ planeNormal)
        {
            double dotProduct = vector.DotProduct(planeNormal);

            double tolerance = 1e-9;
            return Math.Abs(dotProduct) < tolerance;
        }
        public static bool IsParallel(XYZ firstVector, XYZ seconVector)
        {
            XYZ first = firstVector.Normalize();
            XYZ seccond = seconVector.Normalize();
            Double dot = first.DotProduct(seccond);
            return Math.Abs(dot).Equals(1);
        }
        public static bool IsPerdendicular(XYZ firstVector, XYZ seconVector)
        {
            XYZ first = firstVector.Normalize();
            XYZ seccond = seconVector.Normalize();
            Double dot = first.DotProduct(seccond);
            return dot.Equals(0);
        }
        public static bool IsOppositeDirection(XYZ firstVector, XYZ seconVector)
        {
            XYZ first = firstVector.Normalize();
            XYZ seccond = seconVector.Normalize();
            Double dot = first.DotProduct(seccond);
            return dot.Equals(-1);
        }
        public static bool IsSameDirection(XYZ firstVector, XYZ seconVector)
        {
            XYZ first = firstVector.Normalize();
            XYZ seccond = seconVector.Normalize();
            Double dot = first.DotProduct(seccond);
            return dot.Equals(1);
        }
        public static XYZ GetNormalVector(XYZ firstVector, XYZ seconVector)
        {
            XYZ first = firstVector.Normalize();
            XYZ seccond = seconVector.Normalize();
            return first.CrossProduct(seccond);
        }
        public static XYZ GetRelativePoint(XYZ startPnt, XYZ endPnt, double value)
        {
            XYZ vec = endPnt - startPnt;
            return startPnt + vec * value;
        }

    }

    public static class MyDimension
    {
        public static void AdjustDimension(Document doc, Dimension dimension, int index, double disMin, double scale, double direction)
        {
            double rateWH = 1.25;
            // Get the dimension type
            DimensionType dimType = dimension.DimensionType;

            // Get the text note type used by the dimension
            double textSize = dimType.get_Parameter(BuiltInParameter.TEXT_SIZE).AsDouble();
            double textWidthFactor = dimType.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE).AsDouble();

            double offset = rateWH * textSize * textWidthFactor * scale;

            //Hide dimleader
            dimension.get_Parameter(BuiltInParameter.DIM_LEADER).Set(0);

            Line line = dimension.Curve as Line;
            XYZ dir = line.Direction;

            // Get dimension segments
            DimensionSegmentArray segments = dimension.Segments;

            if (segments.Size > 0)
            {
                // Move segment 1 text (Right 150mm)
                DimensionSegment segment = segments.get_Item(index);
                double value = (double)segment.Value / 2;

                if (value < disMin)
                {
                    segment.TextPosition = segment.Origin + direction * (dir.Normalize() * (offset + value)); // Move text
                }
            }
            else
            {
                double value = (double)dimension.Value / 2;
                if (value < disMin)
                {
                    dimension.TextPosition = dimension.Origin + direction * (dir.Normalize() * (offset + value)); // Move text
                }
            }

        }
        public static bool TwoSegmentsValuesEqual(Dimension dimension)
        {
            if (dimension.Segments != null && dimension.Segments.Size == 2)
            {
                double value1 = (double)dimension.Segments.get_Item(0).Value;
                double value2 = (double)dimension.Segments.get_Item(1).Value;

                return Math.Abs(value1 - value2) < 0.001;
            }
            return false;
        }
    }

    public static class MyGeometry
    {
        public static Reference GetRefWallCore(Document doc, Wall wall)
        {
            Reference coreRef = null;

            // Get wall faces
            IList<Reference> innerFaces = HostObjectUtils.GetSideFaces(wall, ShellLayerType.Interior);
            IList<Reference> outerFaces = HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior);

            Reference innerFace = innerFaces[0];
            Reference outerFace = outerFaces[0];

            // Get wall core center reference
            string wallId = wall.UniqueId;
            string stableRep = innerFace.ConvertToStableRepresentation(doc);
            int layerIndex = int.Parse(stableRep.Split(':')[1]);
            string coreRefStr = $"{wallId}:{-9999}:{layerIndex - 1}";

            coreRef = Reference.ParseFromStableRepresentation(doc, coreRefStr);

            return coreRef;
        }
        public static List<Autodesk.Revit.DB.Grid> GetGridsParallelToVector(Document doc, List<Autodesk.Revit.DB.Grid> grids, XYZ vector, double tolerance = 1e-6)
        {
            XYZ normalizedVector = vector.Normalize();

            // Collect all grids
            FilteredElementCollector collector = new FilteredElementCollector(doc);
            //List<Autodesk.Revit.DB.Grid> grids = collector.OfClass(typeof(Autodesk.Revit.DB.Grid)).Cast<Autodesk.Revit.DB.Grid>().ToList();

            // Filter grids that are parallel to the given vector
            List<Autodesk.Revit.DB.Grid> parallelGrids = grids
                .Where(grid =>
                {
                    Curve gridCurve = grid.Curve;
                    if (gridCurve == null) return false;

                    XYZ gridDirection = (gridCurve as Line)?.Direction.Normalize();
                    if (gridDirection == null) return false;

                    // Check if the dot product is close to ±1 (parallel vectors)
                    double dotProduct = gridDirection.DotProduct(normalizedVector);
                    return (1 - System.Math.Abs(dotProduct)) < tolerance;
                })
                .ToList();

            return parallelGrids;
        }
        public static List<Autodesk.Revit.DB.Grid> GetIntersectingGrids(Document doc, Element e)
        {
            List<Autodesk.Revit.DB.Grid> intersectingGrids = new List<Autodesk.Revit.DB.Grid>();

            BoundingBoxXYZ eBB = e.get_BoundingBox(null);

            XYZ columnMin = eBB.Min;
            XYZ columnMax = eBB.Max;

            // Create a vertical projection of the column in 2D (ignore Z)
            Line columnProjection = Line.CreateBound(
                new XYZ(columnMin.X, columnMin.Y, 0),
                new XYZ(columnMax.X, columnMax.Y, 0)
            );

            // Get all Grid elements
            FilteredElementCollector gridCollector = new FilteredElementCollector(doc)
                .OfClass(typeof(Autodesk.Revit.DB.Grid));


            foreach (Autodesk.Revit.DB.Grid grid in gridCollector.Cast<Autodesk.Revit.DB.Grid>())
            {
                Curve gridCurve = grid.Curve;

                // Check intersection between the grid curve and the column projection
                IntersectionResultArray results;
                SetComparisonResult result = gridCurve.Intersect(columnProjection, out results);

                if (result != SetComparisonResult.Disjoint)
                {
                    intersectingGrids.Add(grid);
                }
            }

            return intersectingGrids;
        }
        private const double TOLERANCE = 0.0001;
        public static List<Autodesk.Revit.DB.Grid> GridsX(Document doc, List<Autodesk.Revit.DB.Grid> grids)
        {
            List<Autodesk.Revit.DB.Grid> gridsX = new List<Autodesk.Revit.DB.Grid>();
            foreach (Autodesk.Revit.DB.Grid grid in grids)
            {
                if (grid != null)
                {
                    Line gridLine = grid.Curve as Line;
                    try
                    {
                        XYZ direction = gridLine.Direction.Normalize();
                        if (Math.Abs(direction.Y) < TOLERANCE)
                        {
                            gridsX.Add(grid);
                        }
                    }
                    catch { continue; }
                }


            }
            return gridsX;
        }

        public static List<Autodesk.Revit.DB.Grid> GridsY(Document doc, List<Autodesk.Revit.DB.Grid> grids)
        {
            List<Autodesk.Revit.DB.Grid> gridsY = new List<Autodesk.Revit.DB.Grid>();
            foreach (Autodesk.Revit.DB.Grid grid in grids)
            {
                if (grid != null)
                {
                    Line gridLine = grid.Curve as Line;
                    try
                    {
                        XYZ direction = gridLine.Direction.Normalize();
                        if (Math.Abs(direction.X) < TOLERANCE)
                        {
                            gridsY.Add(grid);
                        }

                    }
                    catch { continue; }
                }


            }
            return gridsY;
        }


        //public static Line ExtendLine(Line originalLine, double extensionLength)
        //{
        //    // Convert extensionLength from mm to Revit internal units (feet)
        //    double extensionLengthFeet = Util.toFeet(extensionLength);

        //    // Get the start and end points of the original line
        //    XYZ startPoint = originalLine.GetEndPoint(0);
        //    XYZ endPoint = originalLine.GetEndPoint(1);

        //    // Calculate the direction of the line
        //    XYZ direction = (endPoint - startPoint).Normalize();

        //    // Extend both ends of the line
        //    XYZ newStartPoint = startPoint - direction * extensionLengthFeet;
        //    XYZ newEndPoint = endPoint + direction * extensionLengthFeet;

        //    // Create and return the extended line
        //    return Line.CreateBound(newStartPoint, newEndPoint);
        //}
        public static List<Line> CenterLinesOfLines(List<Line> lstLine, double wMax, double lMin)
        {
            List<Line> centerLines = new List<Line>();

            // Remove Short Lines
            List<Line> filteredLines = new List<Line>();
            foreach (Line line in lstLine)
            {
                if (line.Length >= lMin)
                {
                    filteredLines.Add(line);
                }
            }
            // Generate Center Lines
            while (filteredLines.Count > 0)
            {
                Line line1 = filteredLines[0];

                filteredLines.RemoveAt(0);

                XYZ midPoint1 = line1.Evaluate(0.5, true);
                XYZ sPoint1 = line1.Evaluate(0, true);
                XYZ ePoint1 = line1.Evaluate(1, true);

                for (int i = filteredLines.Count - 1; i >= 0; i--)
                {
                    Line line2 = filteredLines[i];

                    //XYZ midPoint2 = line2.Evaluate(0.5, true);
                    XYZ closestPoint = line2.Project(midPoint1).XYZPoint;


                    // Check if midpoints are within maximum allowable distance
                    if ((midPoint1.DistanceTo(closestPoint) <= wMax) && IsParallel(line1.Direction, line2.Direction))
                    {
                        XYZ direction = (closestPoint - midPoint1);
                        Autodesk.Revit.DB.Transform translation = Autodesk.Revit.DB.Transform.CreateTranslation(direction / 2);
                        Line centerLine = Line.CreateBound(translation.OfPoint(sPoint1), translation.OfPoint(ePoint1));
                        centerLines.Add(centerLine);

                        filteredLines.RemoveAt(i);
                    }
                }
            }

            return centerLines;
        }






        private static bool IsParallel(XYZ vector1, XYZ vector2)
        {
            return vector1.IsAlmostEqualTo(vector2) || vector1.IsAlmostEqualTo(-vector2);
        }

        private static Line TranslateLine(Line line, XYZ translation)
        {
            XYZ start = line.GetEndPoint(0) + translation;
            XYZ end = line.GetEndPoint(1) + translation;
            return Line.CreateBound(start, end);
        }
        public static FilledRegion CreateFilledRegion(Document doc, Autodesk.Revit.DB.View view, double width, double height, double i, double xOffset)
        {
            // 1️⃣ Get the first available FilledRegionType
            FilledRegionType filledRegionType = new FilteredElementCollector(doc)
                .OfClass(typeof(FilledRegionType))
                .Cast<FilledRegionType>()
                .FirstOrDefault();

            // 3️⃣ Define the four corner points of the rectangle (bottom-left, bottom-right, top-right, top-left)
            XYZ p1 = new XYZ(xOffset, height * i, 0);                   // Bottom-left
            XYZ p2 = new XYZ(width + xOffset, height * i, 0);               // Bottom-right
            XYZ p3 = new XYZ(width + xOffset, height * (i + 1) - 0.5, 0);          // Top-right
            XYZ p4 = new XYZ(xOffset, height * (i + 1) - 0.5, 0);              // Top-left

            // 4️⃣ Create boundary curves (rectangle boundary)
            CurveArray boundary = new CurveArray();
            boundary.Append(Line.CreateBound(p1, p2)); // Bottom edge
            boundary.Append(Line.CreateBound(p2, p3)); // Right edge
            boundary.Append(Line.CreateBound(p3, p4)); // Top edge
            boundary.Append(Line.CreateBound(p4, p1)); // Left edge

            // 5️⃣ Convert CurveArray to CurveLoop
            CurveLoop curveLoop = new CurveLoop();
            foreach (Curve curve in boundary)
            {
                curveLoop.Append(curve);
            }

            // 6️⃣ Create the filled region in the active view
            IList<CurveLoop> curveLoops = new List<CurveLoop> { curveLoop };
            FilledRegion filledRegion = FilledRegion.Create(doc, filledRegionType.Id, view.Id, curveLoops);


            return filledRegion;
        }



        public static XYZ GetFamilyInstanceLocationPoint(FamilyInstance familyInstance)
        {
            XYZ locPoint = null;
            Location location = familyInstance.Location;
            if (location is LocationPoint locationPoint)
            {
                locPoint = locationPoint.Point;
            }
            return locPoint;
        }
        public enum SpecialReferenceType
        {
            Left = 0,
            CenterLR = 1,
            Right = 2,
            Front = 3,
            CenterFB = 4,
            Back = 5,
            Bottom = 6,
            CenterElevation = 7,
            Top = 8
        }
        public static Reference GetSpecialFamilyReference(FamilyInstance inst, SpecialReferenceType refType)
        {
            Reference indexRef = null;
            int idx = (int)refType;
            if (inst != null)
            {
                Document dbDoc = inst.Document;
                Options geomOptions = dbDoc.Application.Create.NewGeometryOptions();
                if (geomOptions != null)
                {
                    geomOptions.ComputeReferences = true;
                    geomOptions.DetailLevel = ViewDetailLevel.Undefined;
                    geomOptions.IncludeNonVisibleObjects = true;
                }
                GeometryElement gElement = inst.get_Geometry(geomOptions);
                GeometryInstance gInst = gElement.First() as GeometryInstance;
                String sampleStableRef = null;
                if (gInst != null)
                {
                    GeometryElement gSymbol = gInst.GetSymbolGeometry();
                    if (gSymbol != null)
                    {
                        foreach (GeometryObject geomObj in gSymbol)
                        {
                            if (geomObj is Solid)
                            {
                                Solid solid = geomObj as Solid;
                                if (solid.Faces.Size > 0)
                                {
                                    Face face = solid.Faces.get_Item(0);
                                    sampleStableRef = face.Reference.ConvertToStableRepresentation(dbDoc);
                                    break;
                                }
                            }
                            else if (geomObj is Curve)
                            {
                                Curve curve = geomObj as Curve;
                                sampleStableRef = curve.Reference
                                  .ConvertToStableRepresentation(dbDoc);
                                break;
                            }
                            else if (geomObj is Autodesk.Revit.DB.Point)
                            {
                                Autodesk.Revit.DB.Point point = geomObj as Autodesk.Revit.DB.Point;
                                sampleStableRef = point.Reference.ConvertToStableRepresentation(dbDoc);
                                break;
                            }
                        }
                    }

                    if (sampleStableRef != null)
                    {
                        String[] refTokens = sampleStableRef.Split(new char[] { ':' });

                        String customStableRef = refTokens[0] + ":"
                                                  + refTokens[1] + ":" + refTokens[2] + ":"
                                                  + refTokens[3] + ":" + idx.ToString();

                        indexRef = Reference.ParseFromStableRepresentation(dbDoc, customStableRef);
                        GeometryObject geoObj = inst.GetGeometryObjectFromReference(indexRef);

                        if (geoObj != null)
                        {
                            String finalToken = "";
                            if (geoObj is Edge)
                            {
                                finalToken = ":LINEAR";
                            }
                            if (geoObj is Face)
                            {
                                finalToken = ":SURFACE";
                            }
                            customStableRef += finalToken;
                            indexRef = Reference
                              .ParseFromStableRepresentation(
                                dbDoc, customStableRef);
                        }
                        else
                        {
                            indexRef = null;
                        }
                    }
                }
                else
                {
                    throw new Exception("No Symbol Geometry found...");
                }
            }
            return indexRef;
        }

        public static bool IsPointOnXLine(XYZ point, Line xLine)
        {
            double tolerance = 1e-6;
            XYZ direction = (xLine.GetEndPoint(1) - xLine.GetEndPoint(0)).Normalize();
            XYZ linePoint = xLine.GetEndPoint(0);
            XYZ pointVector = point - linePoint;
            double projectionLength = pointVector.DotProduct(direction);
            XYZ projectedPoint = linePoint + direction * projectionLength;
            double distance = projectedPoint.DistanceTo(point);
            return distance <= tolerance;
        }
        public static Line GetCoreCenterOfWall(Wall wall)
        {
            Line coreCenterLine = null;
            // Get the WallType and CompoundStructure
            WallType wallType = wall.WallType;
            CompoundStructure compoundStructure = wallType.GetCompoundStructure();

            if (compoundStructure != null && compoundStructure.IsVerticallyCompound)
            {
                // Get core boundaries (core layer thickness offset from the wall centerline)
                double coreStartOffset = compoundStructure.GetOffsetForLocationLine(WallLocationLine.CoreCenterline);

                // Get the wall's location curve
                LocationCurve wallLocationCurve = wall.Location as LocationCurve;
                Curve curve = wallLocationCurve.Curve;

                // Offset the curve to the core centerline
                XYZ direction = (curve.GetEndPoint(1) - curve.GetEndPoint(0)).Normalize();
                XYZ coreCenterStart = curve.GetEndPoint(0) + direction * coreStartOffset;
                XYZ coreCenterEnd = curve.GetEndPoint(1) + direction * coreStartOffset;

                // Create a new curve at the core centerline
                coreCenterLine = Line.CreateBound(coreCenterStart, coreCenterEnd);

            }
            return coreCenterLine;
        }

        public static XYZ InterpolatePoint(XYZ pMin, XYZ pMax, XYZ pMini)
        {
            XYZ pnt = new XYZ();
            double xi1 = pMin.X + pMini.X * ((pMax.X - pMin.X) * 304.8) / 100;
            double yi1 = pMin.Y + pMini.Y * ((pMax.Y - pMin.Y) * 304.8) / 7.65;
            double zi1 = pMin.Z;

            pnt = new XYZ(xi1, yi1, zi1);

            return pnt;
        }
        public static XYZ InterpolatePointDW(XYZ pMin, XYZ pMax, XYZ pMini)
        {
            XYZ pnt = new XYZ();
            double xi1 = pMin.X + pMini.X * ((pMax.X - pMin.X) * 304.8) / 18.81;
            double yi1 = pMin.Y + pMini.Y * ((pMax.Y - pMin.Y) * 304.8) / 100;
            double zi1 = pMin.Z;

            pnt = new XYZ(xi1, yi1, zi1);

            return pnt;
        }
        public static XYZ PointToFeet(XYZ pointMM)
        {
            XYZ pnt = new XYZ(pointMM.X / 304.8, pointMM.Y / 304.8, pointMM.Z / 304.8);
            return pnt;
        }
        public static XYZ PointToMiliMet(XYZ pointMM)
        {
            XYZ pnt = new XYZ(pointMM.X * 304.8, pointMM.Y * 304.8, pointMM.Z * 304.8);
            return pnt;
        }

       





        //public static string GetCadTextDataValueRoomz(Document doc, ElementId viewId, ElementId textNoteTypeId, IList<CadTextData> cadTextDatas, XYZ p0, XYZ p1, double xOffset)
        //{
        //    string valueS = string.Empty;
        //    XYZ pText = new XYZ(p0.X, p1.Y, p0.Z);

        //    Line lNote = Line.CreateBound(p0, p1);
        //    List<CadTextData> cadTextDatasNote = MyGeometry.GetCadTextDataInPoints(cadTextDatas, p0, p1);
        //    List<CadTextData> cadTextDatasNoteSort = cadTextDatasNote.OrderBy(p => p.Location.Y).ToList();

        //    foreach (CadTextData cadTextDatai in cadTextDatasNoteSort)
        //    {
        //        string valuei = MySearch.TextIsContainFont(cadTextDatai.Value);
        //        valueS = valuei + "※" + valueS;
        //    }
        //    if (string.IsNullOrEmpty(valueS))
        //    {
        //        valueS = "-";
        //    }
        //    using (Transaction t = new Transaction(doc))
        //    {
        //        t.Start("Start");

        //        DetailCurve detailCurve = doc.Create.NewDetailCurve(doc.ActiveView, lNote);
        //        TextNote textNote = TextNote.Create(doc, viewId, pText, valueS, textNoteTypeId);

        //        t.Commit();
        //    }
        //    return valueS;
        //}







        




        public static bool PointIsInRectangle(XYZ point, XYZ min0, XYZ max0)
        {
            double minX;
            double minY;
            double minZ;
            double maxX;
            double maxY;
            double maxZ;

            if (min0.X < max0.X)
            {
                minX = min0.X;
                maxX = max0.X;
            }
            else
            {
                minX = max0.X;
                maxX = min0.X;
            }
            if (min0.Y < max0.Y)
            {
                minY = min0.Y;
                maxY = max0.Y;
            }
            else
            {
                minY = max0.Y;
                maxY = min0.Y;
            }

            if (min0.Z < max0.Z)
            {
                minZ = min0.Z;
                maxZ = max0.Z;
            }
            else
            {
                minZ = max0.Z;
                maxZ = min0.Z;
            }

            XYZ min = new XYZ(minX, minY, minZ);
            XYZ max = new XYZ(maxX, maxY, maxZ);

            return point.X >= min.X && point.X <= max.X &&
                   point.Y >= min.Y && point.Y <= max.Y &&
                   point.Z >= min.Z && point.Z <= max.Z;
        }
        public static List<Face> GetTopAndBottomFaces(Element element)
        {
            double tolerance = 0.0001;
            Options options = new Options();
            options.ComputeReferences = true;
            GeometryElement geomElement = element.get_Geometry(options);
            List<Face> faces = new List<Face>();

            Face topFace = null;
            Face bottomFace = null;
            foreach (GeometryObject geomObj in geomElement)
            {
                Solid solid = geomObj as Solid;
                if (solid != null)
                {
                    foreach (Face face in solid.Faces)
                    {
                        PlanarFace planarFace = face as PlanarFace;
                        if (planarFace != null)
                        {
                            XYZ normal = planarFace.FaceNormal;
                            if (Math.Abs(normal.Z - 1) < tolerance)
                            {
                                topFace = face;
                            }
                            else if (Math.Abs(normal.Z + 1) < tolerance)
                            {
                                bottomFace = face;
                            }
                        }
                    }
                }
            }
            faces.Add(topFace);
            faces.Add(bottomFace);

            return faces;
        }

        public static XYZ ProjectPointOntoLine(XYZ point, Line line)
        {
            XYZ lineDirection = line.Direction;
            XYZ linePoint = line.GetEndPoint(0);
            XYZ pointVector = point - linePoint;
            double projectionLength = pointVector.DotProduct(lineDirection);
            XYZ projectionPoint = linePoint + projectionLength * lineDirection;

            return projectionPoint;
        }
        public static XYZ GetMidpoint(XYZ point1, XYZ point2)
        {
            double x = (point1.X + point2.X) / 2;
            double y = (point1.Y + point2.Y) / 2;
            double z = (point1.Z + point2.Z) / 2;
            return new XYZ(x, y, z);
        }
        public static Line PointToVerticalLine(XYZ point, double distance)
        {
            XYZ p1 = new XYZ(point.X, point.Y, point.Z - distance);
            XYZ p2 = new XYZ(point.X, point.Y, point.Z + distance);

            return Line.CreateBound(p1, p2);
        }
        public static XYZ IntersectLineWithPlane(Line line, Plane plane)
        {
            XYZ planeNormal = plane.Normal;
            XYZ planePoint = plane.Origin;
            XYZ linePoint = line.GetEndPoint(0);
            XYZ lineDirection = line.Direction;
            double dotProduct = lineDirection.DotProduct(planeNormal);
            if (Math.Abs(dotProduct) < 1e-9)
            {
                return null;
            }
            double t = (planeNormal.DotProduct(planePoint - linePoint)) / dotProduct;
            XYZ intersection = linePoint + t * lineDirection;

            return intersection;
        }
        public static Plane PlanarFaceToPlane(PlanarFace planarFace)
        {
            XYZ normal = planarFace.FaceNormal;
            XYZ origin = planarFace.Origin;

            return Plane.CreateByNormalAndOrigin(normal, origin);
        }
        public static Line MoveLineWithVector(Line line, XYZ vector)
        {
            Autodesk.Revit.DB.Transform translationTransform = Transform.CreateTranslation(vector);
            Line lineOut = line.CreateTransformed(translationTransform) as Line;

            return lineOut;
        }
        public static Line ExtendLineBothSides(Line line, double length)
        {
            XYZ direction = line.Direction;
            XYZ startPoint = line.GetEndPoint(0);
            XYZ endPoint = line.GetEndPoint(1);

            XYZ newStartPoint = startPoint - direction * length;
            XYZ newEndPoint = endPoint + direction * length;

            Line lineOut = Line.CreateBound(newStartPoint, newEndPoint);

            return lineOut;
        }

        //public static Face CreatePlanarFaceFromLineAndVector(Document doc, Line line, XYZ vector)
        //{
        //    XYZ p10 = line.GetEndPoint(0);
        //    XYZ p11 = line.GetEndPoint(1);
        //    Line line1 = MoveLineWithVector(line, vector);
        //    XYZ p20 = line1.GetEndPoint(0);
        //    XYZ p21 = line1.GetEndPoint(1);
        //    List<Curve> boundary = new List<Curve>
        //    {
        //        Line.CreateBound(p10, p11),
        //        Line.CreateBound(p11, p21),
        //        Line.CreateBound(p21, p20),
        //        Line.CreateBound(p20, p10)
        //    };
        //    CurveLoop outerLoop = CurveLoop.Create(boundary);
        //    Face face = GeometryCreationUtilities.CreateFace(outerLoop);

        //    return face;
        //}

        //public static IList<Curve> GetIntersectionCurve(Document doc, Face face1, Face face2)
        //{
        //    IList<Curve> intersectionCurves = new List<Curve>();
        //    IList<Curve> curves = face1.ComputeIntersection(face2);

        //    if (curves != null)
        //    {
        //        foreach (Curve curve in curves)
        //        {
        //            intersectionCurves.Add(curve);
        //        }

        //        // For demonstration, show the number of intersection curves
        //        TaskDialog.Show("Info", $"Number of Intersection Curves: {intersectionCurves.Count}");
        //    }

        //    return intersectionCurves;
        //}

        //public static IList<Curve> GetIntersectionCurve(Document doc, Face face1, Face face2)
        //{
        //    // Get the intersection curve between two faces
        //    IList<Curve> intersectionCurves = new List<Curve>();

        //    // Convert faces to geometry options
        //    Options geomOptions = new Options
        //    {
        //        ComputeReferences = true,
        //        DetailLevel = ViewDetailLevel.Fine
        //    };

        //    // Get the geometry of both faces
        //    GeometryElement geomElement1 = face1.GetGeometryObjectFromReference(face1.GetReference());
        //    GeometryElement geomElement2 = face2.GetGeometryObjectFromReference(face2.GetReference());

        //    if (geomElement1 != null && geomElement2 != null)
        //    {
        //        foreach (GeometryObject obj1 in geomElement1)
        //        {
        //            Solid solid1 = obj1 as Solid;
        //            if (solid1 != null)
        //            {
        //                foreach (GeometryObject obj2 in geomElement2)
        //                {
        //                    Solid solid2 = obj2 as Solid;
        //                    if (solid2 != null)
        //                    {
        //                        foreach (Face face in solid1.Faces)
        //                        {
        //                            foreach (Face otherFace in solid2.Faces)
        //                            {
        //                                if (face.Id != otherFace.Id)
        //                                {
        //                                    IntersectionResultArray resultArray;
        //                                    if (face.Intersect(otherFace, out resultArray))
        //                                    {
        //                                        foreach (IntersectionResult result in resultArray)
        //                                        {
        //                                            Curve curve = result.Curve;
        //                                            intersectionCurves.Add(curve);
        //                                        }
        //                                    }
        //                                }
        //                            }
        //                        }
        //                    }
        //                }
        //            }
        //        }
        //    }

        //    return intersectionCurves;
        //}








    }
}