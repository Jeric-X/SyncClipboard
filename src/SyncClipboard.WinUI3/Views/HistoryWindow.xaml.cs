using SyncClipboard.Core.Utilities.History;
using SyncClipboard.WinUI3.Services;
using Microsoft.Extensions.DependencyInjection;
using CommunityToolkit.WinUI.Converters;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SyncClipboard.Core;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.WinUI3.Utilities;
using SyncClipboard.WinUI3.ValueConverters;
using SyncClipboard.WinUI3.Win32;
using System;
using System.Collections.Specialized;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WinUIEx;
using XamlWindowSizeChangedEventArgs = Microsoft.UI.Xaml.WindowSizeChangedEventArgs;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace SyncClipboard.WinUI3.Views;

public sealed partial class HistoryWindow : Window, IHistoryWindow, IDisposable
{
    public async void ShowTagPicker()
    {
        if (_viewModel.HasModalOperation || _viewModel.IsMultiSelecting || _viewModel.SelectedItem is not { } record)
            return;

        using var hold = _viewModel.HoldForModalOperation();
        try
        {
            var picker = await _viewModel.CreateTagPickerAsync(record.Key);
            if (picker is null || _viewModel.IsMultiSelecting || _viewModel.SelectedItem?.Key != record.Key
                || _disposed || !((IWindow)this).IsVisible)
                return;

            ScrollToSelectedItem();
            _ListView.UpdateLayout();
            var anchor = _ListView.ContainerFromItem(_viewModel.SelectedItem) as FrameworkElement ?? _ListView;
            var view = new HistoryTagPickerView(picker);
            var flyout = view.ShowAt(anchor);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void SelectionChanged(object? _, PropertyChangedEventArgs args)
            {
                if (_viewModel.SelectedItem?.Key != record.Key || _viewModel.IsMultiSelecting)
                    flyout.Hide();
            }
            _viewModel.PropertyChanged += SelectionChanged;
            flyout.Closed += (_, _) => closed.TrySetResult();
            try
            {
                await closed.Task;
            }
            finally
            {
                _viewModel.PropertyChanged -= SelectionChanged;
            }
            if (view.ClosedByKeyboard && ((IWindow)this).IsVisible && ((IWindow)this).IsActive)
                _SearchTextBox.Focus(FocusState.Keyboard);
        }
        catch (Exception ex)
        {
            await new WinUIDialog(this).ShowMessageAsync(Strings.HistoryTagsEdit, ex.Message);
        }
    }

    public void NavigateTagFilter(bool forward) =>
        HistoryTagNavigation.Navigate(_TagFilterItems, _TagFilterScroll, _viewModel, forward);

    public void NavigateTagFilterVertically(bool down) =>
        HistoryTagNavigation.Navigate(_TagFilterItems, _TagFilterScroll, _viewModel, down, vertical: true);

