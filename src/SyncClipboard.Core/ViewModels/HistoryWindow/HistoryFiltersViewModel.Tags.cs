using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models;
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

public sealed partial class HistoryFiltersViewModel
{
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

    public Task RemoveRecordTagAsync(HistoryPreviewTag tag) =>
        historyManager.EditTagsAsync([tag.Record], [], [tag.Name]);

    public bool ShowTagBar
    {
        get => Settings.ShowTagBar;
        set
        {
            var settings = Settings;
            if (value == settings.ShowTagBar)
                return;
            runtimeConfig.SetConfig(settings with { ShowTagBar = value });
            if (!value)
                SelectedTags = [];
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasTagFilters));
        }
    }

    public bool ShowTagCounts
    {
        get => Settings.ShowTagCounts;
        set
        {
            var settings = Settings;
            if (value == settings.ShowTagCounts)
                return;
            runtimeConfig.SetConfig(settings with { ShowTagCounts = value });
            foreach (var option in TagOptions)
                option.ShowCount = value;
            OnPropertyChanged();
        }
    }

    public bool MultiTagFilter
    {
        get => Settings.MultiTagFilter;
        set
        {
            var settings = Settings;
            if (value == settings.MultiTagFilter)
                return;
            runtimeConfig.SetConfig(settings with { MultiTagFilter = value });
            if (!value && SelectedTags.Length > 1)
            {
                var first = TagOptions.FirstOrDefault(option => option.Name is { } name
                    && SelectedTags.Contains(name, StringComparer.Ordinal))?.Name ?? SelectedTags[0];
                SelectedTags = [first];
            }
            OnPropertyChanged();
        }
    }

    public bool HasTagFilters => TagOptions.Count > 1 && SelectedFilter != HistoryFilterType.Transferring && ShowTagBar;

    public void ToggleTagFilter(HistoryTagFilter option)
    {
        if (option.Name is not { } name)
        {
            SelectedTags = [];
            // The two-way binding can uncheck All even if the query did not change.
            option.IsSelected = true;
            return;
        }

        if (IsTagSelected(name))
            SelectedTags = MultiTagFilter ? SelectedTags.Where(tag => tag != name).ToArray() : [];
        else
            SelectedTags = MultiTagFilter ? [.. SelectedTags, name] : [name];
    }

    public double? NavigateTag(HistoryTagLayout layout, bool forward, bool vertical)
    {
        if (!HasTagFilters || layout.Navigate(forward, vertical) is not { } target)
            return null;
        SelectedTags = target.Tag.Name is { } name ? [name] : [];
        return target.Offset;
    }

    private bool IsTagSelected(string? name) =>
        name is null ? SelectedTags.Length == 0 : SelectedTags.Contains(name, StringComparer.Ordinal);

    private void UpdateTagSelection()
    {
        foreach (var option in TagOptions)
            option.IsSelected = IsTagSelected(option.Name);
    }

    public string[] PinnedTags => Settings.PinnedTags;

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
        SelectedTags = SelectedTags.Select(tag => tag == name ? newName : tag).ToArray();
        // An existing destination pin keeps its position; otherwise the new name inherits the old position.
        var pins = PinnedTags;
        var pinned = pins.Contains(newName, StringComparer.Ordinal)
            ? pins.Where(tag => tag != name)
            : pins.Select(tag => tag == name ? newName : tag);
        await SetPinnedTagsAsync(pinned);
        await RefreshTagOptionsAsync();
        return true;
    }

    public async Task SetPinnedTagsAsync(IEnumerable<string> names)
    {
        var pinned = names.Select(HistoryTags.NormalizeName).Distinct(StringComparer.Ordinal).ToArray();
        runtimeConfig.SetConfig(Settings with { PinnedTags = pinned });
        if (!PinnedTags.SequenceEqual(pinned, StringComparer.Ordinal))
            throw new IOException(string.Format(Strings.SaveConfigFailed, runtimeConfig.Path));
        // Saving local pins must not wait for database refreshes driven by history synchronization.
        await threadDispatcher.RunOnMainThreadAsync(() =>
        {
            OnPropertyChanged(nameof(PinnedTags));
            var counts = TagOptions.Where(tag => tag.Name is not null && tag.Count > 0)
                .ToDictionary(tag => tag.Name!, tag => tag.Count, StringComparer.Ordinal);
            UpdateTagOptions(counts);
        });
    }

    public Task RefreshTagOptionsAsync() => tagRefresh.RunAsync(true);

    private async Task RefreshTagOptionsCoreAsync(CancellationToken token)
    {
        // Merge bursts of history changes without canceling an in-flight database query.
        await Task.Delay(60, token);
        var counts = await Task.Run(() => historyManager.GetTagCountsAsync(token), token);
        await threadDispatcher.RunOnMainThreadAsync(() => UpdateTagOptions(counts));
    }

    private void UpdateTagOptions(IReadOnlyDictionary<string, int> counts)
    {
        var settings = Settings;
        var ordered = HistoryTagOrdering.Order(counts.Keys.Concat(SelectedTags), settings.PinnedTags);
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
            option.IsSelected = IsTagSelected(name);
            index++;
        }
        OnPropertyChanged(nameof(HasTagFilters));
    }

    private HistoryTagFilter GetOrMoveTagOption(string? name, int index, int count, bool showCount)
    {
        // Earlier slots are already in order. Appending new tags needs no search.
        for (var i = index; i < TagOptions.Count; i++)
        {
            if (TagOptions[i].Name != name)
                continue;
            if (i != index)
                TagOptions.Move(i, index);
            return TagOptions[index];
        }
        var option = new HistoryTagFilter(name, count, showCount, ToggleTagFilter);
        TagOptions.Insert(index, option);
        return option;
    }
}
