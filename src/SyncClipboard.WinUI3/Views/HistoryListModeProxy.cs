using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace SyncClipboard.WinUI3.Views;

// x:Bind inside a DataTemplate can only reach the record and static members.
public sealed class HistoryListModeProxy : ObservableObject
{
    public static HistoryListModeProxy Current { get; } = new();

    public bool ShowLabels { get; set => SetProperty(ref field, value); } = true;
    public bool IsNarrowList { get; set => SetProperty(ref field, value); }
    public bool IsMultiSelecting { get; set => SetProperty(ref field, value); }
    public double UiScale { get; set => SetProperty(ref field, value); } = 1;

    public static Visibility RowTimeVisibility(bool narrow, bool showKeys) =>
        narrow || showKeys ? Visibility.Collapsed : Visibility.Visible;

    public double ThumbnailWidth => IsCompactListMode ? 30 : 64;
    public double ThumbnailHeight => IsCompactListMode ? 30 : 44;

    public bool IsCompactListMode
    {
        get;
        set
        {
            if (!SetProperty(ref field, value))
                return;

            OnPropertyChanged(nameof(ThumbnailWidth));
            OnPropertyChanged(nameof(ThumbnailHeight));
        }
    }
}
