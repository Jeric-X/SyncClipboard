using CommunityToolkit.WinUI.Converters;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.WinUI3.Services;
using SyncClipboard.WinUI3.Utilities;
using SyncClipboard.WinUI3.ValueConverters;
using SyncClipboard.WinUI3.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WinUIEx;
using XamlWindowSizeChangedEventArgs = Microsoft.UI.Xaml.WindowSizeChangedEventArgs;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace SyncClipboard.WinUI3.Views;

public sealed partial class HistoryWindow : Window, IHistoryWindow, IHistoryMenuView, IDisposable
{
    private HistoryContextMenu Menu => new(_viewModel.Selection, _viewModel.Actions, this);
    private HistoryShortcutSettingsViewModel? _shortcuts;
    private HistoryDialogs? _dialogs;
    private HistoryDialogs Dialogs => _dialogs ??=
        _viewModel.CreateDialogs(new WinUIDialog(this), () => _SearchTextBox.Focus(FocusState.Programmatic));

    public async void ShowTagPicker() => await Dialogs.ShowTagPickerAsync(async (record, picker, token) =>
    {
        if (_disposed || !((IWindow)this).IsVisible)
            return;

        ScrollToSelectedItem();
        _ListView.UpdateLayout();
        var anchor = _ListView.ContainerFromItem(record) as FrameworkElement ?? _ListView;
        var view = new HistoryTagPickerView(picker);
        var flyout = view.ShowAt(anchor);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        flyout.Closed += (_, _) => closed.TrySetResult();
        using var close = token.Register(flyout.Hide);
        await closed.Task;
        if (view.ClosedByKeyboard && ((IWindow)this).IsVisible && ((IWindow)this).IsActive)
            _SearchTextBox.Focus(FocusState.Keyboard);
    });

    public void NavigateTagFilter(bool forward) =>
        _tagNavigation.Navigate(_TagFilterItems, _TagFilterScroll, _viewModel, forward);

    public void NavigateTagFilterVertically(bool down) =>
        _tagNavigation.Navigate(_TagFilterItems, _TagFilterScroll, _viewModel, down, vertical: true);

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

    private void UpdateTagBarLayout()
    {
        if (_TagFilterItems.ItemsPanelRoot is null)
            return;

        var (canExpand, maxHeight) = _tagNavigation.KeepSelectionVisible(_TagFilterItems, _TagFilterScroll, _tagsExpanded);
        if (!canExpand && _tagsExpanded)
            SetTagsExpanded(false);
        _ExpandTagsButton.Visibility = canExpand ? Visibility.Visible : Visibility.Collapsed;
        if (Math.Abs(_TagFilterScroll.MaxHeight - maxHeight) > 0.5)
            _TagFilterScroll.MaxHeight = maxHeight;
    }

    private void ExpandTags_Click(object _, RoutedEventArgs __) => ToggleTagBarExpanded();

    public void ToggleTagBarExpanded()
    {
        if (_ExpandTagsButton.Visibility != Visibility.Visible)
            return;
        SetTagsExpanded(!_tagsExpanded);
        UpdateTagBarLayout();
    }

    private void SetTagsExpanded(bool expanded)
    {
        _tagsExpanded = expanded;
        _ExpandTagsIcon.Glyph = expanded ? "\uE70E" : "\uE70D";
        var label = expanded ? Strings.HistoryTagsCollapse : Strings.HistoryTagsExpand;
        ToolTipService.SetToolTip(_ExpandTagsButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_ExpandTagsButton, label);
    }

    internal event Action? Hidden;

    private readonly ConfigManager _configManager;
    private readonly HistoryViewModel _viewModel;
    private readonly HistoryListViewInteraction _listInteraction;
    public HistoryViewModel ViewModel => _viewModel;
    private bool _windowLoaded = false;
    private readonly WindowManager _windowManager;
    private ScrollViewer? _scrollViewer;
    private bool _restoreScrollPending;
    private double? _restoreOffsetY;
    private readonly ICaretPositionProvider _caretPositionProvider;
    private readonly ILogger _logger;
    private bool _isActive;
    private bool _disposed;

