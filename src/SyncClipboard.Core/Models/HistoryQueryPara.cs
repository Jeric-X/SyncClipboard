using System.Text.RegularExpressions;

namespace SyncClipboard.Core.Models;

public sealed partial record HistoryQueryPara
{
    // Links remain text profiles. Match the whole trimmed value, as on mobile.
    internal const string LinkPattern = @"(?i)\A\s*https?://\S+\s*\z";

    [GeneratedRegex(LinkPattern)]
    private static partial Regex LinkRegex();

    public ProfileTypeFilter TypeFilter { get; init; } = ProfileTypeFilter.All;
    public bool LinksOnlyForText { get; init; }
    public bool? Starred { get; init; }
    public bool SearchTitles { get; init; }
    public string? SearchText { get; init; }
    public IReadOnlyCollection<string>? Tags { get; init; }
    public string[] CategoryTags { get; init; } = [];
    public bool MatchAllCategoryTags { get; init; }
    public bool OnlyUntagged { get; init; }

    public bool Matches(ProfileType type, bool starred, string text, string? title, string[] tags, bool ignoreStarred = false)
    {
        if (TypeFilter != ProfileTypeFilter.All && (TypeFilter & (ProfileTypeFilter)(1 << (int)type)) == 0)
            return false;
        if (LinksOnlyForText && type == ProfileType.Text && !LinkRegex().IsMatch(text))
            return false;
        if (!ignoreStarred && Starred.HasValue && Starred.Value != starred)
            return false;
        if (OnlyUntagged && tags.Length != 0 || Tags is { Count: > 0 } && !Tags.Any(tags.Contains))
            return false;
        if (CategoryTags.Length > 0 && !(MatchAllCategoryTags ? CategoryTags.All(tags.Contains) : CategoryTags.Any(tags.Contains)))
            return false;
        return string.IsNullOrEmpty(SearchText) || HistorySearch.Contains(text, SearchText)
            || (SearchTitles && title is not null && HistorySearch.Contains(title, SearchText.Normalize()));
    }
}
