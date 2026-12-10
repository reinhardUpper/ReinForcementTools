using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ContextFilter.Core.Models;
using ContextFilter.Core.Services;
using System.Windows.Threading;

namespace ContextFilter.UI.ViewModels;

/// <summary>
/// View model for the dockable context filter pane.
/// </summary>
public sealed partial class ContextFilterPaneViewModel : ObservableObject, IDisposable
{
    private readonly IContextFilterHost _host;
    private readonly INotificationService _notifications;
    private readonly DispatcherTimer _filterTimer;
    private bool _disposed;

    /// <summary>Creates the pane view model.</summary>
    public ContextFilterPaneViewModel(IContextFilterHost host, INotificationService notifications)
    {
        _host = host;
        _notifications = notifications;
        Roots = new ObservableCollection<FilterNodeViewModel>();
        FilteredRoots = new ObservableCollection<FilterNodeViewModel>();
        CategoryFilters = new ObservableCollection<string>();
        ParameterRows = new ObservableCollection<ParameterRowViewModel>();
        FilteredParameterRows = new ObservableCollection<ParameterRowViewModel>();
        SelectedParameterValues = new ObservableCollection<ParameterValueViewModel>();
        CollectorItems = new ObservableCollection<CollectorItemViewModel>();
        _filterTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _filterTimer.Tick += OnFilterTimerTick;
        _host.SelectionSnapshotChanged += OnSelectionSnapshotChanged;
        ApplySnapshot(_host.CurrentSnapshot);
    }

    /// <summary>Unfiltered root nodes.</summary>
    public ObservableCollection<FilterNodeViewModel> Roots { get; }

    /// <summary>Root nodes after live text filtering.</summary>
    public ObservableCollection<FilterNodeViewModel> FilteredRoots { get; }

    /// <summary>Available category filters built from the current cached snapshot.</summary>
    public ObservableCollection<string> CategoryFilters { get; }

    /// <summary>Cached parameter rows for the active tree node.</summary>
    public ObservableCollection<ParameterRowViewModel> ParameterRows { get; }

    /// <summary>Filtered parameter rows for the active tree node.</summary>
    public ObservableCollection<ParameterRowViewModel> FilteredParameterRows { get; }

    /// <summary>Values of the selected parameter row.</summary>
    public ObservableCollection<ParameterValueViewModel> SelectedParameterValues { get; }

    /// <summary>Visual collector with element groups added from the tree.</summary>
    public ObservableCollection<CollectorItemViewModel> CollectorItems { get; }

    public int CollectorCount => GetCollectorElementIds().Count;
    public bool IsCollectorEmpty => CollectorItems.Count == 0;

    /// <summary>False is OR (the default); true intersects all collected conditions.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CollectorLogicLabel))]
    [NotifyPropertyChangedFor(nameof(CollectorLogicHint))]
    private bool useCollectorIntersection;

    public string CollectorLogicLabel => UseCollectorIntersection ? "И" : "ИЛИ";
    public string CollectorLogicHint => UseCollectorIntersection
        ? "И: элементы, входящие во все отмеченные наборы. Нажмите для переключения на ИЛИ."
        : "ИЛИ: элементы хотя бы одного отмеченного набора. Нажмите для переключения на И.";

    [RelayCommand]
    private void ToggleCollectorLogic() => UseCollectorIntersection = !UseCollectorIntersection;

    partial void OnUseCollectorIntersectionChanged(bool value)
    {
        ScheduleQuantities();
        OnPropertyChanged(nameof(CollectorCount));
        StatusText = $"{CollectorLogicLabel}: найдено элементов — {CollectorCount}";
    }

    private ParameterValueViewModel? _activeValue;

    [RelayCommand]
    private void ClearSearch(string? field)
    {
        if (field == "category") SearchText = string.Empty;
        else if (field == "parameter") ParameterSearchText = string.Empty;
        else ParameterValueSearchText = string.Empty;
    }

    [RelayCommand]
    private Task ClearSelectionAsync() => _host.ClearSelectionAsync();

    [RelayCommand]
    private Task ClosePaneAsync() => _host.HidePaneAsync();

