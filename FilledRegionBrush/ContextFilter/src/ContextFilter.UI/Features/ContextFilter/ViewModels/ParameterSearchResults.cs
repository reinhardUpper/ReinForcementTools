using ContextFilter.Core.Models;

namespace ContextFilter.UI.ViewModels;

/// <summary>Builds compact category / parameter / value results from the cached snapshot.</summary>
internal static class ParameterSearchResults
{
    public static IReadOnlyList<FilterNode> Build(IEnumerable<FilterNode> roots,
        string categoryQuery, string parameterQuery, string valueQuery)
    {
        var values = roots
            .SelectMany(category => MatchingParameters(category, categoryQuery)
                .Where(parameter => Matches(parameter.Name, parameterQuery))
                .SelectMany(parameter => parameter.Values.Where(value => Matches(value.Value, valueQuery))
                    .Select(value => new { Category = category.Name, Parameter = parameter, Value = value })))
            // Equal labels from different parameter definitions remain separate conditions.
            .GroupBy(match => new { match.Parameter.Key, match.Value.Value, match.Value.IsEmpty })
            .Select(group => new
            {
                group.Key.Key,
                Name = group.First().Parameter.Name,
                group.Key.Value,
                Categories = group.Select(match => match.Category).Distinct()
                    .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToList(),
                ElementIds = group.SelectMany(match => match.Value.ElementIds).Distinct().OrderBy(id => id).ToList()
            })
            .ToList();

        return values
            // The header lists precisely the categories containing each value, not all search categories.
            .GroupBy(value => string.Join("\0", value.Categories))
            .Select(categoryGroup =>
            {
                var parameters = categoryGroup.GroupBy(value => value.Key).ToList();
                var duplicateNames = new HashSet<string>(parameters
                    .GroupBy(group => group.First().Name, StringComparer.CurrentCultureIgnoreCase)
                    .Where(group => group.Count() > 1).Select(group => group.Key), StringComparer.CurrentCultureIgnoreCase);
                var parameterNodes = parameters.Select(parameterGroup =>
                {
                    var name = parameterGroup.First().Name;
                    if (duplicateNames.Contains(name)) name += $" [ID {parameterGroup.Key}]";
                    var children = parameterGroup.OrderBy(value => value.Value, StringComparer.CurrentCultureIgnoreCase)
                        .Select(value => new FilterNode(value.Value, FilterNodeKind.ParameterValue,
                            value.ElementIds.Count, value.ElementIds, value.Value,
                            Array.Empty<FilterParameter>(), FilterNode.EmptyChildren)).ToList();
                    return Branch(name, FilterNodeKind.Parameter, children);
                }).OrderBy(node => node.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                return Branch(string.Join(", ", categoryGroup.First().Categories), FilterNodeKind.Category, parameterNodes);
            })
            .OrderBy(node => node.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static IEnumerable<FilterParameter> MatchingParameters(FilterNode node, string query, bool ancestorMatches = false)
    {
        var matches = ancestorMatches || Matches(node.Name, query);
        if (matches && node.Parameters.Count > 0)
        {
            // Category and family rows already contain aggregated parameters. Do not scan their instances again.
            return node.Parameters;
        }

        return node.Children
            .Where(child => child.Kind != FilterNodeKind.Parameter && child.Kind != FilterNodeKind.ParameterValue)
            .SelectMany(child => MatchingParameters(child, query, matches));
    }

    private static FilterNode Branch(string name, FilterNodeKind kind, IReadOnlyList<FilterNode> children)
    {
        var ids = children.SelectMany(child => child.ElementIds).Distinct().OrderBy(id => id).ToList();
        return new FilterNode(name, kind, ids.Count, ids, name, Array.Empty<FilterParameter>(), children);
    }

    private static bool Matches(string text, string query) =>
        query.Length == 0 || text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0;
}
