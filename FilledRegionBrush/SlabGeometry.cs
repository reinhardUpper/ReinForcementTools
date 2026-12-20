using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace FilledRegionBrush
{
    // Compare the actual plan outlines at a common elevation. A one-foot extrusion
    // has the same numerical volume in ft³ as its footprint area in ft².
    internal sealed class SlabGeometry
    {
        public readonly List<Solid> Parts = new List<Solid>();
        public readonly double Thickness;
        readonly List<PlanarFace> faces = new List<PlanarFace>();
        readonly XYZ center;
        readonly List<XYZ> interior = new List<XYZ>();

        public SlabGeometry(Floor floor)
        {
            var bounds = floor.get_BoundingBox(null);
            foreach (var reference in HostObjectUtils.GetTopFaces(floor))
            {
                var face = floor.GetGeometryObjectFromReference(reference) as PlanarFace;
                if (face == null || Math.Abs(face.FaceNormal.Z - 1) > 1e-7)
                    throw new InvalidOperationException("Плита " + floor.Id + " имеет переменный уклон. Для этой команды нужна горизонтальная плита.");
                faces.Add(face);
                var slab = Footprint(face.GetEdgesAsCurveLoops());
                Parts.AddRange(SolidUtils.SplitVolumes(slab));
                var mesh = face.Triangulate();
                for (int i = 0; i < mesh.NumTriangles; i++)
                {
                    var triangle = mesh.get_Triangle(i);
                    interior.Add((triangle.get_Vertex(0) + triangle.get_Vertex(1) + triangle.get_Vertex(2))/3);
                }
            }
            if (Parts.Count == 0) throw new InvalidOperationException("Не найден верхний контур плиты " + floor.Id + ".");
            var thickness = floor.get_Parameter(BuiltInParameter.FLOOR_ATTR_THICKNESS_PARAM);
            Thickness = thickness != null && thickness.AsDouble() > 0 ? thickness.AsDouble() : bounds.Max.Z - bounds.Min.Z;
            center = Parts.Aggregate(XYZ.Zero,(sum,part) => sum + part.ComputeCentroid()*part.Volume) / Parts.Sum(p => p.Volume);
        }

        static Solid Footprint(IList<CurveLoop> loops)
        {
            var contours = new List<CurveLoop>();
            foreach (var loop in loops)
            {
                var curves = loop.ToList();
                var first = curves[0];
                // An extrusion cannot accept a hole consisting of a single circular edge.
                if (curves.Count == 1 && first.IsCyclic)
                {
                    double start = first.IsBound ? first.GetEndParameter(0) : 0;
                    double end = start + first.Period;
                    var a = first.Clone(); var b = first.Clone();
                    a.MakeBound(start,(start+end)/2);
                    b.MakeBound((start+end)/2,end);
                    curves = new List<Curve> { a,b };
                }
                contours.Add(CurveLoop.CreateViaTransform(CurveLoop.Create(curves),
                    Transform.CreateTranslation(new XYZ(0,0,-curves[0].GetEndPoint(0).Z))));
            }
            return GeometryCreationUtilities.CreateExtrusionGeometry(contours,XYZ.BasisZ,1);
        }

        public double IntersectionArea(FilledRegion region)
        {
            try
            {
                using (var hatch = Footprint(region.GetBoundaries()))
                {
                    double sum = 0;
                    foreach (var part in Parts)
                        using (var overlap = BooleanOperationsUtils.ExecuteBooleanOperation(part,hatch,BooleanOperationsType.Intersect))
                            sum += overlap.Volume;
                    return sum;
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Не удалось пересечь контур штриховки " + region.Id + " с плитой. " + ex.Message,ex);
            }
        }

        XYZ MidpointAt(XYZ p)
        {
            foreach (var face in faces)
            {
                var at = new XYZ(p.X,p.Y,face.Origin.Z);
                var projection = face.Project(at);
                if (projection != null && projection.Distance < 1e-6 && face.IsInside(projection.UVPoint))
                    return at - XYZ.BasisZ * (Thickness / 2);
            }
            return null;
        }

        public bool Contains(LocationPoint location)
        {
            if (location == null) return false;
            var mid = MidpointAt(location.Point);
            return mid != null && Math.Abs(mid.Z-location.Point.Z) <= Thickness/2 + 1e-6;
        }

        public XYZ NextPoint(List<XYZ> used)
        {
            const double spacing = 500.0 / 304.8;
            var start = MidpointAt(center) ?? interior.OrderBy(p => Math.Pow(p.X-center.X,2)+Math.Pow(p.Y-center.Y,2))
                .Select(MidpointAt).First(p => p != null);
            for (int ring = 0; ring <= used.Count+1; ring++)
                for (int x=-ring; x<=ring; x++)
                    for (int y=-ring; y<=ring; y++)
                    {
                        if (Math.Max(Math.Abs(x),Math.Abs(y)) != ring) continue;
                        var p = MidpointAt(start + new XYZ(x*spacing,y*spacing,0));
                        if (p != null && used.All(q => p.DistanceTo(q) >= spacing - 1e-6)) return p;
                    }
            foreach (var p in interior.Select(MidpointAt))
                if (p != null && used.All(q => p.DistanceTo(q) >= spacing - 1e-6)) return p;
            throw new InvalidOperationException("В плите не удалось разместить экземпляры с интервалом 500 мм.");
        }
    }
}
