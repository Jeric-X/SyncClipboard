using SyncClipboard.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using Hotkey = SyncClipboard.Core.Models.Keyboard.Hotkey;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Desktop.Controls;
using SyncClipboard.Desktop.Utilities;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SyncClipboard.Desktop.Views;

public partial class HistoryWindow : Window, IHistoryWindow, IHistoryMenuView
{
    private readonly HistoryCategoryDrag _categoryDrag;
    private readonly HistoryListBoxInteraction _listInteraction;

    private HistoryContextMenu Menu => new(_viewModel.Selection, _viewModel.Actions, this);
    private HistoryShortcutSettingsViewModel? _shortcuts;
    private HistoryDialogs? _dialogs;
    private HistoryDialogs Dialogs => _dialogs ??=
        _viewModel.CreateDialogs(new AvaloniaDialog(this), () => _SearchTextBox.Focus());

    public async void ShowTagPicker() => await Dialogs.ShowTagPickerAsync(async (record, picker, token) =>
    {
        if (!IsVisible)
            return;

        ScrollToSelectedItem();
        _ListBox.UpdateLayout();
        var anchor = _ListBox.ContainerFromItem(record) as Control ?? _ListBox;
        var view = new HistoryTagPickerView(picker);
        var flyout = view.ShowAt(anchor);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        flyout.Closed += (_, _) => closed.TrySetResult();
        using var close = token.Register(flyout.Hide);
        await closed.Task;
        if (view.ClosedByKeyboard && IsVisible && IsActive)
            _SearchTextBox.Focus();
    });

    public void NavigateTagFilter(bool forward) =>
        _tagNavigation.Navigate(_TagFilterItems, _TagFilterScroll, _viewModel, forward);

    public void NavigateTagFilterVertically(bool down) =>
        _tagNavigation.Navigate(_TagFilterItems, _TagFilterScroll, _viewModel, down, vertical: true);

