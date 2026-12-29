using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels.EmbeddedIcons;
using SyncClipboard.Core.ViewModels.Sub;
using System.Collections.ObjectModel;
using System.Globalization;

namespace SyncClipboard.Core.ViewModels;

public sealed record HistoryCategoryOption(HistoryFilterType Kind, string Name, string Glyph,
    ProfileTypeFilter Types = ProfileTypeFilter.All, HistoryCategory? Custom = null)
{
    internal string OrderKey => Custom?.Id.ToString() ?? Kind.ToString();
    public bool IncludeLinks => Kind == HistoryFilterType.Link || Custom?.IncludeLinks == true;
    public bool IsCustom => Custom is not null;
    public string? IconPath => Kind switch
    {
        HistoryFilterType.Text => HugeiconsEmbeddedIconProvider.GetPathData(EmbeddedIconCategory.Text),
        HistoryFilterType.Image => HugeiconsEmbeddedIconProvider.GetPathData(EmbeddedIconCategory.Image),
        HistoryFilterType.Transferring => "M7,21 V3 M2,8 L7,3 L12,8 M17,3 V21 M12,16 L17,21 L22,16",
        _ => null
    };
    public bool HasGlyph => Glyph.Length > 0;
    public string Initials
    {
        get
        {
            if (Name.Length >= 2 && char.IsAsciiLetterOrDigit(Name[0]) && char.IsAsciiLetterOrDigit(Name[1])
                && StringInfo.GetNextTextElementLength(Name.AsSpan(1)) == 1)
                return Name[..2].ToUpperInvariant();

            return StringInfo.GetNextTextElement(Name).ToUpper(CultureInfo.CurrentUICulture);
        }
    }
}

public sealed partial class HistoryCategoriesViewModel : ObservableObject
{
    private readonly ConfigBase config;
    private readonly Action changed;
    private readonly List<HistoryCategoryOption> builtIns =
    [
        new(HistoryFilterType.All, Strings.HistoryFilterAll, "\uE8FD"),
        new(HistoryFilterType.Text, Strings.HistoryFilterText, "", ProfileTypeFilter.Text),
        new(HistoryFilterType.Link, Strings.HistoryFilterLink, "\uE71B", ProfileTypeFilter.None),
        new(HistoryFilterType.Image, Strings.HistoryFilterImage, "", ProfileTypeFilter.Image),
        new(HistoryFilterType.File, Strings.HistoryFilterFile, "\uE8B7", ProfileTypeFilter.FileAndGroup),
        new(HistoryFilterType.Starred, Strings.HistoryFilterStarred, "\uE734")
    ];

    public HistoryCategoriesViewModel(ConfigBase config, Action changed)
    {
        this.config = config;
        this.changed = changed;
        Options = VisibleOptions(config.GetConfig<HistoryWindowConfig>());
        selected = DefaultOption;
    }

