using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace SyncClipboard.WinUI3.Views;

// x:Bind inside a DataTemplate can only reach the record and static members.
public sealed partial class HistoryListModeProxy : ObservableObject
{
    public static HistoryListModeProxy Current { get; } = new();

    [ObservableProperty]
    public partial bool ShowLabels { get; set; } = true;

    [ObservableProperty]
    public partial bool IsNarrowList { get; set; }

    [ObservableProperty]
    public partial bool IsMultiSelecting { get; set; }

    [ObservableProperty]
    public partial double UiScale { get; set; } = 1;

    public static Visibility RowTimeVisibility(bool narrow, bool showKeys) =>
        narrow || showKeys ? Visibility.Collapsed : Visibility.Visible;

    public double ThumbnailWidth => IsCompactListMode ? 30 : 64;
    public double ThumbnailHeight => IsCompactListMode ? 30 : 44;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ThumbnailWidth), nameof(ThumbnailHeight))]
    public partial bool IsCompactListMode { get; set; }
}
