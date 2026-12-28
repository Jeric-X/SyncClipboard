using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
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
using System.Collections.Specialized;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SyncClipboard.Desktop.Views;

public partial class HistoryWindow : Window, IHistoryWindow
{
    private readonly HistoryCategoryDrag _categoryDrag;

    public async void ShowTagPicker()
    {
        if (_viewModel.HasModalOperation || _viewModel.IsMultiSelecting || _viewModel.SelectedItem is not { } record)
            return;

        using var hold = _viewModel.HoldForModalOperation();
        try
        {
            var picker = await _viewModel.CreateTagPickerAsync(record.Key);
            if (picker is null || _viewModel.IsMultiSelecting || _viewModel.SelectedItem?.Key != record.Key || !IsVisible)
                return;

            ScrollToSelectedItem();
            _ListBox.UpdateLayout();
            var anchor = _ListBox.ContainerFromItem(_viewModel.SelectedItem) as Control ?? _ListBox;
            var view = new HistoryTagPickerView(picker);
            var flyout = view.ShowAt(anchor);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void SelectionChanged(object? _, System.ComponentModel.PropertyChangedEventArgs args)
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
            if (view.ClosedByKeyboard && IsVisible && IsActive)
                _SearchTextBox.Focus();
        }
        catch (Exception ex)
        {
            await new AvaloniaDialog(this).ShowMessageAsync(Strings.HistoryTagsEdit, ex.Message);
        }
    }

    public void NavigateTagFilter(bool forward) =>
        HistoryTagNavigation.Navigate(_TagFilterItems, _TagFilterScroll, _viewModel, forward);

    public void NavigateTagFilterVertically(bool down) =>
        HistoryTagNavigation.Navigate(_TagFilterItems, _TagFilterScroll, _viewModel, down, vertical: true);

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
        if (_TagFilterItems.ItemsPanelRoot is not { } panel)
            return;

        var rowLimit = _tagsExpanded ? 3 : 1;
        var rows = 0;
        var rowTop = double.NegativeInfinity;
        var height = 0d;
        foreach (var child in panel.Children)
        {
            var bounds = child.Bounds;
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
        _ExpandTagsButton.IsVisible = rows > 1;

        var maxHeight = rows > rowLimit ? height : double.PositiveInfinity;
        if (Math.Abs(_TagFilterScroll.MaxHeight - maxHeight) > 0.5)
            _TagFilterScroll.MaxHeight = maxHeight;

        _tagNavigation.KeepSelectionVisible(_TagFilterItems, _TagFilterScroll);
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
    public HistoryViewModel ViewModel => _viewModel;
    public HistoryWindow() : this(App.Current.Services.GetRequiredService<HistoryViewModel>(), App.Current.Services.GetRequiredService<ILogger>())
    {
        _ = _viewModel.Init(this);
    }

    internal HistoryWindow(HistoryViewModel model, ILogger logger)
    {
        _viewModel = model;
        _logger = logger;
        DataContext = ViewModel;

        this.ExtendClientAreaToDecorationsHint = true;
        if (!OperatingSystem.IsMacOS())
            this.WindowDecorations = WindowDecorations.BorderOnly;

        InitializeComponent();
        // Start the native move before the list or scroll viewer can capture the press.
        _Sidebar.AddHandler(PointerPressedEvent, WindowSpace_PointerPressed, RoutingStrategies.Tunnel);
        _TagBar.AddHandler(PointerPressedEvent, WindowSpace_PointerPressed, RoutingStrategies.Tunnel);
        _HeaderBackground.PointerPressed += WindowSpace_PointerPressed;
        _categoryDrag = new(_Categories, _CategoryMarker, _CategoryDragLabel, MoveCategory);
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
        MinWidth = 512;
        MinHeight = 300;
        _MainContentGrid.SizeChanged += (_, _) => UpdateBrowserLayout();
        _ListBox.SizeChanged += (_, e) =>
        {
            _ListBox.Classes.Set("NarrowList", e.NewSize.Width < 240);
            UpdateGalleryColumns();
        };
        _viewModel.Categories.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(HistoryCategoriesViewModel.Options))
                _categoryDrag.Cancel();
            if (args.PropertyName == nameof(HistoryCategoriesViewModel.SelectedOption) && _viewModel.Categories.SelectedOption is { } selected)
                _Categories.ScrollIntoView(selected);
        };
        ((INotifyCollectionChanged)_viewModel.VisibleSelectedItems).CollectionChanged += OnVisibleSelectedItemsCollectionChanged;
        ApplyListBoxSelectionMode();
        UpdateSelectAllIcon();
        UpdateToggleStarIcon();

