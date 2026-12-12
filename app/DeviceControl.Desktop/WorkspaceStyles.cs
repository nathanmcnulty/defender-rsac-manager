using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace DeviceControl.Desktop;

internal sealed partial class WorkspaceStyles : Styles
{
    public WorkspaceStyles() => AvaloniaXamlLoader.Load(this);
}
