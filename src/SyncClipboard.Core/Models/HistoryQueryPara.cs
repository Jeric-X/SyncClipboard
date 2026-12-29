using System.Text.RegularExpressions;

namespace SyncClipboard.Core.Models;

public sealed partial record HistoryQueryPara
{
    // Links remain text profiles. Match the whole trimmed value, as on mobile.
    private const string LinkPattern = @"(?i)\A\s*https?://\S+\s*\z";

    [GeneratedRegex(LinkPattern)]
    private static partial Regex LinkRegex();

    public ProfileTypeFilter TypeFilter { get; init; } = ProfileTypeFilter.All;
    public bool LinksOnlyForText { get; init; }
    public bool? Starred { get; init; }
    public bool SearchTitles { get; init; }
    public string? SearchText { get; init; }
    public bool OnlyUntagged { get; init; }
    public string[] CategoryTags { get; init; } = [];
    public bool MatchAllCategoryTags { get; init; }

    // Validate at query execution and reuse the same normalized names for every incoming row.
    private readonly Lazy<string[]>? tagNames;
    public IReadOnlyCollection<string>? Tags
    {
        get;
        init
        {
            field = value;
            tagNames = value is { Count: > 0 } ? new(() => HistoryTags.NormalizeNames(value)) : null;
        }
    }

    private TagRule TagBar => OnlyUntagged && tagNames is not null
        ? throw new ArgumentException("Tags and untagged filter cannot be combined.")
        : new(tagNames?.Value ?? [], false);

    private TagRule Category => new(CategoryTags, MatchAllCategoryTags);

    private bool IncludesType(ProfileType type) =>
        TypeFilter == ProfileTypeFilter.All || (TypeFilter & (ProfileTypeFilter)(1 << (int)type)) != 0;

    private bool MatchesType(ProfileType type, string text) =>
        IncludesType(type) && (!LinksOnlyForText || type != ProfileType.Text || LinkRegex().IsMatch(text));

    public bool Matches(ProfileType type, bool starred, string text, string? title, string[] tags, bool ignoreStarred = false) =>
        (ignoreStarred || Starred is null || Starred == starred)
        && MatchesType(type, text)
        && (!OnlyUntagged || tags.Length == 0)
        && TagBar.Matches(tags)
        && Category.Matches(tags)
        && MatchesSearch(text, title);

    private bool MatchesSearch(string text, string? title) =>
        string.IsNullOrEmpty(SearchText) || HistorySearch.Contains(text, SearchText)
            || (SearchTitles && title is not null && HistorySearch.Contains(title, SearchText.Normalize()));

    internal IQueryable<HistoryRecord> Apply(IQueryable<HistoryRecord> records)
    {
        if (TypeFilter != ProfileTypeFilter.All)
        {
            var types = Enum.GetValues<ProfileType>().Where(IncludesType).ToArray();
            // Use LINQ rather than the C# 14 span overload in EF expression trees.
            records = records.Where(r => Enumerable.Contains(types, r.Type));
        }

        // Keep Regex.IsMatch in the expression tree so SQLite applies REGEXP before pagination.
        if (LinksOnlyForText)
        {
            var pattern = LinkPattern;
            records = records.Where(r => r.Type != ProfileType.Text || Regex.IsMatch(r.Text, pattern));
        }
        if (Starred is { } starred)
            records = records.Where(r => r.Stared == starred);
        if (OnlyUntagged)
            records = records.Where(r => r.Tags == null || r.Tags.Length == 0);

        records = HistorySearch.Apply(records, SearchText, SearchTitles);
        return Category.Apply(TagBar.Apply(records));
    }

    // The category and tag bar narrow the same result independently.
    private readonly record struct TagRule(string[] Names, bool MatchAll)
    {
        public bool Matches(string[] tags) =>
            Names.Length == 0 || (MatchAll ? Names.All(tags.Contains) : Names.Any(tags.Contains));

        public IQueryable<HistoryRecord> Apply(IQueryable<HistoryRecord> records)
        {
            var names = Names;
            if (names.Length == 0)
                return records;
            return MatchAll
                ? records.Where(r => r.Tags != null && names.All(name => Enumerable.Contains(r.Tags, name)))
                : records.Where(r => r.Tags != null && r.Tags.Any(name => Enumerable.Contains(names, name)));
        }
    }
}