    public ObservableCollection<HistoryCategoryOption> Options { get; private set; }
    public HistoryCategoryOption Transfers { get; } = new(HistoryFilterType.Transferring, Strings.HistoryFilterTransferring, "");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImageOnly))]
    [NotifyPropertyChangedFor(nameof(IsTransferring))]
    [NotifyPropertyChangedFor(nameof(SelectedOption))]
    private HistoryCategoryOption selected;

    // Settings is a sidebar destination, not a history filter. Keep the last query alive behind it.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsOpen), nameof(SelectedOption), nameof(IsTransferring))]
    private HistoryCategoryManagerViewModel? categorySettings;

    public bool IsSettingsOpen => CategorySettings is not null;
    public bool IsTransferring => !IsSettingsOpen && Selected.Kind == HistoryFilterType.Transferring;
    public HistoryCategoryOption? SelectedOption => IsSettingsOpen || IsTransferring ? null : Selected;
    public bool IsImageOnly => !Selected.IncludeLinks && Selected.Types == ProfileTypeFilter.Image;

    private HistoryCategoryOption DefaultOption =>
        Options.FirstOrDefault(item => item.Kind == HistoryFilterType.All) ?? Options[0];

    partial void OnSelectedChanged(HistoryCategoryOption? oldValue, HistoryCategoryOption newValue)
    {
        // Rebind the sidebar on rename or deserialization, but keep the current list and scroll position.
        if (oldValue?.Custom is { } previous && newValue.Custom is { } current && previous.HasSameFilter(current))
            return;
        changed();
    }

    [RelayCommand]
    private void ShowSettings() => CategorySettings ??= new(this);

    internal void CloseSettings() => CategorySettings = null;

    public void Select(HistoryCategoryOption option)
    {
        Selected = option;
        CloseSettings();
    }

    public void SelectBuiltIn(HistoryFilterType kind) =>
        Select(kind == HistoryFilterType.Transferring ? Transfers : builtIns.First(option => option.Kind == kind));

    [RelayCommand]
    private void ShowTransfers() => Select(Transfers);

    internal void Navigate(int delta)
    {
        var index = IsTransferring ? (delta > 0 ? -1 : 0) : Options.IndexOf(Selected);
        Select(Options[(index + delta + Options.Count) % Options.Count]);
    }

    private List<HistoryCategoryOption> OrderedOptions(HistoryWindowConfig settings)
    {
        var options = new List<HistoryCategoryOption>(builtIns);
        foreach (var rule in settings.Categories)
            options.Add(new(HistoryFilterType.Custom, rule.Name, "", rule.Types, rule));
        var positions = new Dictionary<string, int>();
        foreach (var key in settings.CategoryOrder)
            positions.TryAdd(key, positions.Count);
        // Stable sorting puts Links after Text for layouts saved before Links existed.
        if (positions.TryGetValue(nameof(HistoryFilterType.Text), out var textPosition))
            positions.TryAdd(nameof(HistoryFilterType.Link), textPosition);
        return [.. options.OrderBy(item => positions.GetValueOrDefault(item.OrderKey, int.MaxValue))];
    }

    private static bool IsShown(HistoryCategoryOption item, HistoryWindowConfig settings) =>
        item.Kind == HistoryFilterType.Starred ? settings.ShowStarredFilter : !settings.HiddenCategories.Contains(item.OrderKey);

    private ObservableCollection<HistoryCategoryOption> VisibleOptions(HistoryWindowConfig settings)
    {
        var visible = OrderedOptions(settings).Where(item => IsShown(item, settings)).ToList();
        return visible.Count == 0 ? [builtIns[0]] : [.. visible];
    }

    internal ObservableCollection<HistoryCategoryRow> CreateRows()
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        return [.. OrderedOptions(settings).Select(item => new HistoryCategoryRow(item, IsShown(item, settings)))];
    }

    internal void Refresh() => Refresh(config.GetConfig<HistoryWindowConfig>());

    private void Refresh(HistoryWindowConfig settings, bool preferNeighbor = false)
    {
        var previous = Options;
        Options = VisibleOptions(settings);
        var current = ResolveSelection(previous, preferNeighbor);
        OnPropertyChanged(nameof(Options));
        if (Selected == current)
            OnPropertyChanged(nameof(SelectedOption));
        else
            Selected = current;
    }

    private HistoryCategoryOption ResolveSelection(ObservableCollection<HistoryCategoryOption> previous, bool preferNeighbor)
    {
        if (Selected.Kind == HistoryFilterType.Transferring)
            return Transfers;

        var visible = Options.ToDictionary(item => item.OrderKey);
        if (visible.TryGetValue(Selected.OrderKey, out var current))
            return current;

        var index = previous.IndexOf(Selected);
        if (!preferNeighbor || index < 0)
            return DefaultOption;

        // When hiding the selected tab, prefer the next visible neighbor, then the previous one.
        var neighbors = previous.Skip(index + 1).Concat(previous.Take(index).Reverse());
        return neighbors.Select(old => visible.GetValueOrDefault(old.OrderKey))
            .FirstOrDefault(item => item is not null) ?? DefaultOption;
    }

    public void SaveOrder()
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        // Sidebar dragging changes only visible slots. Hidden categories retain their positions.
        var index = 0;
        var order = OrderedOptions(settings)
            .Select(item => IsShown(item, settings) ? Options[index++].OrderKey : item.OrderKey).ToArray();
        if (settings.CategoryOrder.SequenceEqual(order))
            return;
        Persist(settings with { CategoryOrder = order });
        CategorySettings?.Reload();
    }

    internal void SaveLayout(IReadOnlyList<HistoryCategoryRow> rows)
    {
        var hidden = rows.Where(row => !row.IsShown && row.Option.Kind != HistoryFilterType.Starred)
            .Select(row => row.Option.OrderKey);
        var settings = config.GetConfig<HistoryWindowConfig>() with
        {
            CategoryOrder = [.. rows.Select(row => row.Option.OrderKey)],
            HiddenCategories = [.. hidden],
            ShowStarredFilter = rows.Single(row => row.Option.Kind == HistoryFilterType.Starred).IsShown
        };
        Persist(settings);
        Refresh(settings, preferNeighbor: true);
    }

    private void Persist(HistoryWindowConfig settings)
    {
        config.SetConfig(settings);
        var saved = config.GetConfig<HistoryWindowConfig>();
        // ConfigBase restores its last saved snapshot on write failure.
        if (saved.ShowStarredFilter == settings.ShowStarredFilter
            && saved.CategoryOrder.SequenceEqual(settings.CategoryOrder)
            && saved.HiddenCategories.SequenceEqual(settings.HiddenCategories)
            && saved.Categories.Length == settings.Categories.Length
            && saved.Categories.Zip(settings.Categories).All(pair => pair.First.Matches(pair.Second)))
            return;
        Refresh(saved);
        throw new IOException(string.Format(Strings.SaveConfigFailed, config.Path));
    }

    public HistoryCategoryEditorViewModel CreateEditor(HistoryCategory? rule, IEnumerable<string> tags, string[] selectedTags) =>
        new(rule, tags, Selected, selectedTags, Save);

    private void Save(HistoryCategory rule)
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        if (OrderedOptions(settings).Any(item => item.Custom?.Id != rule.Id &&
            string.Equals(item.Name, rule.Name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException(Strings.HistoryCategoryDuplicate);
        var rules = settings.Categories.ToList();
        var index = rules.FindIndex(item => item.Id == rule.Id);
        if (index >= 0 && rules[index].Matches(rule))
            return;
        if (index < 0)
            rules.Add(rule);
        else
            rules[index] = rule;
        Store(settings, [.. rules]);
        if (index < 0)
            Selected = Options.Single(item => item.Custom?.Id == rule.Id);
    }

    internal void Delete(HistoryCategory rule)
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        Store(settings, [.. settings.Categories.Where(item => item.Id != rule.Id)]);
    }

    public void RenameTag(string name, string newName)
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        if (!settings.Categories.Any(rule => rule.Tags.Contains(name)))
            return;
        Store(settings, settings.Categories.Select(rule => rule with
        {
            Tags = HistoryTags.NormalizeNames(rule.Tags.Select(tag => tag == name ? newName : tag))
        }).ToArray());
    }

    private void Store(HistoryWindowConfig settings, HistoryCategory[] rules)
    {
        var ids = rules.Select(rule => rule.Id).ToHashSet();
        bool Keep(string key) => !Guid.TryParse(key, out var id) || ids.Contains(id);
        settings = settings with
        {
            Categories = rules,
            CategoryOrder = [.. settings.CategoryOrder.Where(Keep)],
            HiddenCategories = [.. settings.HiddenCategories.Where(Keep)]
        };
        Persist(settings);
        Refresh(settings);
        CategorySettings?.Reload();
    }
}
