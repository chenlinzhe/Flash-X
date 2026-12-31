using System.Windows;

namespace FolderScope.Desktop;

internal static class InterfaceTheme
{
    public static ResourceDictionary Create() => new()
    {
        Source = new Uri("/FolderScope.Desktop;component/InterfaceTheme.xaml", UriKind.Relative)
    };
}
