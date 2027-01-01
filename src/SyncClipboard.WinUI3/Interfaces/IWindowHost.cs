using Microsoft.UI.Xaml;

namespace SyncClipboard.WinUI3.Interfaces;

internal interface IWindowProvider
{
    Window? CurrentWindow { get; }
    Window GetOrCreateWindow();
}
