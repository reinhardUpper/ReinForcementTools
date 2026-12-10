namespace ContextFilter.Core.Models;

/// <summary>
/// Distinct parameter value with the elements that contain it.
/// </summary>
public sealed record FilterParameterValue(
    string Value,
    IReadOnlyList<int> ElementIds)
{
    /// <summary>Distinguishes an unassigned value from literal text matching its display label.</summary>
    public bool IsEmpty { get; init; }

    /// <summary>Number of elements that have this exact parameter value.</summary>
    public int Count => ElementIds.Count;
}
