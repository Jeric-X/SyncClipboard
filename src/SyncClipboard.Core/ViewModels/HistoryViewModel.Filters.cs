using ObservableCollections;
using CommunityToolkit.Mvvm.ComponentModel;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public partial class HistoryViewModel
{
    private void ApplyFilter()
    {
        viewController.AttachFilter(IsMatchUiFilter);
        window?.ScrollToTop();
    }

    private bool IsMatchUiFilter(HistoryRecordVM record)
    {
        if (SelectedFilter == HistoryFilterType.Transferring)
        {
            return record.IsDownloading || record.IsUploading;
        }

        return true;
    }

    private bool IsStarredScopeActive => OnlyShowStarred || SelectedFilter == HistoryFilterType.Starred;

    private HistoryCategoriesViewModel? categories;
    public HistoryCategoriesViewModel Categories => categories ??= new(runtimeConfig, OnCategoryChanged);

    public HistoryFilterType SelectedFilter
    {
        get => categories?.Selected.Kind ?? HistoryFilterType.All;
        set => Categories.SelectBuiltIn(value);
    }

    public HistoryCategoryEditorViewModel CreateCategoryEditor(HistoryCategory? rule = null) =>
        Categories.CreateEditor(rule, TagOptions.Select(option => option.Name).OfType<string>(), SelectedTags);

    public void NavigateToNextFilter() => Categories.Navigate(1);
    public void NavigateToPreviousFilter() => Categories.Navigate(-1);

    private void OnCategoryChanged()
    {
        OnPropertyChanged(nameof(SelectedFilter));
        OnPropertyChanged(nameof(ShowImageGallery));
        OnPropertyChanged(nameof(IsTagBarVisible));
        OnPropertyChanged(nameof(HasTagFilters));
        _ = Reload();
        RequestSelectionSummaryRefresh(SelectionSummaryPart.Counts);
    }

    [ObservableProperty]
    private string searchText = string.Empty;
    partial void OnSearchTextChanged(string value)
    {
        _ = Reload();
        RequestSelectionSummaryRefresh(SelectionSummaryPart.Counts);
    }

    private string[] _selectedTags = [];

    public string[] SelectedTags
    {
        get => _selectedTags;
        set
        {
            var tags = HistoryTags.NormalizeNames(value);
            if (tags.SequenceEqual(SelectedTags, StringComparer.Ordinal))
                return;
            _selectedTags = tags;
            OnPropertyChanged(nameof(SelectedTags));
            UpdateTagSelection();
            _ = Reload();
            RequestSelectionSummaryRefresh(SelectionSummaryPart.Counts);
        }
    }

    public bool OnlyShowStarred
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().OnlyShowStarred;
        set
        {
            if (value == OnlyShowStarred)
                return;

            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { OnlyShowStarred = value });
            OnPropertyChanged(nameof(OnlyShowStarred));
            _ = Reload();
            RequestSelectionSummaryRefresh(SelectionSummaryPart.Counts);
        }
    }

    public bool SortByLastAccessed
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().SortByLastAccessed;
        set
        {
            if (value == SortByLastAccessed)
                return;

            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { SortByLastAccessed = value });
            OnPropertyChanged(nameof(SortByLastAccessed));
            _ = Reload();
        }
    }

    private HistoryQueryPara BuildQueryParameters()
    {
        var option = Categories.Selected;
        return new HistoryQueryPara
        {
            TypeFilter = option.IncludeLinks ? option.Types | ProfileTypeFilter.Text : option.Types,
            LinksOnlyForText = option.IncludeLinks && !option.Types.HasFlag(ProfileTypeFilter.Text),
            Starred = IsStarredScopeActive ? true : null,
            SearchText = string.IsNullOrEmpty(SearchText) ? null : SearchText,
            SearchTitles = true,
            Tags = SelectedTags,
            CategoryTags = option.Custom?.Tags ?? [],
            MatchAllCategoryTags = option.Custom?.MatchAllTags ?? false
        };
    }

    private bool IsMatchDbFilter(HistoryRecordVM vm, bool ignoreStarredFilter = false)
    {
        var query = BuildQueryParameters();
        return query.Matches(vm.Type, vm.Stared, vm.Text, vm.Title, vm.Tags ?? [], ignoreStarredFilter)
            && Pages.Contains(vm, SortByLastAccessed);
    }
}
