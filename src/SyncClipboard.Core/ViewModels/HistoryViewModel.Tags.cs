using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities.Runner;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public sealed partial class HistoryTagFilter : ObservableObject
{
    public HistoryTagFilter(string? name, int count, bool showCount, Action<HistoryTagFilter> select)
    {
        Name = name;
        this.count = count;
        this.showCount = showCount;
        SelectCommand = new RelayCommand(() => select(this));
    }

    public string? Name { get; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text))]
    private int count;
    public string Text => Name is null ? Strings.HistoryFilterAll : ShowCount ? $"{Name} ({Count})" : Name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text))]
    private bool showCount;
    public IRelayCommand SelectCommand { get; }

    [ObservableProperty]
    private bool isSelected;
}

public partial class HistoryViewModel
{
    private CoalescingTask<bool> _tagRefresh = null!;

    public async Task<HistoryTagPickerViewModel?> CreateTagPickerAsync(HistoryRecordKey key)
    {
        var snapshot = await Task.Run(() => historyManager.GetSyncSnapshotAsync(key));
        if (snapshot is null || snapshot.IsDeleted)
            return null;
        var counts = await Task.Run(() => historyManager.GetTagCountsAsync());
        return new HistoryTagPickerViewModel(counts.Keys, snapshot.Tags ?? [], (name, add) => Task.Run(async () =>
        {
            await historyManager.EditTagsAsync([key], add ? [name] : [], add ? [] : [name]);
            if (await historyManager.GetSyncSnapshotAsync(key) is not { IsDeleted: false })
                throw new InvalidOperationException(Strings.HistoryTagsNoSelection);
        }), PinnedTags);
    }

    public ObservableCollection<HistoryTagFilter> TagOptions { get; } = [];

    public async Task RemoveRecordTagAsync(HistoryPreviewTag tag)
    {
        try
        {
            await historyManager.EditTagsAsync([tag.Record], [], [tag.Name]);
        }
        catch (Exception ex)
        {
            ShowWindowToastInfo(string.Format(Strings.OperationFailedRetryMessage, ex.Message));
        }
    }

