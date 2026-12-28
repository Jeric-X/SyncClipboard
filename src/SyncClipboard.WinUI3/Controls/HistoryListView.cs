using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace SyncClipboard.WinUI3.Controls;

public sealed class HistoryListView : ListView
{
    public static readonly DependencyProperty SuppressPointerSelectionProperty = DependencyProperty.Register(
        nameof(SuppressPointerSelection),
        typeof(bool),
        typeof(HistoryListView),
        new PropertyMetadata(false));

    public bool SuppressPointerSelection
    {
        get => (bool)GetValue(SuppressPointerSelectionProperty);
        set => SetValue(SuppressPointerSelectionProperty, value);
    }

    public HistoryListView()
    {
        DefaultStyleKey = typeof(ListView);
        ContainerContentChanging += (_, args) =>
        {
            PreviewImageLoader.SetContainerRecycled(args.ItemContainer, args.InRecycleQueue);
            if (args.InRecycleQueue && args.ItemContainer is HistoryListViewItem item)
                item.ClearHover();
        };
    }

    protected override DependencyObject GetContainerForItemOverride() => new HistoryListViewItem(this);

    protected override bool IsItemItsOwnContainerOverride(object item) => item is ListViewItem;
}

internal sealed class HistoryListViewItem : ListViewItem
{
    private readonly HistoryListView owner;
    private FrameworkElement? actions;
    private bool showWhenSelected;
    private bool pointerOver;

    public HistoryListViewItem(HistoryListView owner)
    {
        this.owner = owner;
        DefaultStyleKey = typeof(ListViewItem);
        RegisterPropertyChangedCallback(IsSelectedProperty, (_, _) => UpdateActions());
        PointerEntered += (_, _) =>
        {
            pointerOver = true;
            UpdateActions();
        };
        PointerExited += (_, _) => ClearHover();
    }

    internal static void AttachActions(FrameworkElement panel, bool showWhenSelected)
    {
        for (var node = VisualTreeHelper.GetParent(panel); node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not HistoryListViewItem item)
                continue;

            item.actions = panel;
            panel.Unloaded += item.ActionsUnloaded;
            item.showWhenSelected = showWhenSelected;
            item.UpdateActions();
            return;
        }
    }

    private void ActionsUnloaded(object sender, RoutedEventArgs _)
    {
        ((FrameworkElement)sender).Unloaded -= ActionsUnloaded;
        if (ReferenceEquals(actions, sender))
            actions = null;
    }

    internal void ClearHover()
    {
        pointerOver = false;
        UpdateActions();
    }

    private void UpdateActions()
    {
        if (actions is not null)
            actions.Visibility = pointerOver || (showWhenSelected && IsSelected) ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        if (owner.SuppressPointerSelection)
        {
            e.Handled = true;
            return;
        }

        base.OnPointerPressed(e);
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        if (owner.SuppressPointerSelection)
        {
            e.Handled = true;
            return;
        }

        base.OnPointerReleased(e);
    }

    protected override void OnTapped(TappedRoutedEventArgs e)
    {
        if (owner.SuppressPointerSelection)
        {
            e.Handled = true;
            return;
        }

        base.OnTapped(e);
    }
}
