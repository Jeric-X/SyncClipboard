using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace SyncClipboard.Desktop.Interfaces;

internal interface IWindowProvider
{
    Window? CurrentWindow { get; }
    Window GetOrCreateWindow();
}

internal interface ITopLevelResourceHost
{
    IClipboard Clipboard { get; }
    IStorageProvider StorageProvider { get; }
}
