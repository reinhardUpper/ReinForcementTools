using ContextFilter.Core.Models;

namespace ContextFilter.UI.ViewModels;

/// <summary>
/// Visual collector row with a named element set.
/// </summary>
public sealed class CollectorItemViewModel
{
    /// <summary>Creates a collector item from a tree node.</summary>
    public CollectorItemViewModel(FilterNodeViewModel node)
        : this(node.Name, node.Kind, node.ElementIds, node.ParentPath)
    {
    }

    /// <summary>Creates a collector item from an explicitly scoped element set.</summary>
    public CollectorItemViewModel(string name, FilterNodeKind kind, IEnumerable<int> elementIds, string context = "")
    {
        Name = name;
        Context = context;
        Kind = kind;
        ElementIds = elementIds.Distinct().OrderBy(id => id).ToList();
        Count = ElementIds.Count;
    }

    /// <summary>Display name copied from the source tree node.</summary>
    public string Name { get; }

    public string Context { get; }

    /// <summary>Source node kind.</summary>
    public FilterNodeKind Kind { get; }

    public string KindLabel => Kind == FilterNodeKind.ModelGroup ? "Группа моделей" : Kind.ToString();

    /// <summary>Number of elements in this collected set.</summary>
    public int Count { get; }

    /// <summary>Collected Revit element ids.</summary>
    public IReadOnlyCollection<int> ElementIds { get; }

    /// <summary>Compact label for the UI.</summary>
    public string Label => $"{Name} ({Count})";
}
