using Microsoft.UI.Xaml;
using System.ComponentModel;

namespace SyncClipboard.WinUI3.Views;

public class HistoryListModeProxy : INotifyPropertyChanged
{
    public static HistoryListModeProxy Current { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _showLabels = true;

    public bool ShowLabels
    {
        get => _showLabels;
        set
        {
            if (value == _showLabels)
                return;
            _showLabels = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowLabels)));
        }
    }

    private bool _isCompactListMode;
    private bool _isMultiSelecting;

    public bool IsNarrowList
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsNarrowList)));
        }
    }

    public static Visibility RowTimeVisibility(bool narrow, bool showKeys) =>
        narrow || showKeys ? Visibility.Collapsed : Visibility.Visible;

    public double ThumbnailWidth => IsCompactListMode ? 30 : 64;
    public double ThumbnailHeight => IsCompactListMode ? 30 : 44;

    public bool IsCompactListMode
    {
        get => _isCompactListMode;
        set
        {
            if (_isCompactListMode == value)
            {
                return;
            }

            _isCompactListMode = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCompactListMode)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbnailWidth)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbnailHeight)));
        }
    }

    public bool IsMultiSelecting
    {
        get => _isMultiSelecting;
        set
        {
            if (_isMultiSelecting == value)
            {
                return;
            }

            _isMultiSelecting = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsMultiSelecting)));
        }
    }
}