    [RelayCommand]
    private void ToggleNode(FilterNodeViewModel? node)
    {
        if (node is null) return;
        ToggleSet(node.Name, node.Kind, node.ElementIds, node.IsCollected == true, node.ParentPath);
    }

    [RelayCommand]
    private void ToggleParameterValue(ParameterValueViewModel? value)
    {
        if (value is null) return;
        ToggleSet($"{value.ParameterName}: {value.Value}", FilterNodeKind.ParameterValue, value.ElementIds, value.IsCollected == true);
    }

    [RelayCommand]
    private void ActivateParameterValue(ParameterValueViewModel? value)
    {
        if (value is not null)
            SelectedParameter = FilteredParameterRows.FirstOrDefault(row => row.Values.Contains(value));
        _activeValue = value;
        SelectCommand.NotifyCanExecuteChanged();
        IsolateCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void RemoveCollectorItem(CollectorItemViewModel? item)
    {
        if (item is null) return;
        CollectorItems.Remove(item);
        UpdateCollectedStates();
        StatusText = $"Условий: {CollectorItems.Count}. Найдено элементов: {CollectorCount}";
    }

    private void ToggleSet(string name, FilterNodeKind kind, IReadOnlyCollection<int> ids, bool remove, string context = "")
    {
        var requestedIds = new HashSet<int>(ids);
        var existing = CollectorItems.FirstOrDefault(item => MatchesCondition(item, name, kind, context, requestedIds));
        if (remove)
        {
            if (existing is not null) CollectorItems.Remove(existing);
            StatusText = $"Убрано условие: {name}";
        }
        else
        {
            // Preserve complete sets: trimming overlaps would make a later AND incorrect.
            if (existing is null && requestedIds.Count > 0)
                CollectorItems.Add(new CollectorItemViewModel(name, kind, requestedIds, context));
            StatusText = existing is null ? $"Добавлено условие: {name}" : "Условие уже в коллекторе";
        }
        UpdateCollectedStates();
    }

    private static bool MatchesCondition(CollectorItemViewModel item, string name, FilterNodeKind kind,
        string context, HashSet<int> ids) => item.Name == name && item.Kind == kind && item.Context == context
        && ids.Count == item.Count && ids.SetEquals(item.ElementIds);

    private void UpdateCollectedStates()
    {
        // Checkboxes represent chosen conditions, not their intersection. They remain
        // removable even when AND has no results; partial means indirect coverage.
        var ids = new HashSet<int>(CollectorItems.SelectMany(item => item.ElementIds));
        bool? State(IReadOnlyCollection<int> group)
        {
            return group.Any(ids.Contains) ? (bool?)null : false;
        }
        void Walk(FilterNodeViewModel node)
        {
            var scope = new HashSet<int>(node.ElementIds);
            node.IsCollected = CollectorItems.Any(item => MatchesCondition(item, node.Name, node.Kind, node.ParentPath, scope))
                ? true : State(node.ElementIds);
            foreach (var child in node.Children) Walk(child);
        }
        foreach (var root in Roots.Concat(FilteredRoots).Distinct()) Walk(root);
        foreach (var value in FilteredParameterRows.SelectMany(row => row.Values)) value.IsCollected = State(value.ElementIds);
        OnPropertyChanged(nameof(CollectorCount));
        OnPropertyChanged(nameof(IsCollectorEmpty));
        ScheduleQuantities();
    }

    /// <summary>True when parameter search should replace the tree with a flat parameter list.</summary>
    public bool IsParameterSearchActive => !string.IsNullOrWhiteSpace(ParameterSearchText);

    /// <summary>True when the grouped element tree should be displayed.</summary>
    public bool IsTreeVisible => !IsParameterSearchActive;

    /// <summary>Current selection total.</summary>
    [ObservableProperty]
    private int totalCount;

    /// <summary>Search text used to filter category and family names.</summary>
    [ObservableProperty]
    private string searchText = string.Empty;

    /// <summary>Selected category filter. The first option means all categories.</summary>
    [ObservableProperty]
    private string selectedCategoryFilter = "All categories";

    /// <summary>Search text used to filter parameter names.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsParameterSearchActive))]
    [NotifyPropertyChangedFor(nameof(IsTreeVisible))]
    private string parameterSearchText = string.Empty;

    /// <summary>Search text used to filter the selected parameter's displayed values.</summary>
    [ObservableProperty]
    private string parameterValueSearchText = string.Empty;

    /// <summary>Selected parameter row whose values are displayed below the parameter list.</summary>
    [ObservableProperty]
    private ParameterRowViewModel? selectedParameter;

    /// <summary>Active node used by toolbar commands.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddToCollectorCommand))]
    private FilterNodeViewModel? selectedNode;

    /// <summary>Status text displayed at the bottom of the pane.</summary>
    [ObservableProperty]
    private string statusText = "Нет элементов";

    /// <summary>Use the current Revit selection as the element source.</summary>
    [ObservableProperty]
    private bool useSelectedElements = true;

    /// <summary>Use all selectable elements visible in the active view as the element source.</summary>
    [ObservableProperty]
    private bool useCurrentViewElements;

    /// <summary>Enable lightweight class/name filtering before parameter analysis.</summary>
    [ObservableProperty]
    private bool usePreFilter;

    [ObservableProperty]
    private bool preFilterRebar = true;

    [ObservableProperty]
    private bool preFilterWalls = true;

    [ObservableProperty]
    private bool preFilterFloors = true;

    [ObservableProperty]
    private bool preFilterFoundations = true;

    [ObservableProperty]
    private bool preFilterGenericModels = true;

    partial void OnSearchTextChanged(string value)
    {
        ScheduleFilter();
    }

    partial void OnSelectedCategoryFilterChanged(string value)
    {
        ScheduleFilter();
    }

    partial void OnParameterSearchTextChanged(string value)
    {
        ScheduleFilter();
    }

    partial void OnSelectedParameterChanged(ParameterRowViewModel? value)
    {
        _activeValue = null;
        ApplyParameterValueFilter();
    }

    partial void OnParameterValueSearchTextChanged(string value)
    {
        ScheduleFilter();
    }

    partial void OnUseSelectedElementsChanged(bool value)
    {
        if (!value)
        {
            if (!UseCurrentViewElements)
            {
                UseSelectedElements = true;
            }

            return;
        }

        if (UseCurrentViewElements)
        {
            UseCurrentViewElements = false;
        }

        _host.SetElementSource(FilterElementSource.SelectedElements);
        _ = RefreshAsync();
    }

    partial void OnUseCurrentViewElementsChanged(bool value)
    {
        if (!value)
        {
            if (!UseSelectedElements)
            {
                UseCurrentViewElements = true;
            }

            return;
        }

        if (UseSelectedElements)
        {
            UseSelectedElements = false;
        }

        _host.SetElementSource(FilterElementSource.CurrentView);
        _ = RefreshAsync();
    }

    partial void OnUsePreFilterChanged(bool value)
    {
        UpdatePreFilterOptions();
    }

    partial void OnPreFilterWallsChanged(bool value)
    {
        UpdatePreFilterOptions();
    }

    partial void OnPreFilterFloorsChanged(bool value)
    {
        UpdatePreFilterOptions();
    }

    partial void OnPreFilterFoundationsChanged(bool value)
    {
        UpdatePreFilterOptions();
    }

    partial void OnPreFilterGenericModelsChanged(bool value)
    {
        UpdatePreFilterOptions();
    }

    partial void OnPreFilterRebarChanged(bool value)
    {
        UpdatePreFilterOptions();
    }

    /// <summary>Selects elements that have the clicked parameter value.</summary>
    [RelayCommand]
    private async Task SelectParameterValueAsync(ParameterValueViewModel? value)
    {
        if (value is null || value.ElementIds.Count == 0)
        {
            return;
        }

        await _host.SelectAsync(value.ElementIds).ConfigureAwait(true);
        StatusText = $"{value.Value}: {value.Count}";
    }

    /// <summary>Refreshes the tree from the configured Revit element source.</summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        var snapshot = UseCurrentViewElements
            ? await _host.RefreshActiveViewElementsAsync().ConfigureAwait(true)
            : await _host.RefreshSelectionAsync().ConfigureAwait(true);
        ApplySnapshot(snapshot);
        _notifications.ShowStatus($"{GetSourceLabel()} refreshed: {snapshot.TotalCount}");
    }

