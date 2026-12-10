using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using ContextFilter.Core.Models;
using ContextFilter.Plugin.RevitContext;

namespace ContextFilter.Plugin.Services;

/// <summary>
/// Reads the active Revit selection and builds an immutable category-family-type tree.
/// </summary>
public sealed class SelectionService
{
    private readonly IRevitContext _context;

    /// <summary>Creates the selection service.</summary>
    public SelectionService(IRevitContext context)
    {
        _context = context;
    }

    /// <summary>Builds a cached snapshot for the current selection.</summary>
    public SelectionSnapshot BuildSnapshot()
    {
        return BuildSnapshot(ElementPreFilterOptions.Default);
    }

    /// <summary>Builds a cached snapshot for the current selection.</summary>
    public SelectionSnapshot BuildSnapshot(ElementPreFilterOptions preFilterOptions)
    {
        var uiDocument = _context.UiDocument;
        var document = _context.Document;
        var selectedIds = uiDocument.Selection.GetElementIds()
            .Where(id => id != ElementId.InvalidElementId)
            .ToList();
        if (selectedIds.Count == 0) return BuildSnapshot(Array.Empty<Element>(), "selection");

        using var preFilter = CreatePreFilter(preFilterOptions);
        if (preFilter is not null)
        {
            using var collector = new FilteredElementCollector(document, selectedIds);
            return BuildSnapshot(collector.WherePasses(preFilter).ToElements()
                .OrderBy(element => element.Id.IntegerValue).ToList(), "selection");
        }

        var elements = selectedIds
            .Select(id => document.GetElement(id))
            .Where(element => element is not null)
            .Cast<Element>()
            .OrderBy(element => element.Id.IntegerValue)
            .ToList();

        return BuildSnapshot(elements, "selection");
    }

    /// <summary>Builds a cached snapshot for all selectable elements visible in the active view.</summary>
    public SelectionSnapshot BuildActiveViewSnapshot()
    {
        return BuildActiveViewSnapshot(ElementPreFilterOptions.Default);
    }

    /// <summary>Builds a cached snapshot for all selectable elements visible in the active view.</summary>
    public SelectionSnapshot BuildActiveViewSnapshot(ElementPreFilterOptions preFilterOptions)
    {
        var document = _context.Document;
        var activeView = document.ActiveView;
        using var collector = new FilteredElementCollector(document, activeView.Id);
        collector.WhereElementIsNotElementType();
        using var preFilter = CreatePreFilter(preFilterOptions);
        if (preFilter is not null) collector.WherePasses(preFilter);
        var elements = collector
            .ToElements()
            .Where(element => element.Category is not null)
            .Where(element => CanSelectInView(activeView, element))
            .Where(element => element.Id != ElementId.InvalidElementId)
            .OrderBy(element => element.Id.IntegerValue)
            .ToList();

        return BuildSnapshot(elements, $"view:{activeView.Id.IntegerValue}");
    }

    private static ElementFilter? CreatePreFilter(ElementPreFilterOptions options)
    {
        if (!options.IsEnabled) return null;
        var categories = new List<BuiltInCategory>();
        if (options.IncludeRebar) categories.Add(BuiltInCategory.OST_Rebar);
        if (options.IncludeWalls) categories.Add(BuiltInCategory.OST_Walls);
        if (options.IncludeFloors) categories.Add(BuiltInCategory.OST_Floors);
        if (options.IncludeFoundations) categories.Add(BuiltInCategory.OST_StructuralFoundation);
        if (options.IncludeGenericModels) categories.Add(BuiltInCategory.OST_GenericModel);
        // Preserve the existing "no boxes checked = no restriction" behavior.
        if (categories.Count == 0) return null;
        var categoryFilter = new ElementMulticategoryFilter(categories);
        return options.IncludeRebar
            ? new LogicalOrFilter(categoryFilter, new ElementClassFilter(typeof(Rebar)))
            : categoryFilter;
    }

