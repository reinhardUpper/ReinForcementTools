using ContextFilter.Core.Models;
using System.Collections.ObjectModel;

namespace ContextFilter.UI.ViewModels;

/// <summary>
/// Presentation row for one aggregated Revit parameter.
/// </summary>
public sealed class ParameterRowViewModel
{
    private readonly FilterParameter _parameter;
    private IReadOnlyList<ParameterValueViewModel>? _values;

    /// <summary>Creates a parameter row.</summary>
    public ParameterRowViewModel(FilterParameter parameter)
    {
        _parameter = parameter;
        DisplayName = parameter.Name;
        foreach (var value in Values) VisibleValues.Add(value);
    }

    /// <summary>Creates a parameter row from aggregated search results.</summary>
    public ParameterRowViewModel(string name, IReadOnlyList<FilterParameterValue> values, int elementCount)
        : this(new FilterParameter(name, values, elementCount))
    {
    }

    /// <summary>Parameter display name.</summary>
    public string Name => _parameter.Name;

    public string Key => _parameter.Key;

    /// <summary>Adds the parameter ID when multiple definitions have the same name.</summary>
    public string DisplayName { get; internal set; }

    /// <summary>Short preview of values found in the selected group.</summary>
    public string Preview => _parameter.Preview;

    /// <summary>Number of distinct values found in the selected group.</summary>
    public int ValueCount => _parameter.Values.Count;

    /// <summary>Number of elements having this parameter in the selected group.</summary>
    public int ElementCount => _parameter.ElementCount;

    /// <summary>All cached values for the parameter.</summary>
    public IReadOnlyList<ParameterValueViewModel> Values =>
        _values ??= _parameter.Values.Select(value => new ParameterValueViewModel(value) { ParameterName = Name }).ToList();

    /// <summary>Values currently matching the value search in the expandable parameter tree.</summary>
    public ObservableCollection<ParameterValueViewModel> VisibleValues { get; } = new();

    /// <summary>True when the row name matches the query.</summary>
    public bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        return Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0
            || (Key == FilterParameter.ModelGroupName
                && Values.Any(value => value.Value.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0));
    }
}
