using Autodesk.Revit.DB;
using ContextFilter.Core.Models;

namespace ContextFilter.Plugin.Services;

internal static class QuantityService
{
    public static QuantitySummary Read(Document document, IReadOnlyCollection<int> ids, CancellationToken token)
    {
        var quantities = new List<ElementQuantity>();
        foreach (var id in ids.Distinct())
        {
            token.ThrowIfCancellationRequested();
            var element = document.GetElement(new ElementId(id));
            if (element is null) continue;
            var category = (BuiltInCategory)(element.Category?.Id.IntegerValue ?? 0);
            bool region = element is FilledRegion;
            bool column = category == BuiltInCategory.OST_StructuralColumns;
            bool foundation = category == BuiltInCategory.OST_StructuralFoundation;
            if (!region && !column && !foundation && category != BuiltInCategory.OST_Walls && category != BuiltInCategory.OST_Floors) continue;

            double? area = column ? null : Value(element, BuiltInParameter.HOST_AREA_COMPUTED);
            double? volume = region ? null : Value(element, BuiltInParameter.HOST_VOLUME_COMPUTED);
            if (!region && (column || (foundation && !area.HasValue) || !volume.HasValue))
            {
                var geometry = element.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine });
                if (geometry is not null)
                {
                    var solids = Solids(geometry, Transform.Identity).ToList();
                    if (!volume.HasValue && solids.Count > 0) volume = solids.Sum(item => item.Solid.Volume);
                    if (column)
                    {
                        // Family-local XY avoids inflating a rotated rectangular section by its world bounding box.
                        var inverse = element is FamilyInstance instance ? instance.GetTransform().Inverse : Transform.Identity;
                        var points = solids.SelectMany(item => item.Solid.Edges.Cast<Edge>()
                            .SelectMany(edge => edge.Tessellate()).Select(item.Transform.OfPoint)).ToList();
                        if (points.Count > 0)
                        {
                            var local = points.Select(inverse.OfPoint).ToList();
                            area = QuantitySummary.ColumnProjectionArea(local.Max(p => p.X) - local.Min(p => p.X),
                                local.Max(p => p.Y) - local.Min(p => p.Y), points.Max(p => p.Z) - points.Min(p => p.Z));
                        }
                    }
                    else if (foundation && !area.HasValue)
                    {
                        var topAreas = solids.SelectMany(item => item.Solid.Faces.Cast<Face>().OfType<PlanarFace>()
                            .Select(face => new { face.Area, Z = item.Transform.OfVector(face.FaceNormal).Z }))
                            .Where(face => face.Z > 1e-8).ToList();
                        if (topAreas.Count > 0) area = topAreas.Sum(face => face.Area * face.Z);
                    }
                }
            }
#pragma warning disable CS0618 // DisplayUnitType also supports the Revit 2019 build.
            quantities.Add(new ElementQuantity(id,
                area.HasValue ? UnitUtils.ConvertFromInternalUnits(area.Value, DisplayUnitType.DUT_SQUARE_METERS) : null,
                volume.HasValue ? UnitUtils.ConvertFromInternalUnits(volume.Value, DisplayUnitType.DUT_CUBIC_METERS) : null, !region));
#pragma warning restore CS0618
        }
        return QuantitySummary.Sum(quantities);
    }

    private static double? Value(Element element, BuiltInParameter id)
    {
        var parameter = element.get_Parameter(id);
        if (parameter?.StorageType != StorageType.Double || !parameter.HasValue) return null;
        var value = parameter.AsDouble();
        return double.IsNaN(value) || double.IsInfinity(value) || value < 0 ? null : value;
    }

    private static IEnumerable<(Solid Solid, Transform Transform)> Solids(GeometryElement geometry, Transform transform)
    {
        foreach (var item in geometry)
        {
            if (item is Solid solid && solid.Volume > 1e-9) yield return (solid, transform);
            else if (item is GeometryInstance instance)
                foreach (var child in Solids(instance.GetSymbolGeometry(), transform.Multiply(instance.Transform))) yield return child;
        }
    }
}