    public HistoryWindow(ConfigManager configManager, HistoryViewModel viewModel,
        ICaretPositionProvider caretPositionProvider, ILogger logger, bool initializeViewModel = true)
    {
        _configManager = configManager;
        _viewModel = viewModel;
        _windowManager = WindowManager.Get(this);
        _caretPositionProvider = caretPositionProvider;
        _logger = logger;
        this.ResizeDip(_viewModel.Width, _viewModel.Height);

        InitializeComponent();
        AddChoices(_ListModeMenu, _viewModel.ListModeOptions, _viewModel.ListMode, value => _viewModel.ListMode = value);
        AddChoices(_UiScaleMenu, HistoryViewModel.UiScaleOptions, _viewModel.UiScalePercent, value => _viewModel.UiScalePercent = value);
        ApplyUiScale();

        _listInteraction = new(_ListView, _viewModel, logger, ListViewItem_ContextRequested);
        // 首次激活窗口时 x:Bind 才会初始化，避免隐藏期间加载动画一直运行。
        _LoadingProgressRing.IsActive = false;

        _CategorySettingsView.ActionRequested += HandleCategoryAction;
        _SettingsTabs.SelectionChanged += (_, _) =>
        {
            if (_SettingsTabs.SelectedItem == _ShortcutTab)
                LoadShortcuts();
        };
        _PreviewPanel.TitleEditRequested += async record => await EditTitleAsync(record);
        _TagFilterItems.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(TagFilterScroll_PointerWheelChanged), true);
        _TagFilterScroll.ViewChanged += (_, e) =>
        {
            if (e.IsIntermediate)
                return;
            _tagNavigation.SnapToRow(_TagFilterItems, _TagFilterScroll);
            UpdateDragRegions();
        };

        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
        this.SetTitleBarButtonForegroundColor();
        _HistoryWindowGrid.LayoutUpdated += OnHistoryLayoutUpdated;
        _windowManager.WindowMessageReceived += OnTagBarMessage;

        this.SizeChanged += HistoryWindow_SizeChanged;

        _configManager.ConfigChanged += OnConfigChanged;
        OnConfigChanged();

        this.Closed += OnHistoryWindowClosed;

