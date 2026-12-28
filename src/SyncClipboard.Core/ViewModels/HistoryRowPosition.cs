namespace SyncClipboard.Core.ViewModels;

/// <summary>Row coordinates relative to the list viewport, in layout units on both desktop clients.</summary>
public readonly record struct HistoryRowPosition(double Top, double Height, double ViewportHeight)
{
    private double VisibleHeight => Math.Min(Top + Height, ViewportHeight) - Math.Max(Top, 0);
    public bool IsVisible => VisibleHeight > 0;
    public bool CanShowQuickAction => Height > 0 && VisibleHeight >= Height * 0.6;

    // Preserve the offset when content expands. Zooming in may move that offset outside the new viewport.
    public double RestoreTop(double rowHeight, double viewportHeight) =>
        viewportHeight < ViewportHeight ? Math.Clamp(Top, 0, Math.Max(0, viewportHeight - rowHeight)) : Top;
}