        this.Deactivated += (_, _) =>
        {
            ResetPointerInteractionState();
            _viewModel.OnLostFocus();
        };
        this.Activated += (_, _) =>
        {
            _viewModel.OnGotFocus();
            _SearchTextBox.Focus();
        };

        Height = _viewModel.Height;
        Width = _viewModel.Width;
        this.SizeChanged += (_, _) =>
        {
            UpdateBrowserLayout();
            _viewModel.Height = (int)Height;
            _viewModel.Width = (int)Width;
        };

        this.Topmost = _viewModel.IsTopmost;

        // 初始化预览面板布局
        UpdateListViewWidthForPreviewPanel();
        UpdateBrowserMode();

        // 监听ViewModel属性变化
        _viewModel.PropertyChanging += (_, e) =>
        {
            if (e.PropertyName is nameof(HistoryViewModel.ShowPreviewPanel) or nameof(HistoryViewModel.CompactListWhenPreview))
                HistoryListScrollAnchor.PreserveSelectedItemPosition(_ListBox);
        };
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HistoryViewModel.ShowPreviewPanel))
            {
                UpdateListViewWidthForPreviewPanel();
            }
            else if (e.PropertyName == nameof(HistoryViewModel.ShowImageGallery))
            {
                UpdateBrowserMode();
            }
            else if (e.PropertyName == nameof(HistoryViewModel.IsMultiSelecting))
            {
                ApplyListBoxSelectionMode();
            }
            else if (e.PropertyName == nameof(HistoryViewModel.IsCurrentFilterFullySelected))
            {
                UpdateSelectAllIcon();
            }
            else if (e.PropertyName == nameof(HistoryViewModel.AreSelectedRecordsStarred))
            {
                UpdateToggleStarIcon();
            }
        };
    }

    private async void MoveCategory(int from, int to)
    {
        try
        {
            var categories = _viewModel.Categories;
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
            _viewModel.Categories.Selected = option;
    }

    private async void Category_Click(object? sender, RoutedEventArgs _)
    {
        if (_viewModel.HasModalOperation)
            return;
        using var hold = _viewModel.HoldForModalOperation();
        var messages = new AvaloniaDialog(this);
        try
        {
            while (true)
            {
                var manager = new HistoryCategoryManagerDialog(_viewModel.Categories);
                await manager.ShowAsync(this);
                if (manager.DeleteRequested && manager.Target is { } rule)
                {
                    if (await messages.ShowConfirmationAsync(Strings.HistoryCategoryDelete, string.Format(Strings.HistoryCategoryConfirm, rule.Name)))
                        _viewModel.Categories.Delete(rule);
                }
                else if (manager.EditRequested)
                {
                    var editor = new HistoryCategoryDialog(_viewModel, manager.Target);
                    await editor.ShowAsync(this);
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
            _SearchTextBox.Focus();
        }
    }

    private void GalleryDownload_Click(object? sender, RoutedEventArgs _)
    {
        if (sender is Button { DataContext: HistoryRecordVM record })
            _viewModel.DownloadRemoteProfileCommand.Execute(record);
    }

    private void GalleryStar_Click(object? sender, RoutedEventArgs _)
    {
        if (sender is Button { DataContext: HistoryRecordVM record })
            _viewModel.ChangeStarStatusCommand.Execute(record);
    }

    private void UpdateBrowserLayout()
    {
        var narrow = Bounds.Width < 720 || _viewModel.ShowPreviewPanel;
        _Sidebar.Classes.Set("CompactSidebar", narrow);
        _Sidebar.Width = narrow ? 58 : 144;
        _DragArea.Width = narrow ? 88 : 144;
        var available = _MainContentGrid.Bounds.Width;
        if (_viewModel.ShowPreviewPanel && available > 0)
            _ListBox.Width = Math.Clamp(_viewModel.ListViewWidth, 150, Math.Max(150, available - 300));
    }

    private void UpdateBrowserMode()
    {
        var gallery = _viewModel.ShowImageGallery;
        if (_ListBox.Classes.Contains("gallery") == gallery)
            return;
        _ListBox.Classes.Set("gallery", gallery);
        _ListBox.ItemsPanel = (ITemplate<Panel?>)Resources[gallery ? "GalleryPanel" : "RowsPanel"]!;
        _ListBox.ItemTemplate = (Avalonia.Controls.Templates.IDataTemplate)Resources[gallery ? "GalleryTemplate" : "RowTemplate"]!;
        Dispatcher.UIThread.Post(UpdateGalleryColumns, DispatcherPriority.Loaded);
    }

    private void UpdateGalleryColumns()
    {
        if (_ListBox.ItemsPanelRoot is UniformGrid grid)
            grid.Columns = Math.Max(1, (int)(_ListBox.Bounds.Width / 164));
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
        if (e.CloseReason == WindowCloseReason.ApplicationShutdown || e.CloseReason == WindowCloseReason.OSShutdown)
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

    public void FocusSearch()
    {
        _SearchTextBox.Focus();
        _SearchTextBox.SelectAll();
    }

    private void ClearSearch_Click(object? sender, RoutedEventArgs e)
    {
        _viewModel.SearchText = string.Empty;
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

            await ViewModel.NotifyScrollPositionAsync(offsetY, viewport, extent);
        };
    }

    private ScrollViewer? _scrollViewer = null;

    private BindingExpressionBase? _selectedItemBinding;

    private void ApplyListBoxSelectionMode()
    {
        // Detach before changing mode so the control cannot clear the preview in the VM.
        _selectedItemBinding?.Dispose();
        _selectedItemBinding = null;
        var selectionMode = _viewModel.IsMultiSelecting
            ? SelectionMode.Multiple
            : SelectionMode.Single;
        if (_ListBox.SelectionMode != selectionMode)
            _ListBox.SelectionMode = selectionMode;

        if (selectionMode == SelectionMode.Multiple)
            ApplyVisibleSelectionSnapshot();
        else
            _selectedItemBinding = _ListBox.Bind(ListBox.SelectedItemProperty, new Binding(nameof(HistoryViewModel.SelectedItem))
            {
                Source = _viewModel,
                Mode = BindingMode.TwoWay
            });
    }

    private void ApplyVisibleSelectionSnapshot()
    {
        if (!_viewModel.IsMultiSelecting
            || _ListBox.SelectedItems is not IList<object> selectedItems)
            return;

        selectedItems.Clear();
        foreach (var record in _viewModel.VisibleSelectedItems)
            SetVisibleRecordSelected(record, true);
    }

    private void SetVisibleRecordSelected(HistoryRecordVM record, bool selected)
    {
        if (_ListBox.SelectedItems is not IList<object> selectedItems)
            return;

        var current = selectedItems.OfType<HistoryRecordVM>()
            .FirstOrDefault(item => ReferenceEquals(item, record));
        if (selected && current is null)
            selectedItems.Add(record);
        else if (!selected && current is not null)
            selectedItems.Remove(current);
    }

    private void OnVisibleSelectedItemsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var removed = e.OldItems?.OfType<HistoryRecordVM>().ToArray() ?? [];
        var added = e.NewItems?.OfType<HistoryRecordVM>().ToArray() ?? [];

        ApplyVisibleSelectionRemovals(e.Action, removed);
        ApplyVisibleSelectionAdditions(added);
    }

    private void ApplyVisibleSelectionRemovals(
        NotifyCollectionChangedAction action,
        HistoryRecordVM[] removed)
    {
        if (action == NotifyCollectionChangedAction.Reset
            && _ListBox.SelectedItems is IList<object> selectedItems)
            selectedItems.Clear();
        else
            foreach (var record in removed)
                SetVisibleRecordSelected(record, false);
    }

    private void ApplyVisibleSelectionAdditions(HistoryRecordVM[] added)
    {
        if (added.Length == 0)
            return;

        Dispatcher.UIThread.Post(() =>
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

    IReadOnlyList<HistoryRecordVM> IHistoryWindow.GetVisibleHistoryRecords() => GetVisibleHistoryRecords(_ListBox);

    internal static IReadOnlyList<HistoryRecordVM> GetVisibleHistoryRecords(ListBox list)
    {
        if (list.Scroll is not ScrollViewer scroll)
            return [];
        return list.GetRealizedContainers()
            .Where(row => row.Bounds.Height > 0 && row.TranslatePoint(default, scroll) is { } position &&
                Math.Min(position.Y + row.Bounds.Height, scroll.Viewport.Height) - Math.Max(position.Y, 0) >= row.Bounds.Height * 0.6)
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

    private void HistoryFlyout_Opening(object? sender, EventArgs e) => _viewModel.OnPopupOpened();

    private async void ItemContextFlyout_Opening(object? sender, EventArgs e)
    {
        _viewModel.OnPopupOpened();
        if (sender is not FAMenuFlyout flyout)
        {
            return;
        }

        HistoryRecordVM? record = null;
        if (flyout.Target is Control placement)
        {
            record = placement.DataContext as HistoryRecordVM;
        }

        if (record is null)
        {
            flyout.Items.Clear();
            return;
        }
        var isMultiSelecting = _viewModel.IsMultiSelecting;
        if (!isMultiSelecting)
            _viewModel.SelectSingleRecord(record);
        var actions = isMultiSelecting ? [] : await _viewModel.BuildActionsAsync(record);
        if (isMultiSelecting != _viewModel.IsMultiSelecting || !ReferenceEquals(flyout.Target?.DataContext, record))
            return;

        flyout.Items.Clear();
        AddContextActions(flyout, actions);
        AddHistoryMenuItems(flyout, record, isMultiSelecting);
        AddContextActions(flyout, _viewModel.BuildDiagnosticActions(record));
    }

    private void AddHistoryMenuItems(FAMenuFlyout flyout, HistoryRecordVM record, bool isMultiSelecting)
    {
        if (flyout.Items.Count > 0)
            flyout.Items.Add(new FAMenuFlyoutSeparator());
        if (!isMultiSelecting)
        {
            var editTitle = new FAMenuFlyoutItem { Text = record.TitleActionText };
            editTitle.Click += async (_, _) => await EditTitleAsync(record);
            flyout.Items.Add(editTitle);
            var shortcut = new FAMenuFlyoutItem { Text = Strings.RecordPasteShortcut };
            shortcut.Click += async (_, _) => await EditRecordShortcutAsync(record);
            flyout.Items.Add(shortcut);
        }
        var editTags = new FAMenuFlyoutItem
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
            flyout.Items.Add(new FAMenuFlyoutItem { Text = text, Command = command, CommandParameter = parameter });
    }

    private static void AddContextActions(FAMenuFlyout flyout, List<SyncClipboard.Core.Interfaces.MenuItem> actions)
    {
        if (actions.Count == 0)
            return;
        if (flyout.Items.Count > 0)
            flyout.Items.Add(new FAMenuFlyoutSeparator());
        foreach (var action in actions)
        {
            var item = new FAMenuFlyoutItem { Text = action.Text };
            if (action.Action is not null)
                item.Click += (_, _) => action.Action();
            flyout.Items.Add(item);
        }
    }

    private async void EditTags_Click(object? _, RoutedEventArgs __) =>
        await EditTagsAsync(_viewModel.GetTagEditSelection());

    private void TagContextFlyout_Opening(object? sender, EventArgs e)
    {
        _viewModel.OnPopupOpened();
        if (sender is not FAMenuFlyout flyout)
            return;
        flyout.Items.Clear();
        if (flyout.Target?.DataContext is HistoryTagFilter { Name: { } name })
        {
            var rename = new FAMenuFlyoutItem { Text = Strings.HistoryTagRename };
            rename.Click += async (_, _) => await RenameTagAsync(name);
            flyout.Items.Add(rename);
            var delete = new FAMenuFlyoutItem { Text = Strings.HistoryTagDelete };
            delete.Click += async (_, _) => await DeleteTagAsync(name);
            flyout.Items.Add(delete);
            flyout.Items.Add(new FAMenuFlyoutSeparator());
        }
        var settings = new FAMenuFlyoutItem { Text = Strings.HistoryTagBarEditPins };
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
        var dialog = (HotkeyEditDialog)Resources["RecordShortcutEditor"]!;
        var editor = _viewModel.CreateRecordShortcutEditor(record.Key);
        dialog.DataContext = editor;
        var messages = new AvaloniaDialog(this);
        try
        {
            while (await dialog.ShowAsync(this) == FAContentDialogResult.Primary)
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
            _SearchTextBox.Focus();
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
            var dialog = new HistoryTitleDialog(title, record.Title);
            if (await dialog.ShowAsync(this) == FAContentDialogResult.Primary)
                await _viewModel.SetTitleAsync(record.Key, dialog.Text);
        }
        catch (Exception ex)
        {
            await new AvaloniaDialog(this).ShowMessageAsync(title, ex.Message);
        }
        finally
        {
            _SearchTextBox.Focus();
        }
    }

    private async Task RenameTagAsync(string name)
    {
        using var hold = _viewModel.HoldForModalOperation();
        try
        {
            var model = new HistoryTagRenameViewModel(name, (newName, merge) => _viewModel.RenameTagAsync(name, newName, merge));
            var dialog = new HistoryTagRenameDialog(model);
            await dialog.ShowAsync(this);
        }
        catch (Exception ex)
        {
            await new AvaloniaDialog(this).ShowMessageAsync(Strings.HistoryTagRename, ex.Message);
        }
        finally
        {
            _SearchTextBox.Focus();
        }
    }

    private async Task DeleteTagAsync(string name)
    {
        using var hold = _viewModel.HoldForModalOperation();
        var messages = new AvaloniaDialog(this);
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
            _SearchTextBox.Focus();
        }
    }

    private async void TagBarSettings_Click(object? _, RoutedEventArgs __)
    {
        using var hold = _viewModel.HoldForModalOperation();
        try
        {
            var manager = App.Current.Services.GetRequiredService<HistoryManager>();
            var counts = await manager.GetTagCountsAsync();
            var model = new HistoryTagBarSettingsViewModel(counts, _viewModel.PinnedTags, _viewModel.ShowTagCounts);
            var dialog = new HistoryTagBarSettingsDialog(model, () => _viewModel.SetPinnedTagsAsync(model.PinnedNames));
            await dialog.ShowAsync(this);
        }
        catch (Exception ex)
        {
            await new AvaloniaDialog(this).ShowMessageAsync(Strings.HistoryTagBarSettings, ex.Message);
        }
    }

    private async Task EditTagsAsync(HistoryRecordKey[] keys)
    {
        using var hold = _viewModel.HoldForModalOperation();
        var messages = new AvaloniaDialog(this);
        try
        {
            if (keys.Length == 0)
            {
                await messages.ShowMessageAsync(Strings.HistoryTagsEdit, Strings.HistoryTagsNoSelection);
                return;
            }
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
                await messages.ShowMessageAsync(Strings.HistoryTagsEdit, Strings.HistoryTagsNoSelection);
                return;
            }
            var counts = await manager.GetTagCountsAsync();
            var editor = new HistoryTagEditorViewModel(counts.Keys, assignments, _viewModel.PinnedTags);
            var dialog = new HistoryTagEditorDialog(editor, () => manager.EditTagsAsync(keys, editor.Added, editor.Removed));
            await dialog.ShowAsync(this);
        }
        catch (Exception ex)
        {
            await messages.ShowMessageAsync(Strings.HistoryTagsEdit, ex.Message);
        }
        finally
        {
            _SearchTextBox.Focus();
        }
    }

    private async void PasteButtonClicked(object? sender, RoutedEventArgs e)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is not HistoryRecordVM record)
        {
            return;
        }

        e.Handled = true;
        await _viewModel.HandleCopyButtonAsync(record, true);
    }

    private void FontScaleMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        this.TryGetResource("FontScaleFlyout", null, out var resource);
        if (resource is Flyout flyout)
        {
            if (flyout.Content is StackPanel panel)
            {
                ((TextBlock)panel.Children[0]).Text = Strings.FontScale;
                ((NumericUpDown)panel.Children[1]).Value = _viewModel.FontScalePercent;
            }
            flyout.ShowAt(_MenuButton);
        }
    }

    private void FontScaleNumericUpDown_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (e.NewValue.HasValue)
            _viewModel.FontScalePercent = (int)Math.Clamp((double)e.NewValue.Value, 25, 400);
    }

    private async void CopyButtonClicked(object? sender, RoutedEventArgs e)
    {
        var history = ((Button?)sender)?.DataContext;
        if (history is not HistoryRecordVM record)
        {
            return;
        }

        e.Handled = true;
        await _viewModel.HandleCopyButtonAsync(record, false);
    }

    private void ListBox_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_viewModel.PreviewedHistoryItem is not HistoryRecordVM record)
        {
            return;
        }
        _viewModel.HandleItemDoubleClick(record);
    }

    private void ListBox_ContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not ListBoxItem item)
            return;

        item.RemoveHandler(InputElement.PointerPressedEvent, ListBoxItem_PointerPressed);
        item.AddHandler(
            InputElement.PointerPressedEvent,
            ListBoxItem_PointerPressed,
            RoutingStrategies.Tunnel);
        item.PointerMoved -= ListBoxItem_PointerMoved;
        item.PointerMoved += ListBoxItem_PointerMoved;
        item.PointerReleased -= ListBoxItem_PointerReleased;
        item.PointerReleased += ListBoxItem_PointerReleased;
    }

    private void ListBox_ContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is not ListBoxItem item)
            return;

        item.RemoveHandler(InputElement.PointerPressedEvent, ListBoxItem_PointerPressed);
        item.PointerMoved -= ListBoxItem_PointerMoved;
        item.PointerReleased -= ListBoxItem_PointerReleased;
        if (ReferenceEquals(_dragSource, item))
        {
            _viewModel.CancelMultiSelectLongPress();
            ResetPendingDrag();
        }
    }

    private void ListBoxItem_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: HistoryRecordVM clickedItem } item)
            return;

        var modifiers = e.KeyModifiers;
        var isCtrlPressed = modifiers.HasFlag(KeyModifiers.Control);
        var isShiftPressed = modifiers.HasFlag(KeyModifiers.Shift);

        PointerPointProperties? properties = e.Pointer.Type == PointerType.Mouse
            ? e.GetCurrentPoint(item).Properties
            : null;
        var isPrimaryPressed = e.Pointer.Type != PointerType.Mouse
            || properties?.IsLeftButtonPressed == true;
        var isMiddleButtonPressed = properties?.IsMiddleButtonPressed == true;
        var isRightButtonPressed = properties?.IsRightButtonPressed == true;
        if (!isRightButtonPressed && IsInteractiveItemChild(e.Source, item))
            return;

        e.Handled = _viewModel.HandleItemClick(
            clickedItem,
            isPrimaryPressed && isCtrlPressed,
            isPrimaryPressed && isShiftPressed,
            isPrimaryPressed,
            isMiddleButtonPressed,
            isRightButtonPressed);

        if (e.Handled || !isPrimaryPressed)
            return;

        _viewModel.BeginMultiSelectLongPress(clickedItem);
        if (OperatingSystem.IsLinux())
            return;

        ResetPendingDrag();
        _isPendingDrag = true;
        _dragStartPoint = e.GetPosition(null);
        _pendingDragItem = clickedItem;
        _dragSource = item;
        _dragPointer = e.Pointer;
        _dragStartEventArgs = e;
        // 缩略图需要接收双击，拖拽事件仍会冒泡到列表项。
        e.Pointer.Capture(e.Source is PreviewImage thumbnail ? thumbnail : item);
    }

    private static bool IsInteractiveItemChild(object? source, ListBoxItem container)
    {
        for (var current = source as Visual;
             current is not null && !ReferenceEquals(current, container);
             current = current.GetVisualParent())
        {
            if (current is Button or CheckBox)
                return true;
        }

        return false;
    }

    private async void ListBoxItem_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is ListBoxItem container && e.Pointer.Type == PointerType.Mouse)
        {
            var point = e.GetCurrentPoint(container);
            var position = point.Position;
            if (point.Properties.IsLeftButtonPressed
                && !new Rect(container.Bounds.Size).Contains(position))
            {
                _viewModel.CancelMultiSelectLongPress();
            }
        }

        if (OperatingSystem.IsLinux() || _viewModel.IsMultiSelecting)
        {
            return;
        }

        if (!_isPendingDrag || _pendingDragItem == null || _dragSource == null || _dragStartEventArgs == null)
            return;

        var currentPoint = e.GetPosition(null);
        var delta = currentPoint - _dragStartPoint;

        // 检查是否超过拖拽阈值
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
            return;

        // 开始拖拽，此时阻止默认行为
        _viewModel.CancelMultiSelectLongPress();
        e.Handled = true;
        var item = _pendingDragItem;
        var dragStartEventArgs = _dragStartEventArgs;
        ResetPendingDrag();

        await AvaloniaDragDropHelper.DoDragDropAsync(dragStartEventArgs, data => _viewModel.FillDragPackage(data, item));
    }

    private void ListBoxItem_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _viewModel.CancelMultiSelectLongPress();
        ResetPendingDrag();
        // 不设置 e.Handled = true，让 ListBox 正常处理选择
    }

    private void RecordSelectionCheckBox_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: HistoryRecordVM record })
            _viewModel.HandleSelectionCheckBoxClick(record);
        e.Handled = true;
    }

    private void UpdateSelectAllIcon() => _SelectAllIcon.Text = _viewModel.IsCurrentFilterFullySelected == true
        ? "\uE73A"
        : "\uE739";

    private void UpdateToggleStarIcon() => _ToggleStarIcon.Text = _viewModel.AreSelectedRecordsStarred
        ? "\uE735"
        : "\uE734";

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
            _ListBox.Width = double.NaN;
            UpdateBrowserLayout();
        }
    }

    // 分隔条拖动相关
    private bool _isDraggingSplitter = false;
    private double _splitterStartX = 0;
    private int _splitterStartWidth = 0;

    // 列表项拖拽相关
    private const double DragThreshold = 12; // 列表项拖拽阈值（Avalonia 逻辑像素）
    private bool _isPendingDrag = false;
    private Point _dragStartPoint;
    private HistoryRecordVM? _pendingDragItem;
    private Control? _dragSource;
    private IPointer? _dragPointer;
    private PointerPressedEventArgs? _dragStartEventArgs;

    private void ResetPointerInteractionState()
    {
        _categoryDrag.Cancel();
        _viewModel.CancelMultiSelectLongPress();
        ResetPendingDrag();
        _PreviewPanel.ResetPendingDrag();
    }

    private void ResetPendingDrag()
    {
        _dragPointer?.Capture(null);
        _dragPointer = null;
        _dragStartEventArgs = null;
        _isPendingDrag = false;
        _pendingDragItem = null;
        _dragSource = null;
    }

    private void PreviewSplitter_PointerEntered(object sender, PointerEventArgs e) => _SplitterGrip.Opacity = 0.6;

    private void PreviewSplitter_PointerExited(object sender, PointerEventArgs e)
    {
        if (!_isDraggingSplitter)
            _SplitterGrip.Opacity = 0.22;
    }

    private void PreviewSplitter_PointerPressed(object sender, PointerPressedEventArgs e)
    {
        if (sender is Border border)
        {
            _isDraggingSplitter = true;
            _splitterStartX = e.GetPosition(_MainContentGrid).X;
            _splitterStartWidth = (int)_ListBox.Bounds.Width;
            e.Pointer.Capture(border);
            e.Handled = true;
        }
    }

    private void PreviewSplitter_PointerMoved(object sender, PointerEventArgs e)
    {
        if (!_isDraggingSplitter)
            return;

        var currentX = e.GetPosition(_MainContentGrid).X;
        var delta = currentX - _splitterStartX;
        var newWidth = _splitterStartWidth + (int)delta;

        var maxWidth = (int)_MainContentGrid.Bounds.Width - 300;
        if (maxWidth < 150)
            maxWidth = 150;

        // 限制宽度范围
        newWidth = Math.Clamp(newWidth, 150, maxWidth);

        _viewModel.ListViewWidth = newWidth;
        _ListBox.Width = newWidth;
        e.Handled = true;
    }

    private void PreviewSplitter_PointerReleased(object sender, PointerReleasedEventArgs e)
    {
        if (sender is Border)
        {
            _isDraggingSplitter = false;
            e.Pointer.Capture(null);
            _SplitterGrip.Opacity = 0.22;
        }
    }
}