    private SelectionSnapshot BuildSnapshot(IReadOnlyList<Element> elements, string source)
    {
        var document = _context.Document;

        if (elements.Count == 0)
        {
            return SelectionSnapshot.Empty with
            {
                Signature = source,
                CreatedAt = DateTimeOffset.Now
            };
        }

        var readContext = new SnapshotReadContext(document);
        var filterableCategories = ParameterFilterUtilities.GetAllFilterableCategories().ToHashSet();
        var filterableParameters = elements
            .Select(element => element.Category?.Id)
            .Where(id => id is not null && filterableCategories.Contains(id))
            .Cast<ElementId>()
            .Distinct()
            .ToDictionary(id => id, id => ParameterFilterUtilities.GetFilterableParametersInCommon(document, new[] { id }));
        var items = elements
            .Select(element => CreateItem(readContext, element,
                element.Category is Category category && filterableParameters.TryGetValue(category.Id, out var parameterIds)
                    ? parameterIds
                    : Array.Empty<ElementId>()))
            .ToList();

        var roots = items
            .GroupBy(item => item.CategoryName)
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(categoryGroup => BuildCategoryNode(categoryGroup.Key, categoryGroup))
            .ToList();

        var signature = string.Join(";", elements.Select(element => element.Id.IntegerValue.ToString()));
        return new SelectionSnapshot(
            roots,
            items.Select(item => item.ElementId).ToList(),
            items.Count,
            $"{source}:{signature}",
            DateTimeOffset.Now);
    }

    private static FilterNode BuildCategoryNode(string name, IEnumerable<SelectionItem> items)
    {
        var materialized = items.ToList();
        var children = materialized.All(item => item.IsModelGroup)
            ? materialized.GroupBy(item => item.TypeName)
                .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(typeGroup => BuildTypeNode(typeGroup.Key, typeGroup)).ToList()
            : materialized.GroupBy(item => item.FamilyName)
                .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(familyGroup => BuildFamilyNode(familyGroup.Key, familyGroup)).ToList();

        return new FilterNode(
            name,
            FilterNodeKind.Category,
            materialized.Count,
            materialized.Select(item => item.ElementId).ToList(),
            name,
            BuildParameters(materialized),
            children);
    }

    private static FilterNode BuildFamilyNode(string name, IEnumerable<SelectionItem> items)
    {
        var materialized = items.ToList();
        var children = materialized
            .GroupBy(item => item.TypeName)
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(typeGroup => BuildTypeNode(typeGroup.Key, typeGroup))
            .ToList();

        return new FilterNode(
            name,
            FilterNodeKind.Family,
            materialized.Count,
            materialized.Select(item => item.ElementId).ToList(),
            BuildGroupSearchText(materialized),
            BuildParameters(materialized),
            children);
    }

    private static FilterNode BuildTypeNode(string name, IEnumerable<SelectionItem> items)
    {
        var materialized = items.ToList();
        var parameters = BuildParameters(materialized);
        var children = BuildParameterNodes(parameters);
        return new FilterNode(
            name,
            FilterNodeKind.Type,
            materialized.Count,
            materialized.Select(item => item.ElementId).ToList(),
            BuildGroupSearchText(materialized),
            parameters,
            children);
    }

    private static SelectionItem CreateItem(SnapshotReadContext readContext, Element element, IEnumerable<ElementId> filterableParameterIds)
    {
        var typeParameters = readContext.GetTypeParameters(element);
        var type = typeParameters?.Type;
        var categoryName = element.Category?.Name ?? "<No category>";
        var familyName = GetFamilyName(element, type);
        var typeName = type?.Name ?? element.Name ?? $"Element {element.Id.IntegerValue}";
        var parameters = BuildParameterValues(element, typeParameters, filterableParameterIds, readContext);
        var classSearchText = BuildClassSearchText(element);
        var parameterText = string.Join(" ", parameters.Select(parameter => $"{parameter.Name}: {parameter.Value}"));

        return new SelectionItem(element.Id.IntegerValue, categoryName, familyName, typeName, classSearchText, parameterText, parameters, IsModelGroup(element));
    }

    private static string GetFamilyName(Element element, ElementType? type)
    {
        if (IsModelGroup(element))
        {
            return ((Group)element).GroupType.Name;
        }

        if (element is FamilyInstance familyInstance)
        {
            return familyInstance.Symbol?.Family?.Name ?? type?.FamilyName ?? "<No family>";
        }

        return type?.FamilyName ?? element.Category?.Name ?? "<No family>";
    }

