using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;

namespace SyncClipboard.Desktop.Controls;

/// <summary>Fixed-height image tiles, with one ListBox container per realized history record.</summary>
public sealed class HistoryGalleryPanel : VirtualizingPanel
{
    private const double ThumbnailHeight = 122;
    public const double CaptionHeight = 46;
    public const double TileHeight = ThumbnailHeight + CaptionHeight;
    // Each side has the tile margin (3) and ListBoxItem margin (4).
    private const double VerticalMargins = 2 * (3 + 4);
    private const double RowHeight = TileHeight + VerticalMargins;
    private const double MinimumColumnWidth = 164;

    // The widest single column is just below the point where a second column fits.
    public static Size ThumbnailBounds { get; } = new(2 * MinimumColumnWidth, ThumbnailHeight);

    private readonly record struct Tile(Control Container, object? RecycleKey, int Index);
    private readonly Dictionary<object, Tile> _tiles = new(ReferenceEqualityComparer.Instance);
    private (int First, int End)? _realizedRange;
    private Rect _viewport;
    private int _columns = 1;
    internal int ColumnCount => _columns;

    public HistoryGalleryPanel()
    {
        EffectiveViewportChanged += (_, e) =>
        {
            var previous = Rows(_viewport);
            _viewport = e.EffectiveViewport;
            if (Rows(_viewport) != previous)
                InvalidateMeasure();
        };
    }

    // Every realized tile loads its thumbnail. Include a full viewport on either side, rounded out to whole rows.
    private static (int First, int End) Rows(Rect viewport) =>
        (Math.Max(0, (int)Math.Floor((viewport.Top - viewport.Height) / RowHeight)), EndRow(viewport.Top, viewport.Height));

    private static int EndRow(double offset, double height)
    {
        var prefetchHeight = 2 * height;
        return Math.Max(1, (int)Math.Ceiling((offset + prefetchHeight) / RowHeight));
    }

    internal int GetPrefetchItemCount(double offset, double height) => EndRow(offset, height) * _columns;

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(items, e);
        _realizedRange = null;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : MinimumColumnWidth;
        _columns = Math.Max(1, (int)(width / MinimumColumnWidth));
        var (first, end) = Rows(_viewport);
        var range = (First: first * _columns, End: Math.Min(Items.Count, end * _columns));
        if (_realizedRange != range)
        {
            _realizedRange = range;
            Realize(range.First, range.End);
        }

        var cell = new Size(width / _columns, RowHeight);
        foreach (var tile in _tiles.Values)
            tile.Container.Measure(cell);

        // The scroll viewer and incremental loader need the extent of all loaded records.
        return new Size(width, Math.Ceiling((double)Items.Count / _columns) * RowHeight);
    }

    private Stack<Tile> RetainVisibleTiles(Dictionary<object, int> pending)
    {
        var spare = new Stack<Tile>();
        var generator = ItemContainerGenerator!;
        foreach (var (record, tile) in _tiles.ToArray())
        {
            if (!pending.Remove(record, out var index))
            {
                generator.ClearItemContainer(tile.Container);
                _tiles.Remove(record);
                spare.Push(tile);
                continue;
            }

            // A new clipboard entry can shift the entire viewport without changing any of its images.
            if (tile.Index != index)
            {
                _tiles[record] = tile with { Index = index };
                generator.ItemContainerIndexChanged(tile.Container, tile.Index, index);
            }
        }
        return spare;
    }

    private void Realize(int first, int end)
    {
        // A reload can produce different instances with equal record keys.
        var pending = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        for (var index = first; index < end; index++)
            pending.Add(Items[index]!, index);

        var generator = ItemContainerGenerator!;
        var spare = RetainVisibleTiles(pending);
        // On a large scroll jump, start loading visible rows before the surrounding rows.
        var centerRow = (_viewport.Center.Y / RowHeight) - 0.5;
        foreach (var (item, index) in pending.OrderBy(pair => Math.Abs(RowIndex(pair.Value) - centerRow)))
        {
            generator.NeedsContainer(item, index, out var key);
            var reuse = key is not null && spare.TryPeek(out var next) && Equals(next.RecycleKey, key);
            var container = reuse ? spare.Pop().Container : generator.CreateContainer(item, index, key);
            generator.PrepareItemContainer(container, item, index);
            if (!reuse)
                AddInternalChild(container);
            _tiles.Add(item, new Tile(container, key, index));
            generator.ItemContainerPrepared(container, item, index);
        }

        // Reuse containers in this layout pass only. Detached tiles release their preview leases.
        foreach (var tile in spare)
            RemoveInternalChild(tile.Container);
    }

    private int RowIndex(int index) => index / _columns;

    private Rect Cell(int index, double width)
    {
        var columnWidth = width / _columns;
        var column = index % _columns;
        return new Rect(column * columnWidth, RowIndex(index) * RowHeight, columnWidth, RowHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var tile in _tiles.Values)
            tile.Container.Arrange(Cell(tile.Index, finalSize.Width));
        return finalSize;
    }

    protected override Control? ContainerFromIndex(int index) =>
        index >= 0 && index < Items.Count && _tiles.TryGetValue(Items[index]!, out var tile) ? tile.Container : null;

    protected override int IndexFromContainer(Control container) =>
        container.DataContext is { } item && _tiles.TryGetValue(item, out var tile) && tile.Container == container
            ? tile.Index : -1;

    protected override IEnumerable<Control> GetRealizedContainers() => _tiles.Values.Select(tile => tile.Container);

    protected override Control? ScrollIntoView(int index)
    {
        if (index < 0 || index >= Items.Count)
            return null;

        this.BringIntoView(Cell(index, Bounds.Width));
        if (ContainerFromIndex(index) is null)
            UpdateLayout();
        return ContainerFromIndex(index);
    }

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var index = from is Control container ? IndexFromContainer(container) : -1;
        if (index < 0)
        {
            var backwards = direction is NavigationDirection.Last or NavigationDirection.Previous
                or NavigationDirection.Left or NavigationDirection.Up or NavigationDirection.PageUp;
            return ScrollIntoView(backwards ? Items.Count - 1 : 0);
        }

        var page = Math.Max(1, (int)(_viewport.Height / RowHeight)) * _columns;
        var target = direction switch
        {
            NavigationDirection.First => 0,
            NavigationDirection.Last => Items.Count - 1,
            NavigationDirection.PageUp => Math.Max(0, index - page),
            NavigationDirection.PageDown => Math.Min(Items.Count - 1, index + page),
            NavigationDirection.Up => index - _columns,
            NavigationDirection.Down => index + _columns,
            NavigationDirection.Left or NavigationDirection.Previous => index - 1,
            NavigationDirection.Right or NavigationDirection.Next => index + 1,
            _ => -1
        };
        if (wrap && (target < 0 || target >= Items.Count))
            target = target < 0 ? Items.Count - 1 : 0;
        return ScrollIntoView(target);
    }
}
