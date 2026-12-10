using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ContextFilter.Core.Models;

namespace ContextFilter.UI.ViewModels;

/// <summary>
/// Presentation model for a grouped Revit selection node.
/// </summary>
public sealed partial class FilterNodeViewModel : ObservableObject
{
    private readonly FilterNode _model;
    private ObservableCollection<ParameterRowViewModel>? _parameters;

    /// <summary>Creates a view model from a domain node.</summary>
    public FilterNodeViewModel(FilterNode model, bool expandAll = false)
        : this(model, model.Children.Select(child => new FilterNodeViewModel(child, expandAll)))
    {
        IsExpandedByDefault = expandAll;
    }

    internal FilterNode Model => _model;

    private FilterNodeViewModel(FilterNode model, IEnumerable<FilterNodeViewModel> children)
    {
        _model = model;
        Children = new ObservableCollection<FilterNodeViewModel>(children);
    }

    /// <summary>Origin of this row, retained when search prunes the hierarchy.</summary>
    public string ParentPath { get; private set; } = string.Empty;

    public string FullPath => string.IsNullOrEmpty(ParentPath) ? Name : $"{ParentPath} → {Name}";

    internal void SetParentPath(string parentPath)
    {
        ParentPath = parentPath;
        foreach (var child in Children) child.SetParentPath(FullPath);
    }

    /// <summary>Prunes cached branches while retaining their origin and matching element scope.</summary>
    public FilterNodeViewModel? Filter(string categoryQuery, string parameterQuery, string valueQuery, bool ancestorMatches = false)
    {
        bool structural = Kind != FilterNodeKind.Parameter && Kind != FilterNodeKind.ParameterValue;
        bool pathMatches = ancestorMatches || (structural && Matches(Name, categoryQuery));
        if (Kind == FilterNodeKind.Parameter && !Matches(Name, parameterQuery)) return null;
        if (Kind == FilterNodeKind.ParameterValue)
        {
            if (!pathMatches || !Matches(Name, valueQuery)) return null;
            return this;
        }

        var children = Children.Select(child => child.Filter(categoryQuery, parameterQuery, valueQuery, pathMatches))
            .Where(child => child is not null).Cast<FilterNodeViewModel>().ToList();
        bool filteringParameters = parameterQuery.Length > 0 || valueQuery.Length > 0;
        if (children.Count == 0 && (filteringParameters || !pathMatches)) return null;
        var ids = children.Count > 0
            ? children.SelectMany(child => child.ElementIds).Distinct().OrderBy(id => id).ToList()
            : ElementIds.ToList();
        var result = new FilterNodeViewModel(_model with { Count = ids.Count, ElementIds = ids }, children)
        {
            ParentPath = ParentPath,
            IsExpandedByDefault = filteringParameters || Kind == FilterNodeKind.Category || Kind == FilterNodeKind.Family
        };
        return result;
    }

    private static bool Matches(string text, string query) =>
        query.Length == 0 || text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;

    /// <summary>Display name of the group.</summary>
    public string Name => _model.Name;

    /// <summary>Grouping level.</summary>
    public FilterNodeKind Kind => _model.Kind;

    /// <summary>Number of elements represented by this group.</summary>
    public int Count => _model.Count;

    /// <summary>Element ids represented by this group.</summary>
    public IReadOnlyCollection<int> ElementIds => _model.ElementIds;

    /// <summary>Child groups.</summary>
    public ObservableCollection<FilterNodeViewModel> Children { get; }

    /// <summary>Cached parameters available for the node.</summary>
    public ObservableCollection<ParameterRowViewModel> Parameters =>
        _parameters ??= new ObservableCollection<ParameterRowViewModel>(
            _model.Parameters.Select(parameter => new ParameterRowViewModel(parameter)));

    /// <summary>Shows the matching families immediately when a search result is displayed.</summary>
    public bool IsExpandedByDefault { get; private set; }

    /// <summary>Indicates whether the row is the active target for toolbar actions.</summary>
    [ObservableProperty]
    private bool isSelected;

    /// <summary>Collector membership; null indicates a partially collected group.</summary>
    [ObservableProperty]
    private bool? isCollected = false;

    /// <summary>Creates a category result matching the category or its family names.</summary>
    public FilterNodeViewModel? FilterByCategoryOrFamilyName(string query)
    {
        if (Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)
        {
            return new FilterNodeViewModel(_model, Children) { IsExpandedByDefault = true };
        }

        var matchingFamilies = Children
            .Where(child => child.Kind == FilterNodeKind.Family &&
                child.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0)
            .ToList();
        if (matchingFamilies.Count == 0)
        {
            return null;
        }

        var elementIds = matchingFamilies.SelectMany(family => family.ElementIds).ToList();
        var category = _model with
        {
            Count = elementIds.Count,
            ElementIds = elementIds,
            Parameters = Array.Empty<FilterParameter>(),
            Children = matchingFamilies.Select(family => family._model).ToList()
        };

        return new FilterNodeViewModel(category, matchingFamilies) { IsExpandedByDefault = true };
    }
}