    private static string BuildClassSearchText(Element element)
    {
        var aliases = new List<string>
        {
            element.GetType().Name,
            element.Category?.Name ?? string.Empty
        };

        if (element is FamilyInstance)
        {
            aliases.Add("family instance");
            aliases.Add("экземпляр семейства");
        }

        if (element is Rebar)
        {
            aliases.Add("rebar");
            aliases.Add("reinforcement");
            aliases.Add("арматура");
            aliases.Add("несущая арматура");
        }

        int categoryId = element.Category?.Id.IntegerValue ?? 0;
        switch ((BuiltInCategory)categoryId)
        {
            case BuiltInCategory.OST_Walls:
                aliases.Add("wall");
                aliases.Add("walls");
                aliases.Add("стена");
                aliases.Add("стены");
                break;
            case BuiltInCategory.OST_Floors:
                aliases.Add("floor");
                aliases.Add("floors");
                aliases.Add("slab");
                aliases.Add("перекрытие");
                aliases.Add("перекрытия");
                break;
            case BuiltInCategory.OST_StructuralFoundation:
                aliases.Add("foundation");
                aliases.Add("foundations");
                aliases.Add("фундамент");
                aliases.Add("фундаменты");
                break;
            case BuiltInCategory.OST_GenericModel:
                aliases.Add("generic model");
                aliases.Add("generic models");
                aliases.Add("обобщенная модель");
                aliases.Add("обобщенные модели");
                break;
            case BuiltInCategory.OST_Doors:
                aliases.Add("door");
                aliases.Add("doors");
                aliases.Add("дверь");
                aliases.Add("двери");
                break;
            case BuiltInCategory.OST_Windows:
                aliases.Add("window");
                aliases.Add("windows");
                aliases.Add("окно");
                aliases.Add("окна");
                break;
            case BuiltInCategory.OST_Columns:
            case BuiltInCategory.OST_StructuralColumns:
                aliases.Add("column");
                aliases.Add("columns");
                aliases.Add("колонна");
                aliases.Add("колонны");
                break;
            case BuiltInCategory.OST_StructuralFraming:
                aliases.Add("framing");
                aliases.Add("beam");
                aliases.Add("beams");
                aliases.Add("каркас");
                aliases.Add("балка");
                aliases.Add("балки");
                break;
        }

        return string.Join(" ", aliases.Where(alias => !string.IsNullOrWhiteSpace(alias)));
    }

    private static bool CanSelectInView(View view, Element element)
    {
        if (IsModelGroup(element))
        {
            return true;
        }

        try
        {
            return element.CanBeHidden(view);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            return false;
        }
    }

    private static IReadOnlyList<FilterNode> BuildParameterNodes(IEnumerable<FilterParameter> parameters)
    {
        return parameters
            .Select(parameter =>
            {
                var valueNodes = parameter.Values
                    .Select(value => new FilterNode(
                        value.Value,
                        FilterNodeKind.ParameterValue,
                        value.Count,
                        value.ElementIds,
                        $"{parameter.Name} {value.Value}",
                        Array.Empty<FilterParameter>(),
                        FilterNode.EmptyChildren))
                    .ToList();

                return new FilterNode(
                    parameter.Name,
                    FilterNodeKind.Parameter,
                    parameter.ElementCount,
                    parameter.Values.SelectMany(value => value.ElementIds).Distinct().OrderBy(id => id).ToList(),
                    $"{parameter.Name} {parameter.Preview}",
                    Array.Empty<FilterParameter>(),
                    valueNodes);
            })
            .ToList();
    }

    private static string BuildGroupSearchText(IEnumerable<SelectionItem> items)
    {
        return string.Join(
            " ",
            items.Select(item => $"{item.CategoryName} {item.FamilyName} {item.TypeName} {item.ClassSearchText}"));
    }