    /// <summary>Loads all selectable elements visible in the active Revit view without changing selection.</summary>
    [RelayCommand]
    private async Task LoadActiveViewAsync()
    {
        if (!UseCurrentViewElements)
        {
            UseCurrentViewElements = true;
            return;
        }

        var snapshot = await _host.RefreshActiveViewElementsAsync().ConfigureAwait(true);
        ApplySnapshot(snapshot);

        StatusText = $"Текущий вид: {snapshot.TotalCount}";
    }

    /// <summary>Makes a clicked tree row active without changing the Revit selection.</summary>
    [RelayCommand]
    private void ActivateNode(FilterNodeViewModel? node)
    {
        if (node is null)
        {
            return;
        }

        SelectNode(node);
        StatusText = $"{node.Name}: {node.Count}";
    }

    /// <summary>Selects elements represented by the active group.</summary>
    [RelayCommand(CanExecute = nameof(HasActionTarget))]
    private async Task SelectAsync()
    {
        var ids = GetActionElementIds();
        if (ids.Count == 0)
        {
            return;
        }

        await _host.SelectAsync(ids).ConfigureAwait(true);
        StatusText = $"Выделено: {ids.Count}";
    }

    /// <summary>Isolates elements represented by the active group in the active view.</summary>
    [RelayCommand(CanExecute = nameof(HasActionTarget))]
    private async Task IsolateAsync()
    {
        var ids = GetActionElementIds();
        if (ids.Count == 0)
        {
            return;
        }

        await _host.IsolateAsync(ids).ConfigureAwait(true);
        StatusText = $"Изолировано: {ids.Count}";
    }

