using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ContextFilter.Core.Models;

namespace ContextFilter.UI.ViewModels;

public sealed partial class ContextFilterPaneViewModel
{
    private IReadOnlyCollection<int> _quantityIds = Array.Empty<int>();
    private readonly System.Windows.Threading.Dispatcher _quantityDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
    private CancellationTokenSource? _quantityCancellation;
    [ObservableProperty] private bool quantitiesVisible;
    [ObservableProperty] private bool volumeVisible;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CopyQuantityCommand))] private string areaText = string.Empty;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CopyQuantityCommand))] private string volumeText = string.Empty;
    [ObservableProperty] private string quantityHint = string.Empty;

    private void ScheduleQuantities(bool force = false)
    {
        if (_disposed) return;
        var ids = GetCollectorElementIds();
        if (!force && ids.SequenceEqual(_quantityIds)) return;
        _quantityIds = ids;
        _quantityCancellation?.Cancel();
        _quantityCancellation?.Dispose();
        _quantityCancellation = new CancellationTokenSource();
        AreaText = VolumeText = string.Empty;
        VolumeVisible = false;
        QuantitiesVisible = ids.Count > 0;
        QuantityHint = "Подсчёт…";
        if (ids.Count > 0) _ = RefreshQuantitiesAsync(ids, _quantityCancellation.Token);
    }

    private async Task RefreshQuantitiesAsync(IReadOnlyCollection<int> ids, CancellationToken token)
    {
        try
        {
            await Task.Delay(150, token).ConfigureAwait(false);
            var summary = await _host.GetQuantitiesAsync(ids, token).ConfigureAwait(false);
            await _quantityDispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || _disposed) return;
                QuantitiesVisible = summary.ElementCount > 0;
                VolumeVisible = summary.HasVolume;
                AreaText = FormatQuantity(summary.AreaSquareMeters);
                VolumeText = FormatQuantity(summary.VolumeCubicMeters);
                QuantityHint = $"Учтено: {summary.ElementCount} из {ids.Count}.";
                if (summary.MissingAreaCount > 0) QuantityHint += $" Без площади: {summary.MissingAreaCount}.";
                if (summary.MissingVolumeCount > 0) QuantityHint += $" Без объёма: {summary.MissingVolumeCount}.";
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            await _quantityDispatcher.InvokeAsync(() =>
            {
                if (!token.IsCancellationRequested && !_disposed) QuantityHint = "Не удалось подсчитать. Обновите данные.";
            });
        }
    }

    private static string FormatQuantity(double? value) => value?.ToString("0.########", CultureInfo.CurrentCulture) ?? string.Empty;

    private bool CanCopyQuantity(string? field) => !string.IsNullOrEmpty(field == "volume" ? VolumeText : AreaText);

    [RelayCommand(CanExecute = nameof(CanCopyQuantity))]
    private void CopyQuantity(string? field)
    {
        var text = field == "volume" ? VolumeText : AreaText;
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); StatusText = "Скопировано: " + text; }
        catch (System.Runtime.InteropServices.COMException) { StatusText = "Буфер обмена занят. Повторите копирование."; }
    }
}