    private void TagFilterScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(_TagFilterScroll).Properties;
        if (properties.IsHorizontalMouseWheel || properties.MouseWheelDelta == 0)
            return;
        _tagNavigation.ScrollByWheel(_TagFilterItems, _TagFilterScroll, properties.MouseWheelDelta / 120d);
        e.Handled = true;
    }

    private bool _tagsExpanded;
    private readonly HistoryTagNavigation _tagNavigation = new();

    private void TagFilterItems_LayoutUpdated(object? _, object __)
    {
        if (_TagFilterItems.ItemsPanelRoot is not { } panel)
            return;

        var rowLimit = _tagsExpanded ? 3 : 1;
        var rows = 0;
        var rowTop = double.NegativeInfinity;
        var height = 0d;
        foreach (var child in panel.Children.OfType<FrameworkElement>())
        {
            var bounds = LayoutInformation.GetLayoutSlot(child);
            if (bounds.Height <= 0)
                continue;
            if (bounds.Y > rowTop + 0.5)
            {
                if (++rows > rowLimit)
                    break;
                rowTop = bounds.Y;
            }
            height = Math.Max(height, bounds.Bottom);
        }

        if (rows <= 1 && _tagsExpanded)
            SetTagsExpanded(false);
        _ExpandTagsButton.Visibility = rows > 1 ? Visibility.Visible : Visibility.Collapsed;

        var maxHeight = rows > rowLimit ? height : double.PositiveInfinity;
        if (Math.Abs(_TagFilterScroll.MaxHeight - maxHeight) > 0.5)
            _TagFilterScroll.MaxHeight = maxHeight;

        _tagNavigation.KeepSelectionVisible(_TagFilterItems, _TagFilterScroll);
    }

    private void ExpandTags_Click(object _, RoutedEventArgs __) => ToggleTagBarExpanded();

    public void ToggleTagBarExpanded()
    {
        if (_ExpandTagsButton.Visibility != Visibility.Visible)
            return;
        SetTagsExpanded(!_tagsExpanded);
        TagFilterItems_LayoutUpdated(this, EventArgs.Empty);
    }

    private void SetTagsExpanded(bool expanded)
    {
        _tagsExpanded = expanded;
        _ExpandTagsIcon.Glyph = expanded ? "\uE70E" : "\uE70D";
        var label = expanded ? Strings.HistoryTagsCollapse : Strings.HistoryTagsExpand;
        ToolTipService.SetToolTip(_ExpandTagsButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_ExpandTagsButton, label);
    }

    private readonly HistoryViewModel _viewModel;
    public HistoryViewModel ViewModel => _viewModel;
    private bool _windowLoaded = false;
    private readonly MultiTimesEventSimulator _historyItemEvents = new(TimeSpan.FromMilliseconds(300));
    private readonly MultiTimesEventSimulator _imageClickEvents = new(TimeSpan.FromMilliseconds(300));
    private HistoryRecordVM? _lastHistoryClickRecord;
    private HistoryRecordVM? _lastImageClickRecord;
    private readonly WindowManager _windowManger;
    private ScrollViewer? _scrollViewer = null;
    private readonly ICaretPositionProvider _caretPositionProvider;
    private readonly ILogger _logger;
    private readonly PointerEventHandler _listViewItemPointerPressedHandler;
    private readonly PointerEventHandler _listViewItemPointerReleasedHandler;
    private readonly PointerEventHandler _listViewItemPointerExitedHandler;
    private readonly TypedEventHandler<UIElement, ContextRequestedEventArgs> _listViewItemContextRequestedHandler;
    private bool _isActive;
    private bool _disposed;

    public HistoryWindow(ConfigManager configManager, HistoryViewModel viewModel, ICaretPositionProvider caretPositionProvider, ILogger logger)
    {
        _viewModel = viewModel;
        _windowManger = WindowManager.Get(this);
        _caretPositionProvider = caretPositionProvider;
        _logger = logger;
        _listViewItemPointerPressedHandler = ListViewItem_PointerPressed;
        _listViewItemPointerReleasedHandler = ListViewItem_PointerReleased;
        _listViewItemPointerExitedHandler = ListViewItem_PointerExited;
        _listViewItemContextRequestedHandler = ListViewItem_ContextRequested;
        this.ResizeDip(_viewModel.Width, _viewModel.Height);

        InitializeComponent();
        // 首次激活窗口时 x:Bind 才会初始化，避免隐藏期间加载动画一直运行。
        _LoadingProgressRing.IsActive = false;

        _PreviewPanel.TitleEditRequested += async record => await EditTitleAsync(record);
        _TagFilterItems.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(TagFilterScroll_PointerWheelChanged), true);
        _TagFilterScroll.ViewChanged += (_, e) =>
        {
            if (!e.IsIntermediate)
                _tagNavigation.SnapToRow(_TagFilterItems, _TagFilterScroll);
        };

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(_TitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
        this.SetTitleBarButtonForegroundColor();
        _TitleBar.Loaded += (_, _) => SetNonClientPointerSource();
        _SearchArea.SizeChanged += (_, _) => SetNonClientPointerSource();

        this.SizeChanged += HistoryWindow_SizeChanged;

        configManager.GetAndListenConfig<ProgramConfig>(config => this.SetTheme(config.Theme));

        this.Closed += OnHistoryWindowClosed;

        this.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                _isActive = false;
                ResetPointerInteractionState();
                _viewModel.OnLostFocus();
            }
            else
            {
                _isActive = true;
                _viewModel.OnGotFocus();
                _SearchTextBox.Focus(FocusState.Programmatic);
            }
        };

        _imageClickEvents[2] += () =>
        {
            if (_lastImageClickRecord is { } record)
                _viewModel.HandleImageDoubleClick(record);
        };

        _historyItemEvents[2] += () =>
        {
            if (_lastHistoryClickRecord is { } record)
                _viewModel.HandleItemDoubleClick(record);
        };

        _MainContentGrid.SizeChanged += (_, _) => UpdateBrowserLayout();
        _ListView.SizeChanged += (_, e) =>
        {
            HistoryListModeProxy.Current.IsNarrowList = e.NewSize.Width < 240;
            UpdateGalleryColumns();
        };
        _viewModel.Categories.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(HistoryCategoriesViewModel.SelectedOption) && _viewModel.Categories.SelectedOption is { } selected)
                _Categories.ScrollIntoView(selected);
        };
        _HistoryWindowGrid.SizeChanged += (_, _) => UpdateBrowserLayout();
        _ListView.LayoutUpdated += (_, _) => _viewModel.RefreshQuickActionHints();
        _ListView.SizeChanged += OnListViewSizeChanged;

        InitializeScrollWatcher();

        this.SetTopmost(_viewModel.IsTopmost);

        ApplyFontScale(_viewModel.FontScalePercent);
        ApplyCompactListMode(_viewModel.IsCompactListMode);
        _viewModel.PropertyChanging += (_, e) =>
        {
            if (e.PropertyName is nameof(HistoryViewModel.ShowPreviewPanel) or nameof(HistoryViewModel.CompactListWhenPreview))
                HistoryListScrollAnchor.PreserveSelectedItemPosition(_ListView, _scrollViewer);
        };
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        ((INotifyCollectionChanged)_viewModel.VisibleSelectedItems).CollectionChanged += OnVisibleSelectedItemsCollectionChanged;
        ApplyListViewSelectionMode();
        UpdateSelectAllIcon();
        UpdateToggleStarIcon();
        UpdateListViewWidthForPreview(); // 初始化时设置ListView宽度
        UpdateBrowserMode();
        _ = _viewModel.Init(this);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HistoryViewModel.FontScalePercent):
                ApplyFontScale(_viewModel.FontScalePercent);
                break;
            case nameof(HistoryViewModel.ShowPreviewPanel):
                UpdateListViewWidthForPreview();
                break;
            case nameof(HistoryViewModel.ShowImageGallery):
                UpdateBrowserMode();
                break;
            case nameof(HistoryViewModel.ListViewWidth):
                ApplyListViewWidth();
                break;
            case nameof(HistoryViewModel.IsCompactListMode):
                ApplyCompactListMode(_viewModel.IsCompactListMode);
                break;
            case nameof(HistoryViewModel.IsMultiSelecting):
                ApplyListViewSelectionMode();
                break;
            case nameof(HistoryViewModel.IsCurrentFilterFullySelected):
                UpdateSelectAllIcon();
                break;
            case nameof(HistoryViewModel.AreSelectedRecordsStarred):
                UpdateToggleStarIcon();
                break;
            default:
                break;
        }
    }

    private void ApplyListViewWidth()
    {
        if (_viewModel.ShowPreviewPanel)
            UpdateBrowserLayout();
    }

    private void ApplyListViewSelectionMode()
    {
        // Detach before changing mode so the control cannot clear the preview in the VM.
        _ListView.ClearValue(ListView.SelectedItemProperty);
        HistoryListModeProxy.Current.IsMultiSelecting = _viewModel.IsMultiSelecting;
        var selectionMode = _viewModel.IsMultiSelecting
            ? ListViewSelectionMode.Multiple
            : ListViewSelectionMode.Single;
        if (_ListView.SelectionMode != selectionMode)
            _ListView.SelectionMode = selectionMode;

        if (selectionMode == ListViewSelectionMode.Multiple)
            ApplyVisibleSelectionSnapshot();
        else
            _ListView.SetBinding(ListView.SelectedItemProperty, new Binding
            {
                Source = _viewModel,
                Path = new PropertyPath(nameof(HistoryViewModel.SelectedItem)),
                Mode = BindingMode.TwoWay
            });
    }

    private void ApplyCompactListMode(bool isCompactListMode)
    {
        HistoryListModeProxy.Current.IsCompactListMode = isCompactListMode;
    }

    private void UpdateListViewWidthForPreview()
    {
        if (_viewModel.ShowPreviewPanel)
        {
            // 预览面板显示时，ListView固定宽度，预览面板填充剩余空间
            _MainContentGrid.ColumnDefinitions[0].Width = new GridLength(0, GridUnitType.Auto);
            _MainContentGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            UpdateBrowserLayout();
        }
        else
        {
            // 预览面板关闭时，ListView填充整个Grid，预览面板列不占空间
            _MainContentGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            _MainContentGrid.ColumnDefinitions[2].Width = new GridLength(0, GridUnitType.Auto);
            _ListView.Width = double.NaN;
            UpdateBrowserLayout();
        }
    }

    private void ApplyFontScale(int scalePercent)
    {
        ((FontScaleProxy)_HistoryWindowGrid.Resources[nameof(FontScaleProxy)]).SetScale(scalePercent / 100.0);
    }

    private void FontScaleMenuItem_Click(object _0, RoutedEventArgs _1)
    {
        ((Flyout)_HistoryWindowGrid.Resources["FontScaleFlyout"]).ShowAt(_MenuButton);
    }

    private void HistoryFlyout_Opening(object? sender, object args) => _viewModel.OnPopupOpened();

    private void FontScaleFlyout_Opening(object sender, object _)
    {
        _viewModel.OnPopupOpened();
        var panel = (StackPanel)((Flyout)sender).Content;
        ((TextBlock)panel.Children[0]).Text = Strings.FontScale;
        ((NumberBox)panel.Children[1]).Value = _viewModel.FontScalePercent;
    }

    private void FontScaleNumberBox_ValueChanged(NumberBox _, NumberBoxValueChangedEventArgs args)
    {
        if (!double.IsNaN(args.NewValue))
        {
            _viewModel.FontScalePercent = (int)Math.Clamp(args.NewValue, 25, 400);
        }
    }

    private void HistoryWindow_SizeChanged(object _, XamlWindowSizeChangedEventArgs __)
    {
        if (_windowLoaded)
        {
            var centerX = this.AppWindow.Position.X + (this.AppWindow.Size.Width / 2);
            var centerY = this.AppWindow.Position.Y + (this.AppWindow.Size.Height / 2);
            var (width, height) = WindowExtention.PhysicalToDip(
                this.AppWindow.Size.Width, this.AppWindow.Size.Height,
                centerX, centerY);
            _viewModel.Width = width;
            _viewModel.Height = height;
        }
        SetNonClientPointerSource();
    }

    private void OnHistoryWindowClosed(object sender, WindowEventArgs args)
    {
        ResetPointerInteractionState();
        this.AppWindow.Hide();
        args.Handled = true;
    }

    private void Destroy()
    {
        Closed -= OnHistoryWindowClosed;
        Close();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Destroy();
        GC.SuppressFinalize(this);
    }

    bool IWindow.IsVisible => !_disposed && Visible;

    bool IWindow.IsActive => !_disposed && _isActive;

    public void Show(bool activate)
    {
        if (_disposed)
        {
            return;
        }

        if (!_windowLoaded)
        {
            SetWindowMinSize();
        }

        if (activate)
        {
            this.Activate();
            this.SetForegroundWindow();
        }
        else
        {
            AppWindow.Show(false);
        }

        if (!_windowLoaded)
        {
            _windowLoaded = true;
        }
    }

    public void Hide()
    {
        if (_disposed)
        {
            return;
        }

        ResetPointerInteractionState();
        AppWindow.Hide();
    }

    public void CenterOnScreen(int width, int height)
    {
        if (_disposed)
        {
            return;
        }

        this.CenterOnScreenDip(width, height);
    }

    public void FocusSearch()
    {
        if (_disposed)
        {
            return;
        }

        _SearchTextBox.Focus(FocusState.Programmatic);
        _SearchTextBox.SelectAll();
    }

    private void ResetPointerInteractionState()
    {
        _viewModel.CancelMultiSelectLongPress();
    }

    private async void PasteButtonClicked(object sender, RoutedEventArgs _)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is HistoryRecordVM record)
        {
            await _viewModel.HandleCopyButtonAsync(record, true);
        }
    }

    private void DownloadButtonClicked(object sender, RoutedEventArgs _)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is HistoryRecordVM record)
        {
            _viewModel.DownloadRemoteProfileCommand.Execute(record);
        }
    }

    private void CancelDownloadButtonClicked(object sender, RoutedEventArgs _)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is HistoryRecordVM record)
        {
            _viewModel.CancelDownloadCommand.Execute(record);
        }
    }

    private void DeleteButtonClicked(object sender, RoutedEventArgs _)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is HistoryRecordVM record)
        {
            _viewModel.DeleteItem(record);
        }
    }

    private void OnListViewSizeChanged(object _, SizeChangedEventArgs e)
    {
        // 动态计算InfoBar的位置，距离底部20%高度
        var listViewHeight = e.NewSize.Height;
        var bottomMargin = listViewHeight * 0.2;
        _InfoBar.Margin = new Thickness(0, 0, 0, bottomMargin);
    }

    private void StarButtonClicked(object sender, RoutedEventArgs _)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is HistoryRecordVM record)
        {
            _viewModel.ChangeStarStatus(record);
        }
    }

    private void UploadButtonClicked(object sender, RoutedEventArgs _)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is HistoryRecordVM record)
        {
            _viewModel.UploadLocalHistoryCommand.Execute(record);
        }
    }

    private void CancelUploadButtonClicked(object sender, RoutedEventArgs _)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is HistoryRecordVM record)
        {
            _viewModel.CancelUploadCommand.Execute(record);
        }
    }

    private async void CopyButtonClicked(object sender, RoutedEventArgs _)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is HistoryRecordVM record)
        {
            await _viewModel.HandleCopyButtonAsync(record, false);
        }
    }

    private void Grid_KeyDown(object _, KeyRoutedEventArgs e)
    {
        if (_viewModel.HasModalOperation || e.Key == VirtualKey.None)
            return;

        var key = KeyboardMap.ConvertFromVirtualKey(e.Key);

        if (!key.HasValue)
        {
            _logger.Write($"WinUI3 VirtualKey '{e.Key}' is not supported by KeyboardMap. Please add mapping for this key.");
            return;
        }

        e.Handled = _viewModel.HandleKeyPress(key.Value, GetModifiers(), e.KeyStatus.WasKeyDown);
    }

    private void Grid_KeyUp(object _, KeyRoutedEventArgs e) =>
        _viewModel.HandleKeyRelease(KeyboardMap.ConvertFromVirtualKey(e.Key), GetModifiers());

    private static Hotkey GetModifiers()
    {
        var isCtrlPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var isMetaPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftWindows).HasFlag(CoreVirtualKeyStates.Down)
            || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightWindows).HasFlag(CoreVirtualKeyStates.Down);
        var isShiftPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        var isAltPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        return Hotkey.FromModifiers(isShiftPressed, isAltPressed, isCtrlPressed, isMetaPressed);
    }

    public void ScrollToSelectedItem()
    {
        if (_disposed)
        {
            return;
        }

        if (_ListView.SelectedItem != null)
        {
            _ListView.ScrollIntoView(_ListView.SelectedItem);
        }
    }

    private void ListViewItem_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ListViewItem { Content: HistoryRecordVM record } container
            || e.OriginalSource is not DependencyObject source)
            return;

        var ctrlPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var shiftPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        var (isPrimaryPressed, middleButtonClicked, isRightButtonPressed) = GetPointerButtonState(e, container);
        if (!isRightButtonPressed && IsInteractiveItemChild(source, container))
            return;

        e.Handled = _viewModel.HandleItemClick(
            record,
            isPrimaryPressed && ctrlPressed,
            isPrimaryPressed && shiftPressed,
            isPrimaryPressed,
            middleButtonClicked,
            isRightButtonPressed);

        if (!isPrimaryPressed)
            return;

        HandlePrimaryPointerPressed(record, source, container, e.Handled);
    }

    private static (bool IsPrimaryPressed, bool MiddleButtonClicked, bool IsRightButtonPressed) GetPointerButtonState(
        PointerRoutedEventArgs e,
        ListViewItem container)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
            return (true, false, false);

        var properties = e.GetCurrentPoint(container).Properties;
        return (properties.IsLeftButtonPressed, properties.IsMiddleButtonPressed, properties.IsRightButtonPressed);
    }

    private void HandlePrimaryPointerPressed(
        HistoryRecordVM record,
        DependencyObject source,
        ListViewItem container,
        bool handled)
    {
        var dragSource = FindItemDragSource(source, container);
        dragSource?.CanDrag = !handled;

        if (!handled)
            _viewModel.BeginMultiSelectLongPress(record);

        TrackItemClick(record, dragSource is Image);
    }

    private void TrackItemClick(HistoryRecordVM record, bool isImage)
    {
        if (isImage)
        {
            if (!ReferenceEquals(_lastImageClickRecord, record))
            {
                _lastImageClickRecord = record;
                _imageClickEvents.Reset();
            }
            _imageClickEvents.TriggerOriginalEvent();
        }
        else
        {
            if (!ReferenceEquals(_lastHistoryClickRecord, record))
            {
                _lastHistoryClickRecord = record;
                _historyItemEvents.Reset();
            }
            _historyItemEvents.TriggerOriginalEvent();
        }
    }

    private void ListViewItem_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _viewModel.CancelMultiSelectLongPress();
    }

    private void ListViewItem_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _viewModel.CancelMultiSelectLongPress();
    }

    private static bool IsInteractiveItemChild(DependencyObject source, ListViewItem container)
    {
        for (DependencyObject? current = source;
             current is not null && !ReferenceEquals(current, container);
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is Button or CheckBox)
                return true;
        }

        return false;
    }

    private static FrameworkElement? FindItemDragSource(DependencyObject source, ListViewItem container)
    {
        for (DependencyObject? current = source;
             current is not null && !ReferenceEquals(current, container);
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is Image image)
                return image;
            if (current is Grid { Name: "HistoryItemContent" } grid)
                return grid;
        }

        return null;
    }

    private async void Item_DragStarting(UIElement sender, DragStartingEventArgs e)
    {
        _viewModel.CancelMultiSelectLongPress();
        if (_viewModel.IsMultiSelecting)
        {
            e.Cancel = true;
            return;
        }

        var draggedItem = (HistoryRecordVM)((FrameworkElement)sender).DataContext;
        if (draggedItem == null)
        {
            e.Cancel = true;
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            await DragUiHelper.SetDragIconAsync(e.DragUI, draggedItem);
            var success = await _viewModel.FillDragPackage(e.Data, draggedItem);

            if (!success)
            {
                e.Cancel = true;
            }
        }
        catch (Exception ex)
        {
            AppCore.Current.Logger.Write($"Drag operation failed: {ex.Message}");
            e.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void UpdateSelectAllIcon() => _SelectAllIcon.Glyph = _viewModel.IsCurrentFilterFullySelected == true
        ? "\uE73A"
        : "\uE739";

    private void UpdateToggleStarIcon() => _ToggleStarIcon.Symbol = _viewModel.AreSelectedRecordsStarred
        ? Symbol.SolidStar
        : Symbol.OutlineStar;

    private void ListView_ContainerContentChanging(ListViewBase _, ContainerContentChangingEventArgs e)
    {
        if (e.ItemContainer is not ListViewItem container)
            return;

        if (e.InRecycleQueue)
        {
            ClearHistoryItemContainer(container);
            return;
        }

        PrepareHistoryItemContainer(container);
        if (_viewModel.IsMultiSelecting && e.Item is HistoryRecordVM record)
            container.IsSelected = record.IsSelected;
    }

    private void PrepareHistoryItemContainer(ListViewItem container)
    {
        ClearHistoryItemContainer(container);
        container.AddHandler(
            UIElement.PointerPressedEvent,
            _listViewItemPointerPressedHandler,
            true);
        container.AddHandler(UIElement.PointerReleasedEvent, _listViewItemPointerReleasedHandler, true);
        container.AddHandler(UIElement.PointerExitedEvent, _listViewItemPointerExitedHandler, true);
        container.AddHandler(UIElement.ContextRequestedEvent, _listViewItemContextRequestedHandler, true);
    }

    private void ClearHistoryItemContainer(ListViewItem container)
    {
        container.RemoveHandler(UIElement.PointerPressedEvent, _listViewItemPointerPressedHandler);
        container.RemoveHandler(UIElement.PointerReleasedEvent, _listViewItemPointerReleasedHandler);
        container.RemoveHandler(UIElement.PointerExitedEvent, _listViewItemPointerExitedHandler);
        container.RemoveHandler(UIElement.ContextRequestedEvent, _listViewItemContextRequestedHandler);
    }

    private void ApplyVisibleSelectionSnapshot()
    {
        if (!_viewModel.IsMultiSelecting)
            return;

        _ListView.SelectedItems.Clear();
        foreach (var record in _viewModel.VisibleSelectedItems)
            SetVisibleRecordSelected(record, true);
    }

    private void SetVisibleRecordSelected(HistoryRecordVM record, bool selected)
    {
        var current = _ListView.SelectedItems.OfType<HistoryRecordVM>()
            .FirstOrDefault(item => ReferenceEquals(item, record));
        if (selected && current is null)
            _ListView.SelectedItems.Add(record);
        else if (!selected && current is not null)
            _ListView.SelectedItems.Remove(current);
    }

    private void OnVisibleSelectedItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var removed = e.OldItems?.OfType<HistoryRecordVM>().ToArray() ?? [];
        var added = e.NewItems?.OfType<HistoryRecordVM>().ToArray() ?? [];

        void ApplyRemovals()
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
                _ListView.SelectedItems.Clear();
            else
                foreach (var record in removed)
                    SetVisibleRecordSelected(record, false);
        }

        if (DispatcherQueue.HasThreadAccess)
            ApplyRemovals();
        else
            DispatcherQueue.TryEnqueue(ApplyRemovals);

        if (added.Length > 0)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_viewModel.IsMultiSelecting)
                    return;
                foreach (var record in added)
                {
                    if (_viewModel.VisibleSelectedItems.Any(item => ReferenceEquals(item, record))
                        && _viewModel.HistoryItems.Any(item => ReferenceEquals(item, record)))
                        SetVisibleRecordSelected(record, true);
                }
            });
        }
    }

    private void RecordSelectionCheckBox_Click(object sender, RoutedEventArgs _)
    {
        if (sender is FrameworkElement { DataContext: HistoryRecordVM record })
            _viewModel.HandleSelectionCheckBoxClick(record);
    }

    public void ScrollToTop()
    {
        if (_disposed)
        {
            return;
        }

        _scrollViewer?.ScrollToVerticalOffset(0);
    }

    private async void ListViewItem_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        if (sender is not ListViewItem { Content: HistoryRecordVM record } container)
            return;

        var hasPosition = e.TryGetPosition(container, out var position);
        var isMultiSelecting = _viewModel.IsMultiSelecting;
        if (!isMultiSelecting)
            _viewModel.SelectSingleRecord(record);
        var actions = isMultiSelecting ? [] : await _viewModel.BuildActionsAsync(record);
        if (isMultiSelecting != _viewModel.IsMultiSelecting || !ReferenceEquals(container.Content, record))
            return;

        var flyout = BuildRecordContextFlyout(record, actions, isMultiSelecting);
        if (hasPosition)
            flyout.ShowAt(container, new FlyoutShowOptions { Position = position });
        else
            flyout.ShowAt(container);
    }

    private MenuFlyout BuildRecordContextFlyout(HistoryRecordVM record, List<SyncClipboard.Core.Interfaces.MenuItem> actions,
        bool isMultiSelecting)
    {
        var flyout = new MenuFlyout();
        flyout.Opening += HistoryFlyout_Opening;
        AddContextActions(flyout, actions);
        if (flyout.Items.Count > 0)
            flyout.Items.Add(new MenuFlyoutSeparator());
        if (!isMultiSelecting)
        {
            var editTitle = new MenuFlyoutItem { Text = record.TitleActionText };
            editTitle.Click += async (_, _) => await EditTitleAsync(record);
            flyout.Items.Add(editTitle);
            var shortcut = new MenuFlyoutItem { Text = Strings.RecordPasteShortcut };
            shortcut.Click += async (_, _) => await EditRecordShortcutAsync(record);
            flyout.Items.Add(shortcut);
        }
        var editTags = new MenuFlyoutItem
        {
            Text = Strings.HistoryTagsEdit,
            IsEnabled = !isMultiSelecting || _viewModel.HasSelectedRecords
        };
        editTags.Click += async (_, _) =>
        {
            if (isMultiSelecting)
                await EditTagsAsync(_viewModel.GetTagEditSelection());
            else if (_viewModel.SelectedItem?.Key == record.Key)
                ShowTagPicker();
        };
        flyout.Items.Add(editTags);
        foreach (var (text, command, parameter) in _viewModel.BuildHistoryMenuCommands(record))
            flyout.Items.Add(new MenuFlyoutItem { Text = text, Command = command, CommandParameter = parameter });
        AddContextActions(flyout, _viewModel.BuildDiagnosticActions(record));
        return flyout;
    }

    private static void AddContextActions(MenuFlyout flyout, List<SyncClipboard.Core.Interfaces.MenuItem> actions)
    {
        if (actions.Count == 0)
            return;
        if (flyout.Items.Count > 0)
            flyout.Items.Add(new MenuFlyoutSeparator());
        foreach (var action in actions)
        {
            var item = new MenuFlyoutItem { Text = action.Text };
            if (action.Action is not null)
                item.Click += (_, _) => action.Action();
            flyout.Items.Add(item);
        }
    }

    private async void EditTags_Click(object _, RoutedEventArgs __) =>
        await EditTagsAsync(_viewModel.GetTagEditSelection());

    private void TagContextFlyout_Opening(object sender, object _)
    {
        _viewModel.OnPopupOpened();
        if (sender is not MenuFlyout flyout)
            return;
        flyout.Items.Clear();
        if (flyout.Target?.DataContext is HistoryTagFilter { Name: { } name })
        {
            var rename = new MenuFlyoutItem { Text = Strings.HistoryTagRename };
            rename.Click += async (_, _) => await RenameTagAsync(name);
            flyout.Items.Add(rename);
            var delete = new MenuFlyoutItem { Text = Strings.HistoryTagDelete };
            delete.Click += async (_, _) => await DeleteTagAsync(name);
            flyout.Items.Add(delete);
            flyout.Items.Add(new MenuFlyoutSeparator());
        }
        var settings = new MenuFlyoutItem { Text = Strings.HistoryTagBarEditPins };
        settings.Click += TagBarSettings_Click;
        flyout.Items.Add(settings);
    }

    public async void ShowTitleEditor()
    {
        if (_viewModel.SelectedItem is { } record)
            await EditTitleAsync(record);
    }

    private async Task EditRecordShortcutAsync(HistoryRecordVM record)
    {
        if (_viewModel.HasModalOperation || _viewModel.IsMultiSelecting)
            return;
        using var hold = _viewModel.HoldForModalOperation();
        var editor = _viewModel.CreateRecordShortcutEditor(record.Key);
        _RecordShortcutEditor.DataContext = editor;
        var messages = new WinUIDialog(this);
        try
        {
            _RecordShortcutEditor.XamlRoot = Content.XamlRoot;
            while (await _RecordShortcutEditor.ShowAsync() == ContentDialogResult.Primary)
            {
                if (await editor.TrySaveAsync(messages))
                    break;
            }
        }
        catch (Exception ex)
        {
            await messages.ShowMessageAsync(Strings.RecordPasteShortcut, ex.Message);
        }
        finally
        {
            _SearchTextBox.Focus(FocusState.Programmatic);
        }
    }

    private async Task EditTitleAsync(HistoryRecordVM record)
    {
        if (_viewModel.HasModalOperation || _viewModel.IsMultiSelecting)
            return;
        using var hold = _viewModel.HoldForModalOperation();
        var title = record.TitleActionText;
        try
        {
            var dialog = new HistoryTitleDialog(title, record.Title) { XamlRoot = Content.XamlRoot };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await _viewModel.SetTitleAsync(record.Key, dialog.Text);
        }
        catch (Exception ex)
        {
            await new WinUIDialog(this).ShowMessageAsync(title, ex.Message);
        }
        finally
        {
            _SearchTextBox.Focus(FocusState.Programmatic);
        }
    }

    private async Task RenameTagAsync(string name)
    {
        using var hold = _viewModel.HoldForModalOperation();
        try
        {
            var model = new HistoryTagRenameViewModel(name, (newName, merge) => _viewModel.RenameTagAsync(name, newName, merge));
            var dialog = new HistoryTagRenameDialog(model)
            {
                XamlRoot = Content.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            await new WinUIDialog(this).ShowMessageAsync(Strings.HistoryTagRename, ex.Message);
        }
        finally
        {
            _SearchTextBox.Focus(FocusState.Programmatic);
        }
    }

    private async Task DeleteTagAsync(string name)
    {
        using var hold = _viewModel.HoldForModalOperation();
        var messages = new WinUIDialog(this);
        try
        {
            if (await messages.ShowConfirmationAsync(Strings.HistoryTagDelete, string.Format(Strings.HistoryTagDeleteConfirmation, name)))
                await _viewModel.DeleteTagAsync(name);
        }
        catch (Exception ex)
        {
            await messages.ShowMessageAsync(Strings.HistoryTagDelete, ex.Message);
        }
        finally
        {
            _SearchTextBox.Focus(FocusState.Programmatic);
        }
    }

    private async void TagBarSettings_Click(object _, RoutedEventArgs __)
    {
        using var hold = _viewModel.HoldForModalOperation();
        try
        {
            var manager = App.Current.Services.GetRequiredService<HistoryManager>();
            var counts = await manager.GetTagCountsAsync();
            var model = new HistoryTagBarSettingsViewModel(counts, _viewModel.PinnedTags, _viewModel.ShowTagCounts);
            var dialog = new HistoryTagBarSettingsDialog(model, () => _viewModel.SetPinnedTagsAsync(model.PinnedNames)) { XamlRoot = Content.XamlRoot };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            await new WinUIDialog(this).ShowMessageAsync(Strings.HistoryTagBarSettings, ex.Message);
        }
    }

    private async Task EditTagsAsync(HistoryRecordKey[] keys)
    {
        using var hold = _viewModel.HoldForModalOperation();
        try
        {
            var manager = App.Current.Services.GetRequiredService<HistoryManager>();
            var assignments = new List<string[]>();
            foreach (var key in keys)
            {
                var record = await manager.GetSyncSnapshotAsync(key);
                if (record is { IsDeleted: false })
                    assignments.Add(record.Tags ?? []);
            }
            if (assignments.Count == 0)
            {
                await new WinUIDialog(this).ShowMessageAsync(Strings.HistoryTagsEdit, Strings.HistoryTagsNoSelection);
                return;
            }
            var counts = await manager.GetTagCountsAsync();
            var editor = new HistoryTagEditorViewModel(counts.Keys, assignments, _viewModel.PinnedTags);
            var dialog = new HistoryTagEditorDialog(editor, () => manager.EditTagsAsync(keys, editor.Added, editor.Removed))
            {
                XamlRoot = Content.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            await new WinUIDialog(this).ShowMessageAsync(Strings.HistoryTagsEdit, ex.Message);
        }
    }

    private HistoryCategoryOption[]? _categoryOrderBeforeDrag;

    private void Categories_DragItemsStarting(object _, DragItemsStartingEventArgs _1)
    {
        _categoryOrderBeforeDrag = [.. _viewModel.Categories.Options];
    }

    private async void Categories_DragItemsCompleted(ListViewBase _, DragItemsCompletedEventArgs _1)
    {
        var before = _categoryOrderBeforeDrag;
        _categoryOrderBeforeDrag = null;
        var categories = _viewModel.Categories;
        _Categories.SelectedItem = categories.SelectedOption;
        if (before is null || before.SequenceEqual(categories.Options))
            return;
        try
        {
            categories.SaveOrder();
        }
        catch (Exception ex)
        {
            using var hold = _viewModel.HoldForModalOperation();
            await new WinUIDialog(this).ShowMessageAsync(Strings.HistoryCategoryEdit, ex.Message);
        }
    }

    private void Category_SelectionChanged(object _, SelectionChangedEventArgs e)
    {
        if (_categoryOrderBeforeDrag is null && e.AddedItems.Count > 0 && e.AddedItems[0] is HistoryCategoryOption option)
            _viewModel.Categories.Selected = option;
    }

    private async void Category_Click(object sender, RoutedEventArgs _)
    {
        if (_viewModel.HasModalOperation)
            return;
        using var hold = _viewModel.HoldForModalOperation();
        var messages = new WinUIDialog(this);
        try
        {
            while (true)
            {
                var manager = new HistoryCategoryManagerDialog(_viewModel.Categories) { XamlRoot = Content.XamlRoot };
                await manager.ShowAsync();
                if (manager.DeleteRequested && manager.Target is { } rule)
                {
                    if (await messages.ShowConfirmationAsync(Strings.HistoryCategoryDelete, string.Format(Strings.HistoryCategoryConfirm, rule.Name)))
                        _viewModel.Categories.Delete(rule);
                }
                else if (manager.EditRequested)
                {
                    var editor = new HistoryCategoryDialog(_viewModel, manager.Target) { XamlRoot = Content.XamlRoot };
                    await editor.ShowAsync();
                }
                else
                    break;
            }
        }
        catch (Exception ex)
        {
            await messages.ShowMessageAsync(Strings.HistoryCategoryManage, ex.Message);
        }
        finally
        {
            _SearchTextBox.Focus(FocusState.Programmatic);
        }
    }

    private void GalleryDownload_Click(object sender, RoutedEventArgs _)
    {
        if (sender is Button { DataContext: HistoryRecordVM record })
            _viewModel.DownloadRemoteProfileCommand.Execute(record);
    }

    private void GalleryStar_Click(object sender, RoutedEventArgs _)
    {
        if (sender is Button { DataContext: HistoryRecordVM record })
            _viewModel.ChangeStarStatusCommand.Execute(record);
    }

    private void UpdateBrowserLayout()
    {
        var narrow = _HistoryWindowGrid.ActualWidth < 720 || _viewModel.ShowPreviewPanel;
        HistoryListModeProxy.Current.ShowLabels = !narrow;
        _Sidebar.Width = narrow ? 58 : 144;
        _DragArea.Width = narrow ? 88 : 144;
        var available = _MainContentGrid.ActualWidth;
        if (_viewModel.ShowPreviewPanel && available > 0)
            _ListView.Width = Math.Clamp(_viewModel.ListViewWidth, 150, Math.Max(150, available - 300));
    }

    private void UpdateBrowserMode()
    {
        var gallery = _viewModel.ShowImageGallery;
        var panel = (ItemsPanelTemplate)_HistoryWindowGrid.Resources[gallery ? "GalleryPanel" : "RowsPanel"];
        if (_ListView.ItemsPanel == panel)
            return;
        _ListView.ItemsPanel = panel;
        _ListView.ItemTemplate = (DataTemplate)_HistoryWindowGrid.Resources[gallery ? "GalleryTemplate" : "RowTemplate"];
        DispatcherQueue.TryEnqueue(UpdateGalleryColumns);
    }

    private void UpdateGalleryColumns()
    {
        if (_ListView.ItemsPanelRoot is ItemsWrapGrid grid)
        {
            var available = Math.Max(1, _ListView.ActualWidth - 16);
            grid.ItemWidth = Math.Floor(available / Math.Max(1, (int)(available / 164)));
        }
    }

    private void InitializeScrollWatcher()
    {
        if (_ListView.IsLoaded)
        {
            var sv = FindDescendant<ScrollViewer>(_ListView);
            if (sv != null)
            {
                AttachScrollViewerWatcher(sv);
                return;
            }
        }

        void onLoaded(object s, RoutedEventArgs e)
        {
            _ListView.Loaded -= onLoaded;
            var sv = FindDescendant<ScrollViewer>(_ListView);
            if (sv != null)
            {
                AttachScrollViewerWatcher(sv);
            }
        }

        _ListView.Loaded += onLoaded;
    }

    private void AttachScrollViewerWatcher(ScrollViewer scroll)
    {
        _scrollViewer = scroll;
        scroll.ViewChanged += (_, _) => _viewModel.RefreshQuickActionHints();

        async void NotifyScrollViewerChange()
        {
            var verticalOffset = scroll.VerticalOffset;
            var viewport = scroll.ViewportHeight;
            var extent = scroll.ExtentHeight;

            await _viewModel.NotifyScrollPositionAsync(verticalOffset, viewport, extent);
        }

        scroll.RegisterPropertyChangedCallback(ScrollViewer.VerticalOffsetProperty, (s, dp) =>
        {
            NotifyScrollViewerChange();
        });

        scroll.RegisterPropertyChangedCallback(ScrollViewer.ViewportHeightProperty, (s, dp) =>
        {
            NotifyScrollViewerChange();
        });

        scroll.RegisterPropertyChangedCallback(ScrollViewer.ExtentHeightProperty, (s, dp) =>
        {
            NotifyScrollViewerChange();
        });
    }

    public IReadOnlyList<HistoryRecordVM> GetVisibleHistoryRecords()
    {
        var rows = new List<HistoryRecordVM>();
        if (_scrollViewer is not { } scroll)
            return rows;
        var (first, last) = _ListView.ItemsPanelRoot switch
        {
            ItemsStackPanel panel => (panel.FirstVisibleIndex, panel.LastVisibleIndex),
            ItemsWrapGrid grid => (grid.FirstVisibleIndex, grid.LastVisibleIndex),
            _ => (0, -1)
        };
        for (var i = Math.Max(0, first); i <= last && i < _ListView.Items.Count; i++)
        {
            if (_ListView.ContainerFromIndex(i) is not ListViewItem row || row.Content is not HistoryRecordVM record || row.ActualHeight <= 0)
                continue;
            var top = row.TransformToVisual(scroll).TransformPoint(default).Y;
            var visibleHeight = Math.Min(top + row.ActualHeight, scroll.ViewportHeight) - Math.Max(top, 0);
            if (visibleHeight >= row.ActualHeight * 0.6)
                rows.Add(record);
        }
        return rows;
    }

    public bool GetScrollViewMetrics(out double offsetY, out double viewportHeight, out double extentHeight)
    {
        offsetY = 0;
        viewportHeight = 0;
        extentHeight = 0;
        if (_disposed)
        {
            return false;
        }

        if (_scrollViewer != null)
        {
            offsetY = _scrollViewer.VerticalOffset;
            viewportHeight = _scrollViewer.ViewportHeight;
            extentHeight = _scrollViewer.ExtentHeight;
            return true;
        }
        return false;
    }

    private static T? FindDescendant<T>(DependencyObject start) where T : DependencyObject
    {
        if (start == null)
            return null;

        var queue = new Queue<DependencyObject>();
        queue.Enqueue(start);

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is T t)
                    return t;
                queue.Enqueue(child);
            }
        }

        return null;
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs _)
    {
        if (sender is TextBox textBox)
        {
            _viewModel.SearchText = textBox.Text;
        }
    }

    private void WindowSpace_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse || !e.GetCurrentPoint((UIElement)sender).Properties.IsLeftButtonPressed)
            return;

        for (var node = e.OriginalSource as DependencyObject; node != null && node != sender; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ButtonBase or ListViewItem or ScrollBar)
                return;
        }

        e.Handled = true;
        this.BeginWindowMove();
    }

    private void SetNonClientPointerSource()
    {
        RectInt32[] rectArray = [
            GetElementRect(_SearchArea),
            GetElementRect(_ButtonArea)
        ];

        InputNonClientPointerSource nonClientInputSrc = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        nonClientInputSrc.SetRegionRects(NonClientRegionKind.Passthrough, rectArray);
    }

    private RectInt32 GetElementRect(FrameworkElement element)
    {
        var scale = WindowExtention.GetScaleFactorForPoint(
            this.AppWindow.Position.X + (this.AppWindow.Size.Width / 2),
            this.AppWindow.Position.Y + (this.AppWindow.Size.Height / 2));
        var transform = element.TransformToVisual(null);
        var bounds = transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        RectInt32 rect = GetRect(bounds, scale);
        return rect;
    }

    private RectInt32 GetRect(Rect bounds, double scale)
    {
        return new RectInt32(
            _X: (int)Math.Round(bounds.X * scale),
            _Y: (int)Math.Round(bounds.Y * scale),
            _Width: (int)Math.Round(bounds.Width * scale),
            _Height: (int)Math.Round(bounds.Height * scale)
        );
    }

    public void SetTopmost(bool topmost)
    {
        if (_disposed)
        {
            return;
        }

        this.SetIsAlwaysOnTop(topmost);
    }

    public NativeWindowInfo? GetNativeWindowInfo()
    {
        if (_disposed)
        {
            return null;
        }

        var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _ = User32Interop.GetWindowThreadProcessId(hWnd, out var processId);
        return hWnd == IntPtr.Zero || processId == 0
            ? null
            : new WindowsNativeWindowInfo
            {
                ProcessId = (int)processId,
                WindowHandle = hWnd
            };
    }

    public bool SetNearCaretPosition(ScreenPosition caretPosition)
    {
        if (_disposed)
        {
            return false;
        }

        var displayArea = DisplayArea.GetFromPoint(new PointInt32(caretPosition.X, caretPosition.Y), DisplayAreaFallback.Primary);
        if (displayArea == null)
        {
            return false;
        }

        var workArea = displayArea.WorkArea;
        var (windowWidth, windowHeight) = WindowExtention.DipToPhysical(_viewModel.Width, _viewModel.Height, caretPosition.X, caretPosition.Y);

        var (posX, posY) = WindowPositionHelper.CalculateNearCaretPosition(
            caretPosition, windowWidth, windowHeight,
            workArea.X, workArea.Y, workArea.Width, workArea.Height);

        this.AppWindow.Move(new PointInt32(posX, posY));
        return true;
    }

    public bool SetNearMousePosition(ScreenPosition mousePosition)
    {
        if (_disposed)
        {
            return false;
        }

        var displayArea = DisplayArea.GetFromPoint(new PointInt32(mousePosition.X, mousePosition.Y), DisplayAreaFallback.Primary);
        if (displayArea == null)
        {
            return false;
        }

        var workArea = displayArea.WorkArea;
        var (windowWidth, windowHeight) = WindowExtention.DipToPhysical(_viewModel.Width, _viewModel.Height, mousePosition.X, mousePosition.Y);

        var (posX, posY) = WindowPositionHelper.CalculateNearMousePosition(
            mousePosition, windowWidth, windowHeight,
            workArea.X, workArea.Y, workArea.Width, workArea.Height);

        this.AppWindow.Move(new PointInt32(posX, posY));
        return true;
    }

    public bool SetPositionOnScreen(int screenX, int screenY)
    {
        if (_disposed)
        {
            return false;
        }

        var targetDisplayArea = DisplayArea.GetFromPoint(new PointInt32(screenX, screenY), DisplayAreaFallback.Primary);
        if (targetDisplayArea == null)
        {
            return false;
        }

        if (_windowLoaded)
        {
            var currentCenterX = this.AppWindow.Position.X + (this.AppWindow.Size.Width / 2);
            var currentCenterY = this.AppWindow.Position.Y + (this.AppWindow.Size.Height / 2);
            var currentDisplayArea = DisplayArea.GetFromPoint(new PointInt32(currentCenterX, currentCenterY), DisplayAreaFallback.Primary);
            if (currentDisplayArea != null && currentDisplayArea.DisplayId.Value == targetDisplayArea.DisplayId.Value)
            {
                return true;
            }
        }

        var workArea = targetDisplayArea.WorkArea;
        var (windowWidth, windowHeight) = WindowExtention.DipToPhysical(_viewModel.Width, _viewModel.Height, screenX, screenY);

        var (x, y) = WindowPositionHelper.CalculateCenterOnScreenPosition(
            windowWidth, windowHeight,
            workArea.X, workArea.Y, workArea.Width, workArea.Height);

        this.AppWindow.Move(new PointInt32(x, y));
        this.AppWindow.Resize(new SizeInt32(windowWidth, windowHeight));
        return true;
    }

    private void SetWindowMinSize()
    {
        _windowManger.MinWidth = 512;
        _windowManger.MinHeight = 300;
    }

    private static readonly BoolToVisibilityConverter boolToVisibilityConverter = new();
    private static readonly BoolToVisibilityNegateConverter boolToVisibilityNegateConverter = new();

    private void StatusBorderLoaded(object sender, RoutedEventArgs _)
    {
        if (sender is not Border border)
            return;

        // 直接绑定 ShowSyncStateIndicator（ViewModel 已组合两个条件）
        var binding = new Binding
        {
            Source = _viewModel,
            Path = new PropertyPath(nameof(HistoryViewModel.ShowSyncStateIndicator)),
            Converter = boolToVisibilityConverter,
            Mode = BindingMode.OneWay
        };
        border.SetBinding(UIElement.VisibilityProperty, binding);
    }

    private void InlineTagsLoaded(object sender, RoutedEventArgs _)
    {
        var tags = (Controls.HistoryInlineTagsView)sender;
        tags.ViewModel = _viewModel;
        tags.SetBinding(Controls.HistoryInlineTagsView.PinnedTagsProperty, new Binding
        {
            Source = _viewModel,
            Path = new PropertyPath(nameof(HistoryViewModel.PinnedTags)),
            Mode = BindingMode.OneWay
        });
        BindVisibilityOutsidePreview(tags);
    }

    private void RecordControlBarLoaded(object sender, RoutedEventArgs _)
    {
        if (sender is not RecordControlBar controlBar)
            return;

        controlBar.ViewModel = _viewModel;
        BindVisibilityOutsidePreview(controlBar);
    }

    private void BindVisibilityOutsidePreview(FrameworkElement control)
    {
        var visibilityBinding = new Binding
        {
            Source = _viewModel,
            Path = new PropertyPath(nameof(HistoryViewModel.ShowPreviewPanel)),
            Converter = boolToVisibilityNegateConverter,
            Mode = BindingMode.OneWay,
        };
        control.SetBinding(UIElement.VisibilityProperty, visibilityBinding);
    }

    private bool _isDraggingSplitter = false;
    private double _splitterStartX = 0;
    private int _splitterStartWidth = 0;

    private void PreviewSplitter_PointerEntered(object _, PointerRoutedEventArgs _1) => _SplitterGrip.Opacity = 0.6;

    private void PreviewSplitter_PointerExited(object _, PointerRoutedEventArgs _1)
    {
        if (!_isDraggingSplitter)
            _SplitterGrip.Opacity = 0.22;
    }

    private void PreviewSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            _isDraggingSplitter = true;
            _splitterStartX = e.GetCurrentPoint(_MainContentGrid).Position.X;
            _splitterStartWidth = (int)_ListView.ActualWidth;
            border.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void PreviewSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingSplitter)
            return;

        var currentX = e.GetCurrentPoint(_MainContentGrid).Position.X;
        var delta = currentX - _splitterStartX;
        var newWidth = _splitterStartWidth + (int)delta;

        var maxWidth = (int)_MainContentGrid.ActualWidth - 300;
        if (maxWidth < 150)
            maxWidth = 150;

        // 限制宽度范围
        newWidth = Math.Clamp(newWidth, 150, maxWidth);

        _viewModel.ListViewWidth = newWidth;
        _ListView.Width = newWidth;
        e.Handled = true;
    }

    private void PreviewSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border border)
        {
            _isDraggingSplitter = false;
            border.ReleasePointerCapture(e.Pointer);
            _SplitterGrip.Opacity = 0.22;
            e.Handled = true;
        }
    }
}