    /// <summary>Clears temporary isolate mode in the active Revit view.</summary>
    [RelayCommand]
    private async Task ClearIsolationAsync()
    {
        await _host.ClearIsolationAsync().ConfigureAwait(true);
        StatusText = "Изоляция отменена";
    }

    /// <summary>Adds the active scope as a complete logical condition.</summary>
    [RelayCommand(CanExecute = nameof(HasActionTarget))]
    private void AddToCollector()
    {
        var name = IsParameterSearchActive ? SelectedParameter?.Name : SelectedNode?.Name;
        ToggleSet(name ?? "Результаты поиска", SelectedNode?.Kind ?? FilterNodeKind.ParameterValue,
            GetActionElementIds(), false, SelectedNode?.ParentPath ?? string.Empty);
    }

    /// <summary>Selects all unique elements currently stored in the visual collector.</summary>
    [RelayCommand]
    private async Task SelectCollectorAsync()
    {
        var ids = GetCollectorElementIds();
        if (ids.Count == 0)
        {
            await _host.ClearSelectionAsync().ConfigureAwait(true);
            StatusText = IsCollectorEmpty ? "Коллектор пуст" : "Совпадений нет. Выделение снято.";
            return;
        }

        await _host.SelectAsync(ids).ConfigureAwait(true);
        StatusText = $"Выделено из коллектора: {ids.Count}";
    }

    /// <summary>Isolates all unique elements currently stored in the visual collector.</summary>
    [RelayCommand]
    private async Task IsolateCollectorAsync()
    {
        var ids = GetCollectorElementIds();
        if (ids.Count == 0)
        {
            StatusText = IsCollectorEmpty ? "Коллектор пуст" : "Совпадений нет. Изоляция не изменена.";
            return;
        }

        await _host.IsolateAsync(ids).ConfigureAwait(true);
        StatusText = $"Изолировано из коллектора: {ids.Count}";
    }

    /// <summary>Clears the visual collector.</summary>
    [RelayCommand]
    private void ClearCollector()
    {
        CollectorItems.Clear();
        UpdateCollectedStates();
        StatusText = "Коллектор очищен";
    }

    private bool HasSelectedNode() => SelectedNode is not null && SelectedNode.ElementIds.Count > 0;

    private bool HasActionTarget() => GetActionElementIds().Count > 0;