    private static IReadOnlyList<FilterParameter> BuildParameters(IEnumerable<SelectionItem> items)
    {
        return items
            .SelectMany(item => item.Parameters.Select(parameter => new
            {
                parameter.Name,
                parameter.Key,
                parameter.Value,
                item.ElementId
            }))
            .GroupBy(parameter => parameter.Key)
            .OrderBy(group => group.First().Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new FilterParameter(
                group.First().Name,
                group.GroupBy(parameter => parameter.Value, StringComparer.Ordinal)
                    .OrderBy(valueGroup => valueGroup.Key, StringComparer.CurrentCultureIgnoreCase)
                    .Select(valueGroup => new FilterParameterValue(
                        valueGroup.Key ?? FilterParameter.EmptyValue,
                        valueGroup.Select(parameter => parameter.ElementId).Distinct().OrderBy(id => id).ToList())
                        { IsEmpty = valueGroup.Key is null })
                    .ToList(),
                group.Select(parameter => parameter.ElementId).Distinct().Count()) { Key = group.Key })
            .ToList();
    }

    private static IReadOnlyList<ParameterValue> BuildParameterValues(
        Element element, TypeParameters? type, IEnumerable<ElementId> filterableParameterIds, SnapshotReadContext readContext)
    {
        var values = new List<ParameterValue>();
        var parameters = element.Parameters.Cast<Parameter>().ToList();
        AppendParameters(values, parameters);
        if (type is not null) values.AddRange(type.Values);

        // Category-filterable built-ins may also be accessed directly, independently of the property palette.
        var includedIds = parameters.Select(parameter => parameter.Id.IntegerValue).ToHashSet();
        foreach (var parameterId in filterableParameterIds)
        {
            if (includedIds.Contains(parameterId.IntegerValue) || type?.ParameterIds.Contains(parameterId.IntegerValue) == true) continue;
            // Instance values retain precedence over a type fallback for non-enumerated parameters.
            var parameter = readContext.GetParameter(element, parameterId);
            var value = parameter is not null ? ReadParameter(parameter) : type?.GetAdditionalValue(parameterId, readContext);
            if (value is not null) values.Add(value);
        }

        foreach (var groupName in GetModelGroupNames(element))
        {
            values.Add(new ParameterValue(FilterParameter.ModelGroupName, groupName));
        }

        return values
            .GroupBy(value => new { value.Key, value.Value })
            .Select(group => group.First())
            .ToList();
    }

    private static bool IsModelGroup(Element element)
    {
        return element is Group && element.Category?.Id.IntegerValue == (int)BuiltInCategory.OST_IOSModelGroups;
    }

    private static IEnumerable<string> GetModelGroupNames(Element element)
    {
        var visited = new HashSet<int>();
        var current = element;
        while (visited.Add(current.Id.IntegerValue))
        {
            if (IsModelGroup(current))
            {
                yield return ((Group)current).GroupType.Name;
            }

            if (current.Document.GetElement(current.GroupId) is not Group parent)
            {
                yield break;
            }

            current = parent;
        }
    }

    private static void AppendParameters(ICollection<ParameterValue> values, IEnumerable<Parameter> parameters)
    {
        foreach (Parameter parameter in parameters)
        {
            var value = ReadParameter(parameter);
            if (value is not null) values.Add(value);
        }
    }

    private static ParameterValue? ReadParameter(Parameter parameter)
    {
        var name = parameter.Definition?.Name;
        return string.IsNullOrWhiteSpace(name) || parameter.StorageType == StorageType.None
            ? null : new ParameterValue(name!, GetParameterValue(parameter), parameter.Id.IntegerValue.ToString());
    }

    /// <summary>API objects and converted type values are cached only for this synchronous snapshot.</summary>
    private sealed class SnapshotReadContext
    {
        private readonly Document _document;
        private readonly Dictionary<int, TypeParameters?> _types = new();
        private readonly Dictionary<int, Definition?> _definitions = new();

        public SnapshotReadContext(Document document) => _document = document;

        public TypeParameters? GetTypeParameters(Element element)
        {
            var typeId = element.GetTypeId();
            var ownType = typeId == ElementId.InvalidElementId ? element as ElementType : null;
            if (typeId == ElementId.InvalidElementId && ownType is null) return null;
            int key = ownType?.Id.IntegerValue ?? typeId.IntegerValue;
            if (!_types.TryGetValue(key, out var parameters))
            {
                var type = ownType ?? _document.GetElement(typeId) as ElementType;
                parameters = type is null ? null : new TypeParameters(type);
                _types.Add(key, parameters);
            }
            return parameters;
        }

