namespace ContextFilter.Core.Models;

/// <summary>
/// Aggregated parameter values available for a grouped filter node.
/// </summary>
public sealed record FilterParameter(
    string Name,
    IReadOnlyList<FilterParameterValue> Values,
    int ElementCount)
{
    /// <summary>Stable parameter identity. Name remains the fallback for existing cached rows.</summary>
    public string Key { get; init; } = Name;

    /// <summary>Display-only grouping property derived from model group membership.</summary>
    public const string ModelGroupName = "Имя группы (модель)";

    public const string EmptyValue = "(пусто)";

    /// <summary>Returns a compact value preview for UI display.</summary>
    public string Preview => Values.Count == 0
        ? string.Empty
        : string.Join(", ", Values.Take(3).Select(value => value.Value)) + (Values.Count > 3 ? $" +{Values.Count - 3}" : string.Empty);
}
