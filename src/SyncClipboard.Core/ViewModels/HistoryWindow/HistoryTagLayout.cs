namespace SyncClipboard.Core.ViewModels;

/// <summary>Wrap-panel geometry in content coordinates, reused across layouts of one history window.</summary>
public sealed class HistoryTagLayout
{
    private const double Tolerance = 0.5;
    private readonly record struct Cell(HistoryTagFilter Tag, double Center, double Y, double Bottom, int Row);

    private readonly List<Cell> cells = [];
    private readonly List<double> rows = [];
    private (Cell Cell, double Width, double Height)? selection;
    private double wheelDelta;
    private double lastSnappedOffset;
    private double offset, viewportWidth, viewportHeight, maximum;
    private int lastRow;

    public void Begin(double offset, double width, double height, double maximum)
    {
        cells.Clear();
        rows.Clear();
        this.offset = offset;
        viewportWidth = width;
        viewportHeight = height;
        this.maximum = maximum;
        lastRow = -1;
    }

    public void Add(HistoryTagFilter tag, double x, double y, double width, double bottom)
    {
        if (rows.Count == 0 || y > rows[^1] + Tolerance)
        {
            rows.Add(y);
            if (y <= maximum + Tolerance)
                lastRow = rows.Count - 1;
        }
        cells.Add(new(tag, x + (width / 2), y, bottom, rows.Count - 1));
    }

    public (bool CanExpand, double MaxHeight) Measure(bool expanded)
    {
        var limit = expanded ? 3 : 1;
        if (rows.Count <= limit)
            return (rows.Count > 1, double.PositiveInfinity);

        var height = 0d;
        foreach (var cell in cells)
        {
            if (cell.Y >= rows[limit])
                break;
            height = Math.Max(height, cell.Bottom);
        }
        return (true, height);
    }

    public double? KeepSelectionVisible()
    {
        var selected = cells.Find(static cell => cell.Tag.IsSelected);
        if (selected.Tag is null)
        {
            selection = null;
            return null;
        }

        // Manual scrolling alone must not bring the selection back.
        var current = (selected, viewportWidth, viewportHeight);
        if (selection == current)
            return null;
        selection = current;
        return BringIntoView(selected);
    }

    internal (HistoryTagFilter Tag, double? Offset)? Navigate(bool forward, bool vertical)
    {
        if (cells.Count == 0)
            return null;

        // Multi-tag filters use the first selected tag in display order as the anchor.
        var current = cells.FindIndex(static cell => cell.Tag.IsSelected);
        var target = vertical ? AdjacentRow(current, forward) : AdjacentCell(current, forward);
        return target is { } cell ? (cell.Tag, BringIntoView(cell)) : null;
    }

    private Cell AdjacentCell(int current, bool forward)
    {
        if (current < 0)
            return forward ? cells[0] : cells[^1];
        return cells[(current + (forward ? 1 : cells.Count - 1)) % cells.Count];
    }

    private Cell? AdjacentRow(int current, bool down)
    {
        if (current < 0)
            return null;
        var origin = cells[current];
        var row = origin.Row + (down ? 1 : -1);
        if (row < 0 || row >= rows.Count)
            return null;
        return cells.Where(cell => cell.Row == row).MinBy(cell => Math.Abs(cell.Center - origin.Center));
    }

    private double? BringIntoView(Cell cell)
    {
        var desired = cell.Y < offset ? cell.Y : Math.Max(offset, cell.Bottom - viewportHeight);
        return lastRow < 0 ? null : ChangeTo(rows[RowAt(desired)]);
    }

    public double? ScrollByWheel(double delta)
    {
        if (Math.Sign(delta) != Math.Sign(wheelDelta))
            wheelDelta = 0;
        wheelDelta += delta;
        var steps = (int)wheelDelta;
        wheelDelta -= steps;
        return steps == 0 || lastRow < 0 ? null : ChangeTo(rows[Math.Clamp(RowAt(offset) - steps, 0, lastRow)]);
    }

    public double? SnapToRow()
    {
        // A native scrollbar step can be shorter than half a row. Preserve its direction.
        var distance = offset - lastSnappedOffset;
        var direction = Math.Abs(distance) <= Tolerance ? 0 : Math.Sign(distance);
        lastSnappedOffset = lastRow < 0 ? offset : rows[RowAt(offset, direction)];
        return ChangeTo(lastSnappedOffset);
    }

    private int RowAt(double position, int direction = 0)
    {
        var index = rows.BinarySearch(0, lastRow + 1, position, null);
        if (index >= 0)
            return index;
        var lower = Math.Max(0, ~index - 1);
        var upper = Math.Min(lastRow, ~index);
        return direction switch
        {
            > 0 => position - rows[lower] <= Tolerance ? lower : upper,
            < 0 => rows[upper] - position <= Tolerance ? upper : lower,
            _ => position - rows[lower] <= rows[upper] - position ? lower : upper
        };
    }

    private double? ChangeTo(double target) => Math.Abs(offset - target) > Tolerance ? target : null;
}