        this.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                _isActive = false;
                _listInteraction.CancelPointer();
                _viewModel.OnLostFocus();
            }
            else
            {
                _isActive = true;
                _viewModel.OnGotFocus();
                FocusCurrentPage();
            }
        };

        _PreviewSplitter.PointerCaptureLost += (_, e) => FinishSplitterDrag(e.Pointer.PointerId);
        _MainContentGrid.SizeChanged += (_, _) => UpdateBrowserLayout();
        _viewModel.Filters.Categories.PropertyChanged += OnCategoriesChanged;
        _HistoryWindowGrid.SizeChanged += (_, _) => UpdateBrowserLayout();
        _ListView.LayoutUpdated += (_, _) => _viewModel.RefreshQuickActionHints();
        _ListView.SizeChanged += OnListViewSizeChanged;

        InitializeScrollWatcher();

        this.SetTopmost(_viewModel.IsTopmost);

        HistoryListModeProxy.Current.IsCompactListMode = _viewModel.IsCompactListMode;
        _viewModel.PropertyChanging += OnViewModelPropertyChanging;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Selection.PropertyChanged += SelectionChanged;
        UpdateSelectionIcons();
        UpdateListViewWidthForPreview(); // 初始化时设置ListView宽度
        UpdateBrowserMode();
        if (initializeViewModel)
            _ = _viewModel.Init(this);
    }

    private void OnConfigChanged()
    {
        if (_disposed)
            return;

        if (DispatcherQueue.HasThreadAccess)
            this.SetTheme(_configManager.GetConfig<ProgramConfig>().Theme);
        else
            DispatcherQueue.TryEnqueue(OnConfigChanged);
    }

    private void OnViewModelPropertyChanging(object? sender, PropertyChangingEventArgs e)
    {
        if (e.PropertyName is nameof(HistoryViewModel.ShowPreviewPanel) or nameof(HistoryViewModel.ListMode)
            or nameof(HistoryViewModel.UiScalePercent))
            HistoryListScrollAnchor.PreserveSelectedItemPosition(_ListView, _scrollViewer);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HistoryViewModel.UiScalePercent):
                SelectChoice(_UiScaleMenu, _viewModel.UiScalePercent);
                ApplyUiScale();
                break;
            case nameof(HistoryViewModel.ShowPreviewPanel):
                UpdateListViewWidthForPreview();
                break;
            case nameof(HistoryViewModel.ShowImageGallery):
                UpdateBrowserMode();
                break;
            case nameof(HistoryViewModel.ListMode):
                SelectChoice(_ListModeMenu, _viewModel.ListMode);
                break;
            case nameof(HistoryViewModel.IsCompactListMode):
                HistoryListModeProxy.Current.IsCompactListMode = _viewModel.IsCompactListMode;
                break;
            default:
                break;
        }
    }

    private void UpdateListViewWidthForPreview()
    {
        var preview = _viewModel.ShowPreviewPanel;
        var fill = new GridLength(1, GridUnitType.Star);
        _MainContentGrid.ColumnDefinitions[0].Width = preview ? GridLength.Auto : fill;
        _MainContentGrid.ColumnDefinitions[2].Width = preview ? fill : GridLength.Auto;
        if (!preview)
            _ListView.Width = double.NaN;
        UpdateBrowserLayout();
    }

    private static void AddChoices<T>(MenuFlyoutSubItem menu, IReadOnlyList<(T Value, string Text)> choices,
        T current, Action<T> select)
    {
        foreach (var (value, text) in choices)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = text,
                Tag = value,
                GroupName = menu.Name,
                IsChecked = Equals(current, value)
            };
            item.Click += (_, _) => select.Invoke(value);
            menu.Items.Add(item);
        }
    }

    private static void SelectChoice(MenuFlyoutSubItem menu, object current)
    {
        foreach (var item in menu.Items.OfType<RadioMenuFlyoutItem>())
            item.IsChecked = current.Equals(item.Tag);
    }

    private void ApplyUiScale()
    {
        var scale = _viewModel.UiScalePercent / 100d;
        _ScaleHost.SetScale(scale);
        HistoryListModeProxy.Current.UiScale = scale;
        _windowManager.MinWidth = 512 * scale;
        _windowManager.MinHeight = 300 * scale;
    }

    private void HistoryFlyout_Opening(object? sender, object args)
    {
        if (sender is MenuFlyout menu)
            menu.MenuFlyoutPresenterStyle ??= (Style)_HistoryWindowGrid.Resources["HistoryMenuPresenterStyle"];
        _viewModel.OnPopupOpened();
    }

    private void HistoryWindow_SizeChanged(object _, XamlWindowSizeChangedEventArgs __)
    {
        if (_windowLoaded && _ScaleHost.XamlRoot is { } root)
        {
            var (width, height) = WindowExtention.PhysicalToDip(
                AppWindow.Size.Width, AppWindow.Size.Height, root.RasterizationScale);
            _viewModel.Width = width;
            _viewModel.Height = height;
        }
    }

    private void OnHistoryWindowClosed(object sender, WindowEventArgs args)
    {
        Hide();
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
        _restoreScrollPending = false;
        _configManager.ConfigChanged -= OnConfigChanged;
        Bindings.StopTracking();
        _PreviewPanel.ViewModel = null!;
        _PreviewPanel.SelectedItem = null!;
        _HistoryWindowGrid.LayoutUpdated -= OnHistoryLayoutUpdated;
        _windowManager.WindowMessageReceived -= OnTagBarMessage;
        _viewModel.PropertyChanging -= OnViewModelPropertyChanging;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Filters.Categories.PropertyChanged -= OnCategoriesChanged;
        _shortcuts?.Dispose();
        _viewModel.Selection.PropertyChanged -= SelectionChanged;
        _listInteraction.Detach();
        Content = null;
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

        if (activate)
        {
            this.Activate();
            this.SetForegroundWindow();
        }
        else
        {
            AppWindow.Show(false);
        }

        _windowLoaded = true;
    }

    public void Hide()
    {
        if (_disposed)
        {
            return;
        }

        _listInteraction.CancelPointer();
        AppWindow.Hide();
        Hidden?.Invoke();
    }

    public void CenterOnScreen(int width, int height)
    {
        if (_disposed)
        {
            return;
        }

        this.CenterOnScreenDip(width, height);
    }

    bool IHistoryWindow.IsEditingSearch => _SearchTextBox.FocusState != FocusState.Unfocused && _SearchTextBox.Text.Length > 0;

    public void FocusSearch()
    {
        if (_disposed)
        {
            return;
        }

        _SearchTextBox.Focus(FocusState.Programmatic);
        _SearchTextBox.SelectAll();
    }

    private void OnListViewSizeChanged(object _, SizeChangedEventArgs e)
    {
        HistoryListModeProxy.Current.IsNarrowList = e.NewSize.Width < 240;
        UpdateGalleryColumns();
        _InfoBar.Margin = new Thickness(0, 0, 0, e.NewSize.Height * 0.2);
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

    private void Item_DragStarting(UIElement sender, DragStartingEventArgs e) => _listInteraction.StartDrag(sender, e);

    private void SelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HistorySelectionViewModel.IsCurrentFilterFullySelected)
            or nameof(HistorySelectionViewModel.AreSelectedRecordsStarred))
            UpdateSelectionIcons();
    }

    private void UpdateSelectionIcons()
    {
        _SelectAllIcon.Glyph = _viewModel.Selection.IsCurrentFilterFullySelected == true ? "\uE73A" : "\uE739";
        _ToggleStarIcon.Symbol = _viewModel.Selection.AreSelectedRecordsStarred ? Symbol.SolidStar : Symbol.OutlineStar;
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

        _restoreScrollPending = false;
        _restoreOffsetY = null;
        _scrollViewer?.ScrollToVerticalOffset(0);
    }

    private async void ListViewItem_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        if (sender is not ListViewItem { Content: HistoryRecordVM record } container)
            return;

        var hasPosition = e.TryGetPosition(container, out var position);
        var entries = await Menu.ForRecordAsync(record);
        if (entries is null || !ReferenceEquals(container.Content, record))
            return;

        var flyout = new MenuFlyout();
        flyout.Opening += HistoryFlyout_Opening;
        SetMenuItems(flyout, entries);
        if (hasPosition)
            flyout.ShowAt(container, new FlyoutShowOptions { Position = position });
        else
            flyout.ShowAt(container);
    }

    private static void SetMenuItems(MenuFlyout flyout, IEnumerable<HistoryMenuEntry> entries)
    {
        flyout.Items.Clear();
        foreach (var entry in entries)
        {
            if (entry == HistoryMenuEntry.Separator)
                flyout.Items.Add(new MenuFlyoutSeparator());
            else
                flyout.Items.Add(new MenuFlyoutItem { Text = entry.Text, Command = entry.Command, CommandParameter = entry.Parameter });
        }
    }

    private async void EditTags_Click(object _, RoutedEventArgs __) =>
        await EditTagsAsync();

    private void TagContextFlyout_Opening(object sender, object args)
    {
        HistoryFlyout_Opening(sender, args);
        if (sender is not MenuFlyout flyout)
            return;
        var tag = flyout.Target?.DataContext as HistoryTagFilter;
        SetMenuItems(flyout, Menu.ForTag(tag?.Name));
    }

    public Task DeleteTagAsync(string name) => Dialogs.DeleteTagAsync(name);

    public async void ShowTitleEditor()
    {
        if (_viewModel.Selection.SelectedItem is { } record)
            await EditTitleAsync(record);
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        dialog.XamlRoot = Content.XamlRoot;
        _showingDialog = true;
        try
        {
            UpdateDragRegions();
            return await dialog.ShowAsync();
        }
        finally
        {
            _showingDialog = false;
            UpdateDragRegions();
        }
    }

    private void LoadShortcuts()
    {
        if (_shortcuts is not null)
            return;

        var model = _shortcuts = _viewModel.CreateShortcutSettings(new WinUIDialog(this));
        _ShortcutsView.DataContext = model;
        _ShortcutsView.ResetRequested += async setting => await Dialogs.ResetShortcutAsync(model, setting);
        _ShortcutsView.EditRequested += async setting => await Dialogs.EditShortcutAsync(model, setting, async () =>
        {
            var dialog = _HistoryShortcutEditor;
            dialog.DataContext = model;
            dialog.Title = setting.Name;
            await ShowDialogAsync(dialog);
        });
    }

    public Task EditRecordShortcutAsync(HistoryRecordVM record) => Dialogs.EditRecordShortcutAsync(record, async editor =>
    {
        _RecordShortcutEditor.DataContext = editor;
        return await ShowDialogAsync(_RecordShortcutEditor) == ContentDialogResult.Primary;
    });

    public Task EditTitleAsync(HistoryRecordVM record) => Dialogs.EditTitleAsync(record, async (title, current) =>
    {
        var dialog = new HistoryTitleDialog(title, current);
        return await ShowDialogAsync(dialog) == ContentDialogResult.Primary ? dialog.Text : null;
    });

    public Task RenameTagAsync(string name) =>
        Dialogs.RenameTagAsync(name, editor => ShowDialogAsync(new HistoryTagRenameDialog(editor)));

    private async void TagBarSettings_Click(object _, RoutedEventArgs __) =>
        await EditTagBarAsync();

    public Task EditTagBarAsync() =>
        Dialogs.EditTagBarAsync((editor, save) => ShowDialogAsync(new HistoryTagBarSettingsDialog(editor, save)));

    public Task EditTagsAsync() =>
        Dialogs.EditTagsAsync((editor, save) => ShowDialogAsync(new HistoryTagEditorDialog(editor, save)), focusSearch: false);

    private HistoryCategoryOption[]? _categoryOrderBeforeDrag;

    private void Categories_DragItemsStarting(object _, DragItemsStartingEventArgs _1)
    {
        _categoryOrderBeforeDrag = [.. _viewModel.Filters.Categories.Options];
    }

    private async void Categories_DragItemsCompleted(ListViewBase _, DragItemsCompletedEventArgs _1)
    {
        var before = _categoryOrderBeforeDrag;
        _categoryOrderBeforeDrag = null;
        var categories = _viewModel.Filters.Categories;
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
            _viewModel.Filters.Categories.Select(option);
    }

    private void OnCategoriesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(HistoryCategoriesViewModel.IsSettingsOpen))
        {
            _SettingsTabs.SelectedItem = _CategoryTab;
            DispatcherQueue.TryEnqueue(FocusCurrentPage);
        }
        if (args.PropertyName == nameof(HistoryCategoriesViewModel.SelectedOption) && _viewModel.Filters.Categories.SelectedOption is { } selected)
            _Categories.ScrollIntoView(selected);
    }

    private void FocusCurrentPage()
    {
        if (_disposed || !_isActive || _viewModel.HasModalOperation)
            return;

        if (_viewModel.Filters.Categories.IsSettingsOpen)
            _SettingsTabs.SelectedItem?.Focus(FocusState.Programmatic);
        else
            _SearchTextBox.Focus(FocusState.Programmatic);
    }

    private async void HandleCategoryAction(HistoryCategoryRequest request) =>
        await Dialogs.HandleCategoryActionAsync(request,
            editor => ShowDialogAsync(new HistoryCategoryDialog(editor)));

    private void GalleryTransfers_Loaded(object sender, RoutedEventArgs _)
    {
        // Commands belong to Transfers. The template's x:Bind parameters still refer to the current record.
        ((Grid)sender).DataContext = _viewModel.Transfers;
    }

    private async void GalleryCopy_Click(object sender, RoutedEventArgs _)
    {
        if (sender is Button { DataContext: HistoryRecordVM record })
            await _viewModel.HandleCopyButtonAsync(record, false);
    }

    private void GalleryStar_Click(object sender, RoutedEventArgs _)
    {
        if (sender is Button { DataContext: HistoryRecordVM record })
            _viewModel.Actions.ChangeStarStatusCommand.Execute(record);
    }

    private void UpdateBrowserLayout()
    {
        var narrow = _HistoryWindowGrid.ActualWidth < 720 || _viewModel.ShowPreviewPanel;
        HistoryListModeProxy.Current.ShowLabels = !narrow;
        _Sidebar.Width = narrow ? 58 : 144;
        var available = _MainContentGrid.ActualWidth;
        if (_viewModel.ShowPreviewPanel && available > 0)
            _ListView.Width = _viewModel.GetListViewWidth(available);
    }

    private void UpdateBrowserMode()
    {
        var gallery = _viewModel.ShowImageGallery;
        var panel = (ItemsPanelTemplate)_HistoryWindowGrid.Resources[gallery ? "GalleryPanel" : "RowsPanel"];
        if (_ListView.ItemsPanel == panel)
            return;
        _ListView.ItemsPanel = panel;
        _ListView.ItemContainerStyle = (Style)_HistoryWindowGrid.Resources[gallery ? "GalleryContainer" : "RowContainer"];
        _ListView.ItemTemplate = (DataTemplate)_HistoryWindowGrid.Resources[gallery ? "GalleryTemplate" : "RowTemplate"];
        DispatcherQueue.TryEnqueue(UpdateGalleryColumns);
    }

    int IHistoryWindow.GalleryColumnCount =>
        _ListView.ItemsPanelRoot is ItemsWrapGrid { MaximumRowsOrColumns: > 0 } grid ? grid.MaximumRowsOrColumns : 1;

    private void UpdateGalleryColumns()
    {
        if (_ListView.ItemsPanelRoot is ItemsWrapGrid grid)
        {
            var available = Math.Max(1, _ListView.ActualWidth - 16);
            grid.MaximumRowsOrColumns = Math.Max(1, (int)(available / 164));
            grid.ItemWidth = Math.Floor(available / grid.MaximumRowsOrColumns);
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

        async void NotifyScrollViewerChange(DependencyObject sender, DependencyProperty property) =>
            await _viewModel.Browser.NotifyScrollPositionAsync(scroll.VerticalOffset, scroll.ViewportHeight, scroll.ExtentHeight);

        scroll.RegisterPropertyChangedCallback(ScrollViewer.VerticalOffsetProperty, NotifyScrollViewerChange);
        scroll.RegisterPropertyChangedCallback(ScrollViewer.ViewportHeightProperty, NotifyScrollViewerChange);
        scroll.RegisterPropertyChangedCallback(ScrollViewer.ExtentHeightProperty, (sender, property) =>
        {
            NotifyScrollViewerChange(sender, property);
            if (_restoreScrollPending)
            {
                ScheduleRestoreScrollOffset();
            }
        });
        ScheduleRestoreScrollOffset();
    }

    internal void RequestRestoreScrollOffset(double? offsetY)
    {
        _restoreOffsetY = offsetY;
        _restoreScrollPending = true;
        ScheduleRestoreScrollOffset();
    }

    private void ScheduleRestoreScrollOffset()
    {
        if (!_restoreScrollPending || _scrollViewer is null || _disposed)
            return;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RestoreScrollOffset);
    }

    private void RestoreScrollOffset()
    {
        if (!_restoreScrollPending || _scrollViewer is not { } scroll || _disposed)
            return;

        if (_restoreOffsetY is { } offsetY)
        {
            if (offsetY > 0 && scroll.ScrollableHeight <= 0)
                return;

            _restoreScrollPending = false;
            scroll.ChangeView(null, Math.Clamp(offsetY, 0, scroll.ScrollableHeight), null, disableAnimation: true);
        }
        else
        {
            _restoreScrollPending = false;
            ScrollToSelectedItem();
        }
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
            if (_ListView.ContainerFromIndex(i) is not ListViewItem row || row.Content is not HistoryRecordVM record)
                continue;
            var top = row.TransformToVisual(scroll).TransformPoint(default).Y;
            if (new HistoryRowPosition(top, row.ActualHeight, scroll.ViewportHeight).CanShowQuickAction)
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
            _viewModel.Filters.SearchText = textBox.Text;
        }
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
            Source = _viewModel.Filters,
            Path = new PropertyPath(nameof(HistoryFiltersViewModel.PinnedTags)),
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

    private void PreviewSplitter_PointerEntered(object _, PointerRoutedEventArgs _1) => _SplitterGrip.Opacity = 0.6;

    private void PreviewSplitter_PointerExited(object _, PointerRoutedEventArgs _1)
    {
        if (!_viewModel.IsDraggingSplitter)
            _SplitterGrip.Opacity = 0.22;
    }

    private void PreviewSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_viewModel.IsDraggingSplitter || !_PreviewSplitter.CapturePointer(e.Pointer))
            return;

        _viewModel.BeginSplitterDrag(e.Pointer.PointerId, e.GetCurrentPoint(_MainContentGrid).Position.X, _ListView.ActualWidth);
        e.Handled = true;
    }

    private void PreviewSplitter_PointerMoved(object _, PointerRoutedEventArgs e)
    {
        var x = e.GetCurrentPoint(_MainContentGrid).Position.X;
        if (_viewModel.MoveSplitter(e.Pointer.PointerId, x, _MainContentGrid.ActualWidth) is not { } width)
            return;

        _ListView.Width = width;
        e.Handled = true;
    }

    private void PreviewSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!FinishSplitterDrag(e.Pointer.PointerId))
            return;

        _PreviewSplitter.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private bool FinishSplitterDrag(long pointerId)
    {
        if (!_viewModel.EndSplitterDrag(pointerId))
            return false;

        _SplitterGrip.Opacity = 0.22;
        return true;
    }
}
