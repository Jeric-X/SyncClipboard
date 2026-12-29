using Avalonia.Controls;
using Avalonia.Controls.Templates;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Desktop.Views;

internal class ClipboardViewerTemplateSelector : IDataTemplate
{
    public IDataTemplate Normal { get; set; } = null!;
    public IDataTemplate Image { get; set; } = null!;

    public Control? Build(object? param) =>
        (param is HistoryRecordVM { Type: ProfileType.Image } ? Image : Normal).Build(param);

    public bool Match(object? data) => data is HistoryRecordVM;
}