    private IReadOnlyCollection<int> GetActionElementIds()
    {
        if (IsParameterSearchActive)
        {
            if (_activeValue is not null) return _activeValue.ElementIds;
            IEnumerable<ParameterValueViewModel> values = SelectedParameter is not null
                ? SelectedParameterValues
                : FilteredParameterRows.SelectMany(parameter => parameter.Values).Where(PassesParameterValueFilter);

            return values
                .SelectMany(value => value.ElementIds)
                .Distinct()
                .OrderBy(id => id)
                .ToList();
        }

        if (SelectedNode is not null && SelectedNode.ElementIds.Count > 0)
        {
            return SelectedNode.ElementIds;
        }

        return FilteredRoots
            .SelectMany(root => root.ElementIds)
            .Distinct()
            .OrderBy(id => id)
            .ToList();
    }

    private IReadOnlyCollection<int> GetCollectorElementIds()
    {
        if (CollectorItems.Count == 0) return Array.Empty<int>();
        var ids = new HashSet<int>(CollectorItems[0].ElementIds);
        foreach (var item in CollectorItems.Skip(1))
        {
            if (UseCollectorIntersection) ids.IntersectWith(item.ElementIds);
            else ids.UnionWith(item.ElementIds);
        }
        return ids.OrderBy(id => id).ToList();
    }

    private void OnSelectionSnapshotChanged(object? sender, SelectionSnapshot snapshot)
    {
        AppDispatcher.Invoke(() => ApplySnapshot(snapshot));
    }

    private void ApplySnapshot(SelectionSnapshot snapshot)
    {
        Roots.Clear();
        foreach (var root in snapshot.Roots.Select(node => new FilterNodeViewModel(node)))
        {
            root.SetParentPath(string.Empty);
            Roots.Add(root);
        }

        RebuildCategoryFilters();
        TotalCount = snapshot.TotalCount;
        StatusText = snapshot.TotalCount == 0 ? $"No elements in {GetSourceLabel().ToLowerInvariant()}" : $"{GetSourceLabel()}: {snapshot.TotalCount}";
        ApplyFilter();
        ScheduleQuantities(force: true);
    }

    private string GetSourceLabel()
    {
        return UseCurrentViewElements ? "Текущий вид" : "Выбранные элементы";
    }

    private void UpdatePreFilterOptions()
    {
        _host.SetPreFilterOptions(new ElementPreFilterOptions(
            UsePreFilter,
            PreFilterRebar,
            PreFilterWalls,
            PreFilterFloors,
            PreFilterFoundations,
            PreFilterGenericModels));
    }

    private void ApplyFilter()
    {
        _filterTimer.Stop();
        ClearSelectedNode();
        FilteredRoots.Clear();
        var query = SearchText.Trim();
        var parameterQuery = ParameterSearchText.Trim();
        var valueQuery = ParameterValueSearchText.Trim();
        bool hasSearch = query.Length > 0 || parameterQuery.Length > 0 || valueQuery.Length > 0;

        var roots = Roots.Where(PassesCategoryFilter).ToList();
        if (parameterQuery.Length > 0 || valueQuery.Length > 0)
        {
            foreach (var result in ParameterSearchResults.Build(roots.Select(root => root.Model), query, parameterQuery, valueQuery))
            {
                var filtered = new FilterNodeViewModel(result, expandAll: true);
                filtered.SetParentPath(string.Empty);
                FilteredRoots.Add(filtered);
            }
        }
        else
        {
            foreach (var root in roots)
            {
                var filtered = hasSearch ? root.Filter(query, parameterQuery, valueQuery) : root;
                if (filtered is not null) FilteredRoots.Add(filtered);
            }
        }

        UpdateCollectedStates();
        SelectCommand.NotifyCanExecuteChanged();
        IsolateCommand.NotifyCanExecuteChanged();
        AddToCollectorCommand.NotifyCanExecuteChanged();
    }

    private bool PassesCategoryFilter(FilterNodeViewModel root)
    {
        return string.IsNullOrWhiteSpace(SelectedCategoryFilter)
            || SelectedCategoryFilter == "All categories"
            || string.Equals(root.Name, SelectedCategoryFilter, StringComparison.CurrentCultureIgnoreCase);
    }

    private void RebuildCategoryFilters()
    {
        var previous = SelectedCategoryFilter;
        CategoryFilters.Clear();
        CategoryFilters.Add("All categories");

        foreach (var category in Roots.Select(root => root.Name).Distinct().OrderBy(name => name))
        {
            CategoryFilters.Add(category);
        }

        SelectedCategoryFilter = CategoryFilters.Contains(previous) ? previous : "All categories";
    }

