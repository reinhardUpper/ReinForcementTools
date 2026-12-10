using Autodesk.Revit.UI;

namespace ContextFilter.Plugin.Docking;

/// <summary>
/// Stable dockable pane identifiers.
/// </summary>
public static class PaneIds
{
    /// <summary>Unique id of the context filter pane.</summary>
    public static readonly DockablePaneId ContextFilterPaneId =
        new(new Guid("5C3CFF6A-BE30-4A68-8A51-E553164BD38A"));
}
