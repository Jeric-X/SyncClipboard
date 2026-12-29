using SyncClipboard.Core.ViewModels.Sub;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SyncClipboard.Core.ViewModels;

/// <summary>Maps the visible part of a cross-page selection onto a native list.</summary>
public abstract class HistoryListInteraction(HistoryViewModel history)
{
    protected HistoryViewModel History { get; } = history;
    protected HistorySelectionViewModel Selection => History.Selection;
    protected abstract IList<object>? SelectedItems { get; }
    protected abstract void SetMultiSelect(bool enabled);
    protected abstract void Post(Action update);
    private bool attached;
    private int updatePending;

    protected void AttachSelection()
    {
        attached = true;
        Selection.PropertyChanged += ModeChanged;
        ((INotifyCollectionChanged)Selection.VisibleSelectedItems).CollectionChanged += VisibleChanged;
        ApplyMode();
    }

    protected void DetachSelection()
    {
        attached = false;
        Selection.PropertyChanged -= ModeChanged;
        ((INotifyCollectionChanged)Selection.VisibleSelectedItems).CollectionChanged -= VisibleChanged;
        CancelPointer();
    }

    private void ModeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(HistorySelectionViewModel.IsMultiSelecting))
            ApplyMode();
    }

    private void ApplyMode()
    {
        SetMultiSelect(Selection.IsMultiSelecting);
        if (Selection.IsMultiSelecting)
            ApplyVisibleSelection();
    }

    private void VisibleChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        // Wait for the list to consume row inserts. A batch of changes needs only its final snapshot.
        if (Interlocked.Exchange(ref updatePending, 1) == 0)
            Post(ApplyVisibleSelection);
    }

    private void ApplyVisibleSelection()
    {
        Interlocked.Exchange(ref updatePending, 0);
        if (!attached || !Selection.IsMultiSelecting || SelectedItems is not { } selected)
            return;

        var visible = Selection.VisibleSelectedItems;
        if (visible.Count == 0)
        {
            selected.Clear();
            return;
        }

        // Rows compare equal by key. A recycled row must be replaced by the exact new instance.
        var missing = new HashSet<object>(visible, ReferenceEqualityComparer.Instance);
        for (var i = selected.Count - 1; i >= 0; i--)
        {
            if (!missing.Remove(selected[i]))
                selected.RemoveAt(i);
        }
        foreach (var row in visible)
        {
            if (missing.Contains(row))
                selected.Add(row);
        }
    }

    protected bool PressRow(HistoryRecordVM row, bool primary, bool right, bool middle, bool ctrl, bool shift)
    {
        CancelPointer();
        if (right)
            return Selection.IsMultiSelecting;
        if (!primary && !middle)
            return false;

        // Entering multi-select uses the previous preview as the initial selection.
        if (primary)
            Selection.HandleRecordClick(row, ctrl, shift);
        Selection.SelectSingleRecord(row);

        if (middle)
        {
            History.HandleItemMiddleClick(row);
            return true;
        }
        if (Selection.IsMultiSelecting)
            return true;

        Selection.BeginMultiSelectLongPress(row);
        return false;
    }

    public virtual void CancelPointer() => Selection.CancelMultiSelectLongPress();
}
