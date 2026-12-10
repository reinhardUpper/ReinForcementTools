namespace ContextFilter.Core.Models;

public sealed record ElementQuantity(int ElementId, double? AreaSquareMeters, double? VolumeCubicMeters, bool HasVolume);

/// <summary>Quantities for unique supported elements; unavailable measurements are kept explicit.</summary>
public sealed record QuantitySummary(double? AreaSquareMeters, double? VolumeCubicMeters,
    int ElementCount, int MissingAreaCount, int MissingVolumeCount, bool HasVolume)
{
    public static QuantitySummary Empty { get; } = new(null, null, 0, 0, 0, false);

    public static QuantitySummary Sum(IEnumerable<ElementQuantity> elements)
    {
        var unique = elements.GroupBy(element => element.ElementId).Select(group => group.First()).ToList();
        var areas = unique.Where(element => element.AreaSquareMeters.HasValue).ToList();
        var volumes = unique.Where(element => element.HasVolume && element.VolumeCubicMeters.HasValue).ToList();
        return new QuantitySummary(areas.Count == 0 ? null : areas.Sum(element => element.AreaSquareMeters!.Value),
            volumes.Count == 0 ? null : volumes.Sum(element => element.VolumeCubicMeters!.Value), unique.Count,
            unique.Count - areas.Count, unique.Count(element => element.HasVolume) - volumes.Count,
            unique.Any(element => element.HasVolume));
    }

    public static double ColumnProjectionArea(double width, double depth, double height) => Math.Max(width, depth) * height;
}