    private void TagFilterScroll_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y == 0)
            return;
        _tagNavigation.ScrollByWheel(_TagFilterItems, _TagFilterScroll, e.Delta.Y);
        e.Handled = true;
    }

    private bool _tagsExpanded;
    private readonly HistoryTagNavigation _tagNavigation = new();

    private void TagFilterItems_LayoutUpdated(object? _, EventArgs __)
    {
        if (_TagFilterItems.ItemsPanelRoot is null)
            return;

        var (canExpand, maxHeight) = _tagNavigation.KeepSelectionVisible(_TagFilterItems, _TagFilterScroll, _tagsExpanded);
        if (!canExpand && _tagsExpanded)
            SetTagsExpanded(false);
        _ExpandTagsButton.IsVisible = canExpand;
        if (Math.Abs(_TagFilterScroll.MaxHeight - maxHeight) > 0.5)
            _TagFilterScroll.MaxHeight = maxHeight;
    }

    private void ExpandTags_Click(object? _, RoutedEventArgs __) => ToggleTagBarExpanded();

    public void ToggleTagBarExpanded()
    {
        if (!_ExpandTagsButton.IsVisible)
            return;
        SetTagsExpanded(!_tagsExpanded);
        TagFilterItems_LayoutUpdated(this, EventArgs.Empty);
    }

    private void SetTagsExpanded(bool expanded)
    {
        _tagsExpanded = expanded;
        _ExpandTagsIcon.Glyph = expanded ? "\uE70E" : "\uE70D";
        var label = expanded ? Strings.HistoryTagsCollapse : Strings.HistoryTagsExpand;
        ToolTip.SetTip(_ExpandTagsButton, label);
        Avalonia.Automation.AutomationProperties.SetName(_ExpandTagsButton, label);
    }

    private readonly HistoryViewModel _viewModel;
    private readonly ILogger _logger;
    internal bool AllowClose { get; set; }
    public HistoryViewModel ViewModel => _viewModel;
    public HistoryWindow() : this(App.Current.Services.GetRequiredService<HistoryViewModel>(), App.Current.Services.GetRequiredService<ILogger>())
    {
        _ = _viewModel.Init(this);
    }

    protected internal HistoryWindow(HistoryViewModel model, ILogger logger)
    {
        _viewModel = model;
        _logger = logger;
        DataContext = ViewModel;

        this.ExtendClientAreaToDecorationsHint = true;
        if (!OperatingSystem.IsMacOS())
            this.WindowDecorations = WindowDecorations.BorderOnly;

        InitializeComponent();
        AddChoices(_ListModeMenu, _viewModel.ListModeOptions, _viewModel.ListMode, value => _viewModel.ListMode = value);
        AddChoices(_UiScaleMenu, HistoryViewModel.UiScaleOptions, _viewModel.UiScalePercent, value => _viewModel.UiScalePercent = value);
        ApplyUiScale();

        // Start the native move before the list or scroll viewer can capture the press.
        _Sidebar.AddHandler(PointerPressedEvent, WindowSpace_PointerPressed, RoutingStrategies.Tunnel);
        _TagBar.AddHandler(PointerPressedEvent, WindowSpace_PointerPressed, RoutingStrategies.Tunnel);
        _HeaderBackground.PointerPressed += WindowSpace_PointerPressed;
        _categoryDrag = new(_Categories, _CategoryMarker, _CategoryDragLabel, MoveCategory);
        _CategorySettingsView.ActionRequested += HandleCategoryAction;
        _SettingsTabs.SelectionChanged += (_, _) =>
        {
            if (_SettingsTabs.SelectedIndex == 1)
                LoadShortcuts();
        };
        _PreviewPanel.TitleEditRequested += async record => await EditTitleAsync(record);
        _TagFilterScroll.AddHandler(PointerWheelChangedEvent, TagFilterScroll_PointerWheelChanged, RoutingStrategies.Tunnel);
        _TagFilterScroll.ScrollChanged += (_, _) => _tagNavigation.SnapToRow(_TagFilterItems, _TagFilterScroll);
        // Handle configured keys before the search box, without intercepting modal dialog input.
        _HistoryContent.AddHandler(KeyDownEvent, HistoryWindow_KeyDown, RoutingStrategies.Tunnel);
        _HistoryContent.AddHandler(KeyUpEvent, HistoryWindow_KeyUp, RoutingStrategies.Tunnel);
        _ListBox.LayoutUpdated += (_, _) => _viewModel.RefreshQuickActionHints();
        if (OperatingSystem.IsLinux())
            WindowDecorationsTheme = (ControlTheme)this.FindResource("LinuxHistoryWindowDecorationsTheme")!;

        InitializeScrollWatcher();
        _PreviewSplitter.PointerCaptureLost += (_, e) => FinishSplitterDrag(e.Pointer.Id);
        _HistoryContent.SizeChanged += (_, _) => UpdateBrowserLayout();
        _MainContentGrid.SizeChanged += (_, _) => UpdateBrowserLayout();
        _ListBox.SizeChanged += (_, e) => _ListBox.Classes.Set("NarrowList", e.NewSize.Width < 240);
        _viewModel.Filters.Categories.PropertyChanged += OnCategoriesChanged;
        _listInteraction = new(_ListBox, _viewModel);
        _viewModel.Selection.PropertyChanged += SelectionChanged;
        UpdateSelectionIcons();
        Closed += (_, _) =>
        {
            _viewModel.PropertyChanging -= OnViewModelPropertyChanging;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Filters.Categories.PropertyChanged -= OnCategoriesChanged;
            _shortcuts?.Dispose();
            _viewModel.Selection.PropertyChanged -= SelectionChanged;
            _listInteraction.Detach();
            _PreviewPanel.ViewModel = null!;
            _PreviewPanel.SelectedItem = null!;
            DataContext = null;
        };

        this.Deactivated += (_, _) =>
        {
            ResetPointerInteractionState();
            _viewModel.OnLostFocus();
        };
        this.Activated += (_, _) =>
        {
            _viewModel.OnGotFocus();
            FocusCurrentPage();
        };

        Height = _viewModel.Height;
        Width = _viewModel.Width;
        this.SizeChanged += (_, _) =>
        {
            _viewModel.Height = (int)Height;
            _viewModel.Width = (int)Width;
        };

        this.Topmost = _viewModel.IsTopmost;

        // 初始化预览面板布局
        UpdateListViewWidthForPreviewPanel();
        UpdateBrowserMode();

        _viewModel.PropertyChanging += OnViewModelPropertyChanging;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanging(object? sender, PropertyChangingEventArgs e)
    {
        if (e.PropertyName is nameof(HistoryViewModel.ShowPreviewPanel) or nameof(HistoryViewModel.ListMode)
            or nameof(HistoryViewModel.UiScalePercent))
            HistoryListScrollAnchor.PreserveSelectedItemPosition(_ListBox);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HistoryViewModel.ShowPreviewPanel):
                UpdateListViewWidthForPreviewPanel();
                break;
            case nameof(HistoryViewModel.ShowImageGallery):
                UpdateBrowserMode();
                break;
            case nameof(HistoryViewModel.ListMode):
                SelectChoice(_ListModeMenu, _viewModel.ListMode);
                break;
            case nameof(HistoryViewModel.UiScalePercent):
                SelectChoice(_UiScaleMenu, _viewModel.UiScalePercent);
                ApplyUiScale();
                break;
        }
    }

    private async void MoveCategory(int from, int to)
    {
        try
        {
            var categories = _viewModel.Filters.Categories;
            categories.Options.Move(from, to);
            _Categories.SetCurrentValue(ListBox.SelectedItemProperty, categories.SelectedOption);
            categories.SaveOrder();
        }
        catch (Exception ex)
        {
            using var hold = _viewModel.HoldForModalOperation();
            await new AvaloniaDialog(this).ShowMessageAsync(Strings.HistoryCategoryEdit, ex.Message);
        }
    }

    private void Category_SelectionChanged(object? _, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count > 0 && e.AddedItems[0] is HistoryCategoryOption option)
            _viewModel.Filters.Categories.Select(option);
    }

    private void OnCategoriesChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(HistoryCategoriesViewModel.Options))
            _categoryDrag.Cancel();
        if (args.PropertyName == nameof(HistoryCategoriesViewModel.IsSettingsOpen))
        {
            _SettingsTabs.SelectedIndex = 0;
            Dispatcher.UIThread.Post(FocusCurrentPage, DispatcherPriority.Input);
        }
        if (args.PropertyName == nameof(HistoryCategoriesViewModel.SelectedOption) && _viewModel.Filters.Categories.SelectedOption is { } selected)
            _Categories.ScrollIntoView(selected);
    }

    private void FocusCurrentPage()
    {
        if (!IsVisible || _viewModel.HasModalOperation)
            return;

        if (_viewModel.Filters.Categories.IsSettingsOpen)
            _SettingsTabs.ContainerFromIndex(_SettingsTabs.SelectedIndex)?.Focus();
        else
            _SearchTextBox.Focus();
    }

    private async void HandleCategoryAction(HistoryCategoryRequest request) =>
        await Dialogs.HandleCategoryActionAsync(request,
            editor => new HistoryCategoryDialog(editor).ShowAsync(this));

    private async void GalleryCopy_Click(object? sender, RoutedEventArgs _)
    {
        if (sender is Button { DataContext: HistoryRecordVM record })
            await _viewModel.HandleCopyButtonAsync(record, false);
    }

    private void UpdateBrowserLayout()
    {
        var narrow = _HistoryContent.Bounds.Width < 720 || _viewModel.ShowPreviewPanel;
        _Sidebar.Classes.Set("CompactSidebar", narrow);
        _Sidebar.Width = narrow ? 58 : 144;
        _DragArea.Width = narrow ? 88 : 144;
        var available = _MainContentGrid.Bounds.Width;
        if (_viewModel.ShowPreviewPanel && available > 0)
            _ListBox.Width = _viewModel.GetListViewWidth(available);
    }

    private void UpdateBrowserMode()
    {
        var gallery = _viewModel.ShowImageGallery;
        if (_ListBox.Classes.Contains("gallery") == gallery)
            return;
        _ListBox.Classes.Set("gallery", gallery);
        _ListBox.ItemsPanel = (ITemplate<Panel?>)Resources[gallery ? "GalleryPanel" : "RowsPanel"]!;
        _ListBox.ItemTemplate = (Avalonia.Controls.Templates.IDataTemplate)Resources[gallery ? "GalleryTemplate" : "RowTemplate"]!;
    }

    private void HistoryWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _categoryDrag.Cancel())
        {
            e.Handled = true;
            return;
        }

        if (_viewModel.HasModalOperation)
            return;

        var key = Utilities.KeyboardMap.ConvertFromAvalonia(e.Key);

        if (!key.HasValue)
        {
            _logger.Write($"Avalonia key '{e.Key}' is not supported by KeyboardMap. Please add mapping for this key.");
            return;
        }

        e.Handled = _viewModel.HandleKeyPress(key.Value, GetModifiers(e.KeyModifiers));
    }

    private void HistoryWindow_KeyUp(object? sender, KeyEventArgs e)
    {
        var key = Utilities.KeyboardMap.ConvertFromAvalonia(e.Key);
        _viewModel.HandleKeyRelease(key, GetModifiers(e.KeyModifiers));
    }

    private void WindowSpace_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Mouse
            || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        for (var node = e.Source as Visual; node != null && node != sender; node = node.GetVisualParent())
        {
            if (node is Button or ListBoxItem or ScrollBar)
                return;
        }

        e.Handled = true;
        BeginMoveDrag(e);
    }

    private static Hotkey GetModifiers(KeyModifiers modifiers)
    {
        var isShiftPressed = modifiers.HasFlag(KeyModifiers.Shift);
        var isAltPressed = modifiers.HasFlag(KeyModifiers.Alt);
        var isCtrlPressed = modifiers.HasFlag(KeyModifiers.Control);
        var isMetaPressed = modifiers.HasFlag(KeyModifiers.Meta);
        return Hotkey.FromModifiers(isShiftPressed, isAltPressed, isCtrlPressed, isMetaPressed);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        ResetPointerInteractionState();
        if (AllowClose || e.CloseReason == WindowCloseReason.ApplicationShutdown || e.CloseReason == WindowCloseReason.OSShutdown)
        {
            base.OnClosing(e);
            return;
        }
        this.Hide();
        e.Cancel = true;
    }

    public virtual void Show(bool activate)
    {
        var previousShowActivated = ShowActivated;
        ShowActivated = activate;
        if (!IsVisible)
        {
            Show();
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        if (activate)
        {
            Activate();
        }
        ShowActivated = previousShowActivated;
    }

    public new virtual void Hide()
    {
        ResetPointerInteractionState();
        base.Hide();
    }

    public void CenterOnScreen(int width, int height)
    {
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    bool IHistoryWindow.IsEditingSearch => _SearchTextBox.IsKeyboardFocusWithin && !string.IsNullOrEmpty(_SearchTextBox.Text);

    int IHistoryWindow.GalleryColumnCount => (_ListBox.ItemsPanelRoot as HistoryGalleryPanel)?.ColumnCount ?? 1;

    public void FocusSearch()
    {
        _SearchTextBox.Focus();
        _SearchTextBox.SelectAll();
    }

    private void ClearSearch_Click(object? sender, RoutedEventArgs e)
    {
        _viewModel.Filters.SearchText = string.Empty;
        _SearchTextBox.Focus();
    }

    public void ScrollToSelectedItem()
    {
        if (_ListBox.SelectedItem != null)
        {
            _ListBox.ScrollIntoView(_ListBox.SelectedItem);
        }
    }

    private void InitializeScrollWatcher()
    {
        if (_ListBox.GetValue(ListBox.ScrollProperty) is ScrollViewer existing)
        {
            AttachScrollViewerWatcher(existing);
            return;
        }

        void handler(object? s, AvaloniaPropertyChangedEventArgs e)
        {
            try
            {
                if (e.Property != ListBox.ScrollProperty)
                    return;
                if (e.NewValue is not ScrollViewer sv)
                    return;

                _ListBox.PropertyChanged -= handler;
                AttachScrollViewerWatcher(sv);
            }
            catch { }
        }

        _ListBox.PropertyChanged += handler;
    }

    private void AttachScrollViewerWatcher(ScrollViewer scroll)
    {
        _scrollViewer = scroll;
        scroll.PropertyChanged += async (_, e) =>
        {
            if (e.Property != ScrollViewer.OffsetProperty && e.Property != ScrollViewer.ViewportProperty && e.Property != ScrollViewer.ExtentProperty)
                return;

            var offsetY = scroll.Offset.Y;
            var viewport = scroll.Viewport.Height;
            var extent = scroll.Extent.Height;

            await ViewModel.Browser.NotifyScrollPositionAsync(offsetY, viewport, extent);
        };
    }

    private ScrollViewer? _scrollViewer = null;

    IReadOnlyList<HistoryRecordVM> IHistoryWindow.GetVisibleHistoryRecords() => GetVisibleHistoryRecords(_ListBox);

    int? IHistoryWindow.GetPrefetchItemCount(double offsetY, double viewportHeight) =>
        (_ListBox.ItemsPanelRoot as HistoryGalleryPanel)?.GetPrefetchItemCount(offsetY, viewportHeight);

    internal static IReadOnlyList<HistoryRecordVM> GetVisibleHistoryRecords(ListBox list)
    {
        if (list.Scroll is not ScrollViewer scroll)
            return [];
        return list.GetRealizedContainers()
            .Where(row => row.TranslatePoint(default, scroll) is { } position &&
                new HistoryRowPosition(position.Y, row.Bounds.Height, scroll.Viewport.Height).CanShowQuickAction)
            .OrderBy(list.IndexFromContainer)
            .Select(row => row.DataContext).OfType<HistoryRecordVM>().ToArray();
    }

    public bool GetScrollViewMetrics(out double offsetY, out double viewportHeight, out double extentHeight)
    {
        offsetY = 0;
        viewportHeight = 0;
        extentHeight = 0;
        if (_scrollViewer != null)
        {
            var offset = _scrollViewer.Offset;
            offsetY = offset.Y;
            viewportHeight = _scrollViewer.Viewport.Height;
            extentHeight = _scrollViewer.Extent.Height;
            return true;
        }
        return false;
    }

    internal bool RestoreScrollOffset(double offsetY)
    {
        if (_scrollViewer is null)
        {
            return false;
        }

        var maxOffset = Math.Max(0, _scrollViewer.Extent.Height - _scrollViewer.Viewport.Height);
        _scrollViewer.Offset = new Vector(_scrollViewer.Offset.X, Math.Clamp(offsetY, 0, maxOffset));
        return true;
    }

    private sealed class ChoiceMenuItem(Action select) : FARadioMenuFlyoutItem
    {
        protected override void OnClick()
        {
            // FluentAvalonia toggles even the checked radio item.
            if (IsChecked)
                return;

            base.OnClick();
            select();
        }
    }

    private static void AddChoices<T>(FAMenuFlyoutSubItem menu, IReadOnlyList<(T Value, string Text)> choices,
        T current, Action<T> select)
    {
        foreach (var (value, text) in choices)
        {
            menu.Items.Add(new ChoiceMenuItem(() => select(value))
            {
                Text = text,
                Tag = value,
                IsChecked = Equals(current, value)
            });
        }
    }

    private static void SelectChoice(FAMenuFlyoutSubItem menu, object current)
    {
        foreach (var item in menu.Items.OfType<ChoiceMenuItem>())
            item.IsChecked = current.Equals(item.Tag);
    }

    private void ApplyUiScale()
    {
        var scale = _viewModel.UiScalePercent / 100d;
        _ScaleHost.LayoutTransform = new Avalonia.Media.ScaleTransform(scale, scale);
        // macOS keeps the native traffic lights at their original size.
        _DragArea.MinWidth = 80 / scale;
        _HistoryContent.SetValue(PreviewImage.UiScaleProperty, scale);
        MinWidth = 512 * scale;
        MinHeight = 300 * scale;
    }

    private void HistoryFlyout_Opening(object? sender, EventArgs e) => _viewModel.OnPopupOpened();

    private async void ItemContextFlyout_Opening(object? sender, EventArgs e)
    {
        _viewModel.OnPopupOpened();
        if (sender is not FAMenuFlyout flyout)
            return;
        flyout.Items.Clear();
        if (flyout.Target?.DataContext is not HistoryRecordVM record)
            return;

        var entries = await Menu.ForRecordAsync(record);
        if (entries is not null && ReferenceEquals(flyout.Target?.DataContext, record))
            SetMenuItems(flyout, entries);
    }

    private static void SetMenuItems(FAMenuFlyout flyout, IEnumerable<HistoryMenuEntry> entries)
    {
        flyout.Items.Clear();
        foreach (var entry in entries)
        {
            if (entry == HistoryMenuEntry.Separator)
                flyout.Items.Add(new FAMenuFlyoutSeparator());
            else
                flyout.Items.Add(new FAMenuFlyoutItem { Text = entry.Text, Command = entry.Command, CommandParameter = entry.Parameter });
        }
    }

    private async void EditTags_Click(object? _, RoutedEventArgs __) =>
        await EditTagsAsync();

    private void TagContextFlyout_Opening(object? sender, EventArgs e)
    {
        _viewModel.OnPopupOpened();
        if (sender is not FAMenuFlyout flyout)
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

    private void LoadShortcuts()
    {
        if (_shortcuts is not null)
            return;

        var model = _shortcuts = _viewModel.CreateShortcutSettings(new AvaloniaDialog(this));
        _ShortcutsView.DataContext = model;
        _ShortcutsView.ResetRequested += async setting => await Dialogs.ResetShortcutAsync(model, setting);
        _ShortcutsView.EditRequested += async setting => await Dialogs.EditShortcutAsync(model, setting, async () =>
        {
            var dialog = (HotkeyEditDialog)Resources["HistoryShortcutEditor"]!;
            dialog.DataContext = model;
            dialog.Title = setting.Name;
            await dialog.ShowAsync(this);
        });
    }

    public Task EditRecordShortcutAsync(HistoryRecordVM record) => Dialogs.EditRecordShortcutAsync(record, async editor =>
    {
        var dialog = (HotkeyEditDialog)Resources["RecordShortcutEditor"]!;
        dialog.DataContext = editor;
        return await dialog.ShowAsync(this) == FAContentDialogResult.Primary;
    });

    public Task EditTitleAsync(HistoryRecordVM record) => Dialogs.EditTitleAsync(record, async (title, current) =>
    {
        var dialog = new HistoryTitleDialog(title, current);
        return await dialog.ShowAsync(this) == FAContentDialogResult.Primary ? dialog.Text : null;
    });

    public Task RenameTagAsync(string name) =>
        Dialogs.RenameTagAsync(name, editor => new HistoryTagRenameDialog(editor).ShowAsync(this));

    private async void TagBarSettings_Click(object? _, RoutedEventArgs __) =>
        await EditTagBarAsync();

    public Task EditTagBarAsync() =>
        Dialogs.EditTagBarAsync((editor, save) => new HistoryTagBarSettingsDialog(editor, save).ShowAsync(this));

    public Task EditTagsAsync() =>
        Dialogs.EditTagsAsync((editor, save) => new HistoryTagEditorDialog(editor, save).ShowAsync(this), focusSearch: true);

    private void RecordSelectionCheckBox_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: HistoryRecordVM record })
            _viewModel.HandleSelectionCheckBoxClick(record);
        e.Handled = true;
    }

    private void SelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HistorySelectionViewModel.IsCurrentFilterFullySelected)
            or nameof(HistorySelectionViewModel.AreSelectedRecordsStarred))
            UpdateSelectionIcons();
    }

    private void UpdateSelectionIcons()
    {
        _SelectAllIcon.Text = _viewModel.Selection.IsCurrentFilterFullySelected == true ? "\uE73A" : "\uE739";
        _ToggleStarIcon.Text = _viewModel.Selection.AreSelectedRecordsStarred ? "\uE735" : "\uE734";
    }

    private void Image_DoubleTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Control { DataContext: HistoryRecordVM record })
        {
            return;
        }
        _viewModel.HandleImageDoubleClick(record);
    }

    public void ScrollToTop()
    {
        _scrollViewer?.ScrollToHome();
    }

    public void SetTopmost(bool topmost)
    {
        this.Topmost = topmost;
    }

    public virtual NativeWindowInfo? GetNativeWindowInfo()
    {
        var handle = this.TryGetPlatformHandle();
        if (handle is null || handle.Handle == nint.Zero)
        {
            return null;
        }

        return handle.HandleDescriptor switch
        {
            "HWND" => new WindowsNativeWindowInfo
            {
                ProcessId = Environment.ProcessId,
                WindowHandle = handle.Handle
            },
            "NSWindow" => new MacNativeWindowInfo
            {
                ProcessId = Environment.ProcessId,
                BundleIdentifier = Environment.ProcessPath ?? string.Empty,
                WindowTitle = Title ?? string.Empty,
                Bounds = new ScreenPosition
                {
                    X = Position.X,
                    Y = Position.Y,
                    Width = (int)Width,
                    Height = (int)Height
                }
            },
            _ => null
        };
    }

    // 在 macOS 上，ViewModel 的 Width 和 Height 已经是物理像素值，不需要再乘以 RenderScaling
    private (int Width, int Height) GetPhysicalPixelSize()
    {
        if (OperatingSystem.IsMacOS())
        {
            return (_viewModel.Width, _viewModel.Height);
        }
        var scale = this.RenderScaling;
        return ((int)Math.Round(_viewModel.Width * scale), (int)Math.Round(_viewModel.Height * scale));
    }

    public bool SetNearCaretPosition(ScreenPosition caretPosition)
    {
        var screens = Screens.All;
        var screen = screens.FirstOrDefault(s => s.Bounds.Contains(new PixelPoint(caretPosition.X, caretPosition.Y)))
                     ?? Screens.Primary;

        if (screen == null)
        {
            return false;
        }

        var workArea = screen.WorkingArea;
        var (windowWidth, windowHeight) = GetPhysicalPixelSize();

        var (posX, posY) = WindowPositionHelper.CalculateNearCaretPosition(
            caretPosition, windowWidth, windowHeight,
            workArea.X, workArea.Y, workArea.Width, workArea.Height);

        this.WindowStartupLocation = WindowStartupLocation.Manual;
        this.Position = new PixelPoint(posX, posY);
        return true;
    }

    public bool SetNearMousePosition(ScreenPosition mousePosition)
    {
        var screens = Screens.All;
        var screen = screens.FirstOrDefault(s => s.Bounds.Contains(new PixelPoint(mousePosition.X, mousePosition.Y)))
                     ?? Screens.Primary;

        if (screen == null)
        {
            return false;
        }

        var workArea = screen.WorkingArea;
        var (windowWidth, windowHeight) = GetPhysicalPixelSize();

        var (posX, posY) = WindowPositionHelper.CalculateNearMousePosition(
            mousePosition, windowWidth, windowHeight,
            workArea.X, workArea.Y, workArea.Width, workArea.Height);

        this.WindowStartupLocation = WindowStartupLocation.Manual;
        this.Position = new PixelPoint(posX, posY);
        return true;
    }

    public bool SetPositionOnScreen(int screenX, int screenY)
    {
        var screens = Screens.All;
        var targetScreen = screens.FirstOrDefault(s => s.Bounds.Contains(new PixelPoint(screenX, screenY)))
                           ?? Screens.Primary;

        if (targetScreen == null)
        {
            return false;
        }

        var workArea = targetScreen.WorkingArea;
        var (windowWidth, windowHeight) = GetPhysicalPixelSize();

        var (x, y) = WindowPositionHelper.CalculateCenterOnScreenPosition(
            windowWidth, windowHeight,
            workArea.X, workArea.Y, workArea.Width, workArea.Height);

        this.WindowStartupLocation = WindowStartupLocation.Manual;
        this.Position = new PixelPoint(x, y);
        return true;
    }

    private void UpdateListViewWidthForPreviewPanel()
    {
        var preview = _viewModel.ShowPreviewPanel;
        var fill = new GridLength(1, GridUnitType.Star);
        _MainContentGrid.ColumnDefinitions[0].Width = preview ? GridLength.Auto : fill;
        _MainContentGrid.ColumnDefinitions[2].Width = preview ? fill : GridLength.Auto;
        if (!preview)
            _ListBox.Width = double.NaN;
        UpdateBrowserLayout();
    }

    private void ResetPointerInteractionState()
    {
        _categoryDrag.Cancel();
        _listInteraction.CancelPointer();
        _PreviewPanel.ResetPendingDrag();
    }

    private void PreviewSplitter_PointerEntered(object sender, PointerEventArgs e) => _SplitterGrip.Opacity = 0.6;

    private void PreviewSplitter_PointerExited(object sender, PointerEventArgs e)
    {
        if (!_viewModel.IsDraggingSplitter)
            _SplitterGrip.Opacity = 0.22;
    }

    private void PreviewSplitter_PointerPressed(object sender, PointerPressedEventArgs e)
    {
        if (_viewModel.IsDraggingSplitter)
            return;

        e.Pointer.Capture(_PreviewSplitter);
        _viewModel.BeginSplitterDrag(e.Pointer.Id, e.GetPosition(_MainContentGrid).X, _ListBox.Bounds.Width);
        e.Handled = true;
    }

    private void PreviewSplitter_PointerMoved(object sender, PointerEventArgs e)
    {
        var x = e.GetPosition(_MainContentGrid).X;
        if (_viewModel.MoveSplitter(e.Pointer.Id, x, _MainContentGrid.Bounds.Width) is not { } width)
            return;

        _ListBox.Width = width;
        e.Handled = true;
    }

    private void PreviewSplitter_PointerReleased(object sender, PointerReleasedEventArgs e)
    {
        if (!FinishSplitterDrag(e.Pointer.Id))
            return;

        e.Pointer.Capture(null);
    }

    private bool FinishSplitterDrag(long pointerId)
    {
        if (!_viewModel.EndSplitterDrag(pointerId))
            return false;

        _SplitterGrip.Opacity = 0.22;
        return true;
    }
}
