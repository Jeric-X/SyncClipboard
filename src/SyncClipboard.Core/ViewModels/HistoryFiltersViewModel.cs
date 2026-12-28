using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public sealed partial class HistoryFiltersViewModel : ObservableObject
{
    private readonly ConfigBase runtimeConfig;
    private readonly HistoryManager historyManager;
    private readonly IThreadDispatcher threadDispatcher;
    private readonly CoalescingTask<bool> tagRefresh;

    public HistoryFiltersViewModel([FromKeyedServices(Env.RuntimeConfigName)] ConfigBase runtimeConfig,
        HistoryManager historyManager, IThreadDispatcher threadDispatcher, ILogger logger)
    {
        this.runtimeConfig = runtimeConfig;
        this.historyManager = historyManager;
        this.threadDispatcher = threadDispatcher;
        tagRefresh = new(
            (_, _) => true,
            (_, token) => RefreshTagOptionsCoreAsync(token),
            ex => logger.WriteAsync("Failed to refresh history tags", ex.Message));
    }

    internal event Action? QueryChanged;

    private HistoryWindowConfig Settings => runtimeConfig.GetConfig<HistoryWindowConfig>();
    internal bool IsStarredScopeActive => IncludesOnlyStarred(Settings);
    private bool IncludesOnlyStarred(HistoryWindowConfig settings) =>
        SelectedFilter == HistoryFilterType.Starred || settings.OnlyShowStarred;

    private HistoryCategoriesViewModel? categories;
    public HistoryCategoriesViewModel Categories => categories ??= new(runtimeConfig, OnCategoryChanged);

    public HistoryFilterType SelectedFilter
    {
        get => Categories.Selected.Kind;
        set => Categories.SelectBuiltIn(value);
    }

    public HistoryCategoryEditorViewModel CreateCategoryEditor(HistoryCategory? rule = null) =>
        Categories.CreateEditor(rule, TagOptions.Select(option => option.Name).OfType<string>(), SelectedTags);

    public void NavigateToNextFilter() => Categories.Navigate(1);
    public void NavigateToPreviousFilter() => Categories.Navigate(-1);

    private void OnCategoryChanged()
    {
        OnPropertyChanged(nameof(SelectedFilter));
        OnPropertyChanged(nameof(HasTagFilters));
        QueryChanged?.Invoke();
    }

    [ObservableProperty]
    private string searchText = string.Empty;

    partial void OnSearchTextChanged(string value) => QueryChanged?.Invoke();

    private string[] _selectedTags = [];

    public string[] SelectedTags
    {
        get => _selectedTags;
        set
        {
            var tags = HistoryTags.NormalizeNames(value);
            if (tags.SequenceEqual(_selectedTags, StringComparer.Ordinal))
                return;
            _selectedTags = tags;
            OnPropertyChanged();
            UpdateTagSelection();
            QueryChanged?.Invoke();
        }
    }

    public bool OnlyShowStarred
    {
        get => Settings.OnlyShowStarred;
        set
        {
            var settings = Settings;
            if (value == settings.OnlyShowStarred)
                return;
            runtimeConfig.SetConfig(settings with { OnlyShowStarred = value });
            OnPropertyChanged();
            QueryChanged?.Invoke();
        }
    }

    public bool SortByLastAccessed
    {
        get => Settings.SortByLastAccessed;
        set
        {
            var settings = Settings;
            if (value == settings.SortByLastAccessed)
                return;
            runtimeConfig.SetConfig(settings with { SortByLastAccessed = value });
            OnPropertyChanged();
            QueryChanged?.Invoke();
        }
    }

    internal (HistoryQueryPara Query, bool SortByLastAccessed) Snapshot()
    {
        var option = Categories.Selected;
        var settings = Settings;
        var query = new HistoryQueryPara
        {
            TypeFilter = option.IncludeLinks ? option.Types | ProfileTypeFilter.Text : option.Types,
            LinksOnlyForText = option.IncludeLinks && !option.Types.HasFlag(ProfileTypeFilter.Text),
            Starred = IncludesOnlyStarred(settings) ? true : null,
            SearchText = string.IsNullOrEmpty(SearchText) ? null : SearchText,
            SearchTitles = true,
            Tags = SelectedTags,
            CategoryTags = option.Custom?.Tags ?? [],
            MatchAllCategoryTags = option.Custom?.MatchAllTags ?? false
        };
        return (query, settings.SortByLastAccessed);
    }
}