    public bool ShowTagBar
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().ShowTagBar;
        set
        {
            if (value == ShowTagBar)
                return;
            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { ShowTagBar = value });
            if (!value)
                SelectedTags = [];
            OnPropertyChanged(nameof(ShowTagBar));
            OnPropertyChanged(nameof(HasTagFilters));
        }
    }

    public bool ShowTagCounts
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().ShowTagCounts;
        set
        {
            if (value == ShowTagCounts)
                return;
            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { ShowTagCounts = value });
            foreach (var option in TagOptions)
                option.ShowCount = value;
            OnPropertyChanged(nameof(ShowTagCounts));
        }
    }

    public bool MultiTagFilter
    {
        get => runtimeConfig.GetConfig<HistoryWindowConfig>().MultiTagFilter;
        set
        {
            if (value == MultiTagFilter)
                return;
            runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { MultiTagFilter = value });
            if (!value && SelectedTags.Length > 1)
            {
                var first = TagOptions.FirstOrDefault(option => option.Name is { } name
                    && SelectedTags.Contains(name, StringComparer.Ordinal))?.Name ?? SelectedTags[0];
                SelectedTags = [first];
            }
            OnPropertyChanged(nameof(MultiTagFilter));
        }
    }

    public bool HasTagFilters => TagOptions.Count > 1 && SelectedFilter != HistoryFilterType.Transferring && ShowTagBar;

    public void ToggleTagFilter(HistoryTagFilter option)
    {
        var selected = SelectedTags;
        if (option.Name is null)
            SelectedTags = [];
        else if (!MultiTagFilter)
            SelectedTags = selected.Contains(option.Name, StringComparer.Ordinal) ? [] : [option.Name];
        else
            SelectedTags = selected.Contains(option.Name, StringComparer.Ordinal)
                ? selected.Where(tag => tag != option.Name).ToArray() : [.. selected, option.Name];
        // Clicking All can leave the query unchanged; restore its checked state as well.
        UpdateTagSelection();
    }

    private bool HandleTagShortcut(HistoryShortcutAction action)
    {
        if (!HasTagFilters || HasModalOperation)
            return false;

        switch (action)
        {
            case HistoryShortcutAction.PreviousTag:
            case HistoryShortcutAction.NextTag:
                window?.NavigateTagFilter(action == HistoryShortcutAction.NextTag);
                break;
            case HistoryShortcutAction.TagAbove:
            case HistoryShortcutAction.TagBelow:
                window?.NavigateTagFilterVertically(action == HistoryShortcutAction.TagBelow);
                break;
            case HistoryShortcutAction.ToggleTagsExpanded:
                window?.ToggleTagBarExpanded();
                break;
            default:
                return false;
        }
        return true;
    }

    public double? NavigateTag(HistoryTagLayout layout, bool forward, bool vertical)
    {
        if (!HasTagFilters || HasModalOperation || layout.Navigate(forward, vertical) is not { } target)
            return null;
        SelectedTags = target.Tag.Name is { } name ? [name] : [];
        return target.Offset;
    }

    private void UpdateTagSelection()
    {
        var selected = SelectedTags;
        foreach (var option in TagOptions)
            option.IsSelected = option.Name is null ? selected.Length == 0 : selected.Contains(option.Name, StringComparer.Ordinal);
    }

    public string[] PinnedTags => runtimeConfig.GetConfig<HistoryWindowConfig>().PinnedTags;

    public async Task DeleteTagAsync(string name)
    {
        name = HistoryTags.NormalizeName(name);
        await historyManager.DeleteTagAsync(name);
        SelectedTags = SelectedTags.Where(tag => tag != name).ToArray();
        await SetPinnedTagsAsync(PinnedTags.Where(tag => tag != name));
        await RefreshTagOptionsAsync();
    }

    public async Task<bool> RenameTagAsync(string name, string newName, bool allowMerge)
    {
        name = HistoryTags.NormalizeName(name);
        newName = HistoryTags.NormalizeName(newName);
        if (name == newName)
            return true;
        if (!allowMerge && PinnedTags.Contains(newName, StringComparer.Ordinal))
            return false;
        if (!await historyManager.RenameTagAsync(name, newName, allowMerge))
            return false;
        Categories.RenameTag(name, newName);
        SelectedTags = SelectedTags.Select(tag => tag == name ? newName : tag).Distinct(StringComparer.Ordinal).ToArray();
        // An existing destination pin keeps its position; otherwise the new name inherits the old position.
        var pinned = PinnedTags.Contains(newName, StringComparer.Ordinal)
            ? PinnedTags.Where(tag => tag != name)
            : PinnedTags.Select(tag => tag == name ? newName : tag);
        await SetPinnedTagsAsync(pinned);
        await RefreshTagOptionsAsync();
        return true;
    }

    public async Task SetPinnedTagsAsync(IEnumerable<string> names)
    {
        var pinned = names.Select(HistoryTags.NormalizeName).Distinct(StringComparer.Ordinal).ToArray();
        runtimeConfig.SetConfig(runtimeConfig.GetConfig<HistoryWindowConfig>() with { PinnedTags = pinned });
        if (!PinnedTags.SequenceEqual(pinned, StringComparer.Ordinal))
            throw new IOException(string.Format(Strings.SaveConfigFailed, runtimeConfig.Path));
        // Saving local pins must not wait for database refreshes driven by history synchronization.
        await _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            OnPropertyChanged(nameof(PinnedTags));
            var counts = TagOptions.Where(tag => tag.Name is not null && tag.Count > 0)
                .ToDictionary(tag => tag.Name!, tag => tag.Count, StringComparer.Ordinal);
            UpdateTagOptions(counts);
        });
    }

    private void InitializeTagRefresh()
    {
        _tagRefresh = new(
            (_, _) => true,
            (_, token) => RefreshTagOptionsCoreAsync(token),
            ex => logger.WriteAsync("Failed to refresh history tags", ex.Message));
    }

    public Task RefreshTagOptionsAsync() => _tagRefresh.RunAsync(true);

    private async Task RefreshTagOptionsCoreAsync(CancellationToken token)
    {
        // Merge bursts of history changes without canceling an in-flight database query.
        await Task.Delay(60, token);
        var counts = await Task.Run(() => historyManager.GetTagCountsAsync(token), token);
        await _threadDispatcher.RunOnMainThreadAsync(() => UpdateTagOptions(counts));
    }

    private void UpdateTagOptions(IReadOnlyDictionary<string, int> counts)
    {
        var selected = SelectedTags;
        var settings = runtimeConfig.GetConfig<HistoryWindowConfig>();
        var ordered = HistoryTagOrdering.Order(counts.Keys.Concat(selected), settings.PinnedTags);
        var names = ordered.ToHashSet(StringComparer.Ordinal);
        for (var i = TagOptions.Count - 1; i >= 0; i--)
        {
            if (TagOptions[i].Name is { } name && !names.Contains(name))
                TagOptions.RemoveAt(i);
        }

        var index = 0;
        foreach (var name in ordered.Cast<string?>().Prepend(null))
        {
            var count = name is null ? 0 : counts.GetValueOrDefault(name);
            var option = GetOrMoveTagOption(name, index, count, settings.ShowTagCounts);
            option.Count = count;
            option.ShowCount = settings.ShowTagCounts;
            option.IsSelected = name is null ? selected.Length == 0 : selected.Contains(name, StringComparer.Ordinal);
            index++;
        }
        OnPropertyChanged(nameof(HasTagFilters));
    }

    private HistoryTagFilter GetOrMoveTagOption(string? name, int index, int count, bool showCount)
    {
        if (index < TagOptions.Count && string.Equals(TagOptions[index].Name, name, StringComparison.Ordinal))
            return TagOptions[index];

        var option = TagOptions.FirstOrDefault(tag => string.Equals(tag.Name, name, StringComparison.Ordinal));
        if (option is null)
        {
            option = new HistoryTagFilter(name, count, showCount, ToggleTagFilter);
            TagOptions.Insert(index, option);
        }
        else
        {
            TagOptions.Move(TagOptions.IndexOf(option), index);
        }
        return option;
    }
}
