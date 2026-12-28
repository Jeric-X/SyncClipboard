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

public sealed class HistoryCategoryRow(HistoryCategoryOption option, bool shown)
{
    public HistoryCategoryOption Option { get; } = option;
    public bool IsShown { get; set; } = shown;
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
        var settings = config.GetConfig<HistoryWindowConfig>();
        Options = VisibleOptions(settings);
        selected = Options.FirstOrDefault(item => item.Kind == HistoryFilterType.All) ?? Options[0];
        showTransfersButton = IsShown(Transfers, settings);
    }

    public ObservableCollection<HistoryCategoryOption> Options { get; private set; }
    public HistoryCategoryOption Transfers { get; } = new(HistoryFilterType.Transferring, Strings.HistoryFilterTransferring, "\uE895");

    [ObservableProperty]
    private bool showTransfersButton;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImageOnly))]
    [NotifyPropertyChangedFor(nameof(IsTransferring))]
    [NotifyPropertyChangedFor(nameof(SelectedOption))]
    private HistoryCategoryOption selected;

    public bool IsTransferring => Selected.Kind == HistoryFilterType.Transferring;
    public HistoryCategoryOption? SelectedOption => IsTransferring ? null : Selected;
    public bool IsImageOnly => !Selected.IncludeLinks && Selected.Types == ProfileTypeFilter.Image;
    partial void OnSelectedChanged(HistoryCategoryOption value) => changed();

    public void SelectBuiltIn(HistoryFilterType kind) =>
        Selected = kind == HistoryFilterType.Transferring ? Transfers : builtIns.First(option => option.Kind == kind);

    [RelayCommand]
    private void ShowTransfers() => Selected = Transfers;

    internal void Navigate(int delta)
    {
        var index = IsTransferring ? (delta > 0 ? -1 : 0) : Options.IndexOf(Selected);
        Selected = Options[(index + delta + Options.Count) % Options.Count];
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

    public ObservableCollection<HistoryCategoryRow> CreateRows()
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        return [.. OrderedOptions(settings).Select(item => new HistoryCategoryRow(item, IsShown(item, settings)))];
    }

    internal void Refresh(bool preferNeighbor = false)
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        var previous = Options;
        var index = previous.IndexOf(Selected);
        Options = VisibleOptions(settings);
        ShowTransfersButton = IsShown(Transfers, settings);
        var visible = Options.ToDictionary(item => item.OrderKey);
        var current = IsTransferring && ShowTransfersButton ? Transfers : visible.GetValueOrDefault(Selected.OrderKey);
        if (current is null && preferNeighbor && index >= 0)
        {
            // Prefer the next still-visible tab, then the previous one, as on mobile.
            var neighbors = previous.Skip(index + 1).Concat(previous.Take(index).Reverse());
            current = neighbors.Select(old => visible.GetValueOrDefault(old.OrderKey)).FirstOrDefault(item => item is not null);
        }
        current ??= Options.FirstOrDefault(item => item.Kind == HistoryFilterType.All) ?? Options[0];
        // Deserialization creates new tag arrays. Keep the active query and scroll position if its rule is unchanged.
        if (Selected.Custom is { } rule && current.Custom is { } next && rule.Matches(next))
        {
            Options[Options.IndexOf(current)] = Selected;
            current = Selected;
        }
        OnPropertyChanged(nameof(Options));
        if (Selected == current)
        {
            OnPropertyChanged(nameof(Selected));
            OnPropertyChanged(nameof(SelectedOption));
        }
        else
            Selected = current;
    }

    public void SaveOrder()
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        // Sidebar dragging changes only visible slots. Hidden categories retain their positions.
        var index = 0;
        var order = OrderedOptions(settings).Select(item => IsShown(item, settings) ? Options[index++].OrderKey : item.OrderKey).ToArray();
        if (settings.CategoryOrder.SequenceEqual(order))
            return;
        SaveLayout(settings with { CategoryOrder = order });
    }

    public void SaveLayout(IReadOnlyList<HistoryCategoryRow> rows, bool showTransfers)
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        var hidden = rows.Where(row => !row.IsShown && row.Option.Kind != HistoryFilterType.Starred)
            .Select(row => row.Option.OrderKey).ToList();
        if (!showTransfers)
            hidden.Add(Transfers.OrderKey);
        SaveLayout(settings with
        {
            CategoryOrder = [.. rows.Select(row => row.Option.OrderKey)],
            HiddenCategories = [.. hidden],
            ShowStarredFilter = rows.Single(row => row.Option.Kind == HistoryFilterType.Starred).IsShown
        });
        Refresh(preferNeighbor: true);
    }

    private void SaveLayout(HistoryWindowConfig settings)
    {
        config.SetConfig(settings);
        var saved = config.GetConfig<HistoryWindowConfig>();
        if (saved.ShowStarredFilter != settings.ShowStarredFilter || !saved.CategoryOrder.SequenceEqual(settings.CategoryOrder)
            || !saved.HiddenCategories.SequenceEqual(settings.HiddenCategories))
        {
            Refresh();
            throw new IOException(string.Format(Strings.SaveConfigFailed, config.Path));
        }
    }

    public HistoryCategoryEditorViewModel CreateEditor(HistoryCategory? rule, IEnumerable<string> tags, string[] selectedTags) =>
        new(rule, tags, Selected, selectedTags);

    public void Save(HistoryCategoryEditorViewModel editor)
    {
        var rule = editor.Build();
        var settings = config.GetConfig<HistoryWindowConfig>();
        if (OrderedOptions(settings).Any(item => item.Custom?.Id != rule.Id &&
            string.Equals(item.Name, rule.Name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException(Strings.HistoryCategoryDuplicate);
        var rules = settings.Categories.ToList();
        var index = rules.FindIndex(item => item.Id == rule.Id);
        if (index < 0)
            rules.Add(rule);
        else
            rules[index] = rule;
        Store([.. rules]);
        if (index < 0)
            Selected = Options.Single(item => item.Custom?.Id == rule.Id);
    }

    public void Delete(HistoryCategory rule) =>
        Store(config.GetConfig<HistoryWindowConfig>().Categories.Where(item => item.Id != rule.Id).ToArray());

    public void RenameTag(string name, string newName)
    {
        var rules = config.GetConfig<HistoryWindowConfig>().Categories;
        if (!rules.Any(rule => rule.Tags.Contains(name)))
            return;
        Store(rules.Select(rule => rule with
        {
            Tags = HistoryTags.NormalizeNames(rule.Tags.Select(tag => tag == name ? newName : tag))
        }).ToArray());
    }

    private void Store(HistoryCategory[] rules)
    {
        var settings = config.GetConfig<HistoryWindowConfig>();
        bool Keep(string key) => !Guid.TryParse(key, out var id) || rules.Any(rule => rule.Id == id);
        config.SetConfig(settings with
        {
            Categories = rules,
            CategoryOrder = [.. settings.CategoryOrder.Where(Keep)],
            HiddenCategories = [.. settings.HiddenCategories.Where(Keep)]
        });
        var saved = config.GetConfig<HistoryWindowConfig>().Categories;
        if (saved.Length != rules.Length || saved.Zip(rules).Any(pair => !pair.First.Matches(pair.Second)))
            throw new IOException(string.Format(Strings.SaveConfigFailed, config.Path));
        Refresh();
    }
}
