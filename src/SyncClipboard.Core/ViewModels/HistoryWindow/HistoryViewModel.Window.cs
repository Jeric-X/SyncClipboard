using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.UserConfigs;

namespace SyncClipboard.Core.ViewModels;

public partial class HistoryViewModel
{
    private int _modalOperations;
    private bool _remainWindowForFolderPicker;
    public bool HasModalOperation => _modalOperations > 0;

    public IDisposable HoldForNativeFolderPicker()
    {
        _remainWindowForFolderPicker = true;
        return new ScopeGuard(() => _remainWindowForFolderPicker = false);
    }

    public IDisposable HoldForModalOperation()
    {
        _modalOperations++;
        return new ScopeGuard(() => _modalOperations--);
    }

    public int Width
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().Width;
        set => runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { Width = value });
    }

    public int Height
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().Height;
        set => runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { Height = value });
    }

    public bool IsTopmost
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().IsTopmost;
        set
        {
            if (value == IsTopmost)
                return;

            window?.SetTopmost(value);
            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { IsTopmost = value });
            OnPropertyChanged(nameof(IsTopmost));
        }
    }

    public bool ScrollToTopOnReopen
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().ScrollToTopOnReopen;
        set => runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { ScrollToTopOnReopen = value });
    }

    public bool CloseWhenLostFocus
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().CloseWhenLostFocus;
        set => runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { CloseWhenLostFocus = value });
    }

    public bool ShowSyncState
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().ShowSyncState;
        set
        {
            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { ShowSyncState = value });
            OnPropertyChanged(nameof(ShowSyncState));
            OnPropertyChanged(nameof(ShowSyncStateIndicator));
        }
    }

    public static IReadOnlyList<(int Percent, string Text)> UiScaleOptions { get; } =
        HistoryWindowConfig.UiScalePresets.Select(percent => (percent, $"{percent}%")).ToArray();

    public int UiScalePercent
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().UiScalePercent;
        set
        {
            var settings = runtimeConfig.GetConfig<HistoryWindowConfig>();
            var updated = settings with { UiScalePercent = value };
            if (updated.UiScalePercent == settings.UiScalePercent)
                return;

            OnPropertyChanging();
            runtimeConfig.SetConfig(updated);
            OnPropertyChanged();
        }
    }

    private void StepUiScale(bool increase)
    {
        var current = UiScalePercent;
        var presets = HistoryWindowConfig.UiScalePresets;
        UiScalePercent = increase
            ? presets.FirstOrDefault(percent => percent > current, current)
            : presets.LastOrDefault(percent => percent < current, current);
    }

    public bool ShowPreviewPanel
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().ShowPreviewPanel;
        set
        {
            if (ShowPreviewPanel == value)
                return;

            OnPropertyChanging(nameof(ShowPreviewPanel));
            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { ShowPreviewPanel = value });
            OnPropertyChanged(nameof(ShowPreviewPanel));
            OnPropertyChanged(nameof(IsCompactListMode));
            OnPropertyChanged(nameof(ShowImageGallery));
            OnPropertyChanged(nameof(ShowSyncStateIndicator));
        }
    }

    private (long PointerId, double StartX, int StartWidth, int Width)? _splitterDrag;
    public bool IsDraggingSplitter => _splitterDrag is not null;

    private static int ClampListWidth(int width, double available) =>
        Math.Clamp(width, 150, Math.Max(150, (int)available - 300));

    public int GetListViewWidth(double available) =>
        ClampListWidth(_splitterDrag?.Width ?? runtimeConfig.GetConfig<HistoryWindowConfig>().ListViewWidth, available);

    public void BeginSplitterDrag(long pointerId, double x, double width) =>
        _splitterDrag = (pointerId, x, (int)width, (int)width);

    public int? MoveSplitter(long pointerId, double x, double available)
    {
        if (_splitterDrag is not { } drag || drag.PointerId != pointerId)
            return null;

        drag.Width = ClampListWidth(drag.StartWidth + (int)(x - drag.StartX), available);
        _splitterDrag = drag;
        return drag.Width;
    }

    public bool EndSplitterDrag(long pointerId)
    {
        if (_splitterDrag is not { } drag || drag.PointerId != pointerId)
            return false;

        _splitterDrag = null;
        // A click on a narrow window's clamped divider must preserve the wider saved preference.
        if (drag.Width != drag.StartWidth)
        {
            var settings = runtimeConfig.GetConfig<HistoryWindowConfig>();
            if (settings.ListViewWidth != drag.Width)
                runtimeConfig.SetConfig(settings with { ListViewWidth = drag.Width });
        }
        return true;
    }

    public HistoryListMode ListMode
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().ListMode;
        set
        {
            var settings = runtimeConfig.GetConfig<HistoryWindowConfig>();
            if (settings.ListMode == value)
                return;

            OnPropertyChanging(nameof(ListMode));
            runtimeConfig.SetConfig(settings with { ListMode = value });
            OnPropertyChanged(nameof(ListMode));
            OnPropertyChanged(nameof(IsCompactListMode));
            OnPropertyChanged(nameof(ShowImageGallery));
        }
    }

    public bool IsCompactListMode => ListMode switch
    {
        HistoryListMode.SingleLine => true,
        HistoryListMode.MultiLine => false,
        _ => ShowPreviewPanel
    };

    public bool ShowImageGallery => Filters.Categories.IsImageOnly && !IsCompactListMode;

    /// <summary>
    /// 是否显示同步状态指示器（ShowSyncState 为 true 且 ShowPreviewPanel 为 false）
    /// </summary>
    public bool ShowSyncStateIndicator => ShowSyncState && !ShowPreviewPanel;

    public IReadOnlyList<(HistoryListMode Mode, string Text)> ListModeOptions { get; } =
    [
        (HistoryListMode.MultiLine, Strings.HistoryListMultiLine),
        (HistoryListMode.SingleLine, Strings.HistoryListSingleLine),
        (HistoryListMode.SingleLineWhenPreview, Strings.HistoryListSingleLineWhenPreview)
    ];

    [RelayCommand]
    public void TogglePreviewPanel()
    {
        ShowPreviewPanel = !ShowPreviewPanel;
    }

    [RelayCommand]
    public void Close()
    {
        window?.Hide();
    }

    public void OnWindowShown()
    {
        if (!OperatingSystem.IsLinux())
        {
            _foregroundWindowTrackingService.SetHistoryWindow(window.GetNativeWindowInfo());
        }
        if (ScrollToTopOnReopen)
        {
            ScrollToTop();
        }
    }

    public void OnBeforeShownWindow()
    {
        Filters.Categories.CloseSettings();
        CapturePasteTargetBeforeShowingHistory();
    }

    private void CapturePasteTargetBeforeShowingHistory()
    {
        _foregroundWindowTrackingService.CaptureCurrentForegroundWindow();
    }

    public void ShowWithAutoPosition()
    {
        OnBeforeShownWindow();

        var wasVisible = window.IsVisible;
        if (wasVisible)
        {
            Placement.Reposition(window);
        }
        else if (!Placement.Reposition(window) && !_hasShownWindow)
        {
            window.CenterOnScreen(Width, Height);
        }

        window.Show(activate: true);
        window.FocusSearch();
        OnWindowShown();
        _hasShownWindow = true;
    }

    public void SwitchVisible()
    {
        if (window.IsVisible)
        {
            window.Hide();
            return;
        }

        ShowWithAutoPosition();
    }

    public void OnGotFocus()
    {
        _remainWindowForViewDetail = false;
    }

    private bool _remainWindowForViewDetail = false;

    public void OnLostFocus()
    {
        ResetShortcutState();
        if (!_remainWindowForFolderPicker && !_remainWindowForViewDetail && !IsTopmost && CloseWhenLostFocus)
        {
            window.Hide();
        }
    }
}