        public Parameter? GetParameter(Element element, ElementId id)
        {
            if (id.IntegerValue < 0) return element.get_Parameter((BuiltInParameter)id.IntegerValue);
            if (!_definitions.TryGetValue(id.IntegerValue, out var definition))
            {
                definition = (_document.GetElement(id) as ParameterElement)?.GetDefinition();
                _definitions.Add(id.IntegerValue, definition);
            }
            return definition is null ? null : element.get_Parameter(definition);
        }
    }

    private sealed class TypeParameters
    {
        private readonly Dictionary<int, ParameterValue?> _additionalValues = new();
        public ElementType Type { get; }
        public HashSet<int> ParameterIds { get; }
        public IReadOnlyList<ParameterValue> Values { get; }

        public TypeParameters(ElementType type)
        {
            Type = type;
            var parameters = type.Parameters.Cast<Parameter>().ToList();
            ParameterIds = parameters.Select(parameter => parameter.Id.IntegerValue).ToHashSet();
            var values = new List<ParameterValue>();
            AppendParameters(values, parameters);
            Values = values;
        }

        public ParameterValue? GetAdditionalValue(ElementId id, SnapshotReadContext context)
        {
            if (!_additionalValues.TryGetValue(id.IntegerValue, out var value))
            {
                var parameter = context.GetParameter(Type, id);
                value = parameter is null ? null : ReadParameter(parameter);
                _additionalValues.Add(id.IntegerValue, value);
            }
            return value;
        }
    }

    private static string? GetParameterValue(Parameter parameter)
    {
        if (!parameter.HasValue)
        {
            return null;
        }

        if (parameter.StorageType == StorageType.String)
        {
            var text = parameter.AsString();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        var formattedValue = GetFormattedParameterValue(parameter);
        if (!string.IsNullOrEmpty(formattedValue))
        {
            return formattedValue;
        }

        switch (parameter.StorageType)
        {
            case StorageType.Integer:
                return parameter.AsInteger().ToString();
            case StorageType.Double:
                return parameter.AsDouble().ToString("G", System.Globalization.CultureInfo.InvariantCulture);
            case StorageType.ElementId:
                var id = parameter.AsElementId();
                if (id == ElementId.InvalidElementId)
                {
                    return null;
                }

                var referencedName = id.IntegerValue > 0 ? parameter.Element.Document.GetElement(id)?.Name : null;
                return string.IsNullOrEmpty(referencedName)
                    ? id.IntegerValue.ToString()
                    : $"{referencedName} [ID {id.IntegerValue}]";
            default:
                return null;
        }
    }

    private static string? GetFormattedParameterValue(Parameter parameter)
    {
        try
        {
            return parameter.AsValueString();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return null;
        }
    }

    private sealed class SelectionItem
    {
        public SelectionItem(
            int elementId,
            string categoryName,
            string familyName,
            string typeName,
            string classSearchText,
            string parameterText,
            IReadOnlyList<ParameterValue> parameters,
            bool isModelGroup)
        {
            ElementId = elementId;
            CategoryName = categoryName;
            FamilyName = familyName;
            TypeName = typeName;
            ClassSearchText = classSearchText;
            ParameterText = parameterText;
            Parameters = parameters;
            IsModelGroup = isModelGroup;
        }

        public int ElementId { get; }

        public string CategoryName { get; }

        public string FamilyName { get; }

        public string TypeName { get; }

        public string ClassSearchText { get; }

        public string ParameterText { get; }

        public IReadOnlyList<ParameterValue> Parameters { get; }

        public bool IsModelGroup { get; }
    }

    private sealed class ParameterValue
    {
        public ParameterValue(string name, string? value, string? key = null)
        {
            Name = name;
            Value = value;
            Key = key ?? name;
        }

        public string Name { get; }

        public string? Value { get; }

        public string Key { get; }
    }
}