    private void SelectNode(FilterNodeViewModel node)
    {
        if (SelectedNode is not null)
        {
            SelectedNode.IsSelected = false;
        }

        SelectedNode = node;
        node.IsSelected = true;
        SelectCommand.NotifyCanExecuteChanged();
        IsolateCommand.NotifyCanExecuteChanged();
    }

    private void ClearSelectedNode()
    {
        if (SelectedNode is null)
        {
            return;
        }

        SelectedNode.IsSelected = false;
        SelectedNode = null;
    }

    private void RebuildFilteredParameterRows()
    {
        var previousParameterKey = SelectedParameter?.Key;
        FilteredParameterRows.Clear();
        var query = ParameterSearchText.Trim();
        if (query.Length == 0)
        {
            SelectedParameter = null;
            return;
        }

        var rows = FilteredRoots
            .SelectMany(category => category.Children)
            .SelectMany(family => family.Children)
            .SelectMany(type => type.Parameters)
            .Where(parameter => parameter.Matches(query))
            .GroupBy(parameter => parameter.Key, StringComparer.Ordinal)
            .Select(group => CreateMergedParameterRow(group.Key, group))
            .OrderBy(parameter => parameter.Name)
            .ToList();

        foreach (var duplicates in rows.GroupBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).Where(group => group.Count() > 1))
        {
            foreach (var row in duplicates)
            {
                row.DisplayName = $"{row.Name} [ID {row.Key}]";
            }
        }

        foreach (var row in rows)
        {
            FilteredParameterRows.Add(row);
        }

        SelectedParameter = rows.FirstOrDefault(row => row.Key == previousParameterKey)
            ?? rows.FirstOrDefault();
    }

    private void ApplyParameterValueFilter()
    {
        _activeValue = null;
        foreach (var row in FilteredParameterRows)
        {
            row.VisibleValues.Clear();
            foreach (var value in row.Values.Where(PassesParameterValueFilter)) row.VisibleValues.Add(value);
        }
        SelectedParameterValues.Clear();
        if (SelectedParameter is { } parameter)
        {
            foreach (var value in parameter.Values.Where(PassesParameterValueFilter))
            {
                SelectedParameterValues.Add(value);
            }

            StatusText = $"{parameter.Name}: {SelectedParameterValues.Count} значений";
        }

        SelectCommand.NotifyCanExecuteChanged();
        IsolateCommand.NotifyCanExecuteChanged();
        AddToCollectorCommand.NotifyCanExecuteChanged();
        UpdateCollectedStates();
    }

    private bool PassesParameterValueFilter(ParameterValueViewModel value)
    {
        return value.Value.IndexOf(ParameterValueSearchText.Trim(), StringComparison.CurrentCultureIgnoreCase) >= 0;
    }

    private static ParameterRowViewModel CreateMergedParameterRow(string key, IEnumerable<ParameterRowViewModel> rows)
    {
        var parameters = rows.ToList();
        var values = parameters
            .SelectMany(row => row.Values)
            .GroupBy(value => new { value.Value, value.IsEmpty })
            .Select(group => new FilterParameterValue(
                group.Key.Value,
                group.SelectMany(value => value.ElementIds).Distinct().OrderBy(id => id).ToList())
                { IsEmpty = group.Key.IsEmpty })
            .OrderByDescending(value => value.Count)
            .ThenBy(value => value.Value)
            .ToList();

        int elementCount = values
            .SelectMany(value => value.ElementIds)
            .Distinct()
            .Count();

        return new ParameterRowViewModel(new FilterParameter(parameters[0].Name, values, elementCount) { Key = key });
    }

    private void ScheduleFilter()
    {
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void OnFilterTimerTick(object? sender, EventArgs e)
    {
        ApplyFilter();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _host.SelectionSnapshotChanged -= OnSelectionSnapshotChanged;
        _quantityCancellation?.Cancel();
        _quantityCancellation?.Dispose();
        _filterTimer.Stop();
        _filterTimer.Tick -= OnFilterTimerTick;
        _disposed = true;
    }
}
