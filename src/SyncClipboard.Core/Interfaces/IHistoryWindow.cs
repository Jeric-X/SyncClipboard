using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.Interfaces;

public interface IHistoryWindow : IWindow
{
    bool IsEditingSearch { get; }
    int GalleryColumnCount { get; }
    void FocusSearch();
    void ShowTagPicker();
    void ShowTitleEditor();
    void NavigateTagFilter(bool forward);
    void NavigateTagFilterVertically(bool down);
    void ToggleTagBarExpanded();
    IReadOnlyList<HistoryRecordVM> GetVisibleHistoryRecords();
    void ScrollToTop();
    void ScrollToSelectedItem();
    bool GetScrollViewMetrics(out double offsetY, out double viewportHeight, out double extentHeight);
    // Layouts with a known item size can request complete rows. Other layouts use scroll-based paging.
    int? GetPrefetchItemCount(double offsetY, double viewportHeight) => null;
}
