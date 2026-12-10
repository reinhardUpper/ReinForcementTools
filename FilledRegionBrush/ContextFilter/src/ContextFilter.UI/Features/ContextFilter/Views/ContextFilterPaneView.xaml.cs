using System.Windows.Controls;

namespace ContextFilter.UI.Views;

/// <summary>
/// Interaction shell for the context filter pane.
/// </summary>
public partial class ContextFilterPaneView : UserControl
{
    /// <summary>Initializes the WPF component.</summary>
    public ContextFilterPaneView()
    {
        InitializeComponent();
    }

    private void OnTreeSelectionChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is not ViewModels.ContextFilterPaneViewModel model) return;
        if (e.NewValue is ViewModels.FilterNodeViewModel node) model.ActivateNodeCommand.Execute(node);
        else if (e.NewValue is ViewModels.ParameterRowViewModel parameter) model.SelectedParameter = parameter;
        else if (e.NewValue is ViewModels.ParameterValueViewModel value) model.ActivateParameterValueCommand.Execute(value);
    }
}
