using SyncClipboard.Shared.Attributes;

namespace SyncClipboard.Core.Models.UserConfigs;

public sealed record HistoryCategory(Guid Id, string Name, ProfileTypeFilter Types, string[] Tags, bool MatchAllTags, bool IncludeLinks = false)
{
    internal bool HasSameFilter(HistoryCategory other) => Id == other.Id && Types == other.Types
        && IncludeLinks == other.IncludeLinks && MatchAllTags == other.MatchAllTags && Tags.SequenceEqual(other.Tags);

    internal bool Matches(HistoryCategory other) => Name == other.Name && HasSameFilter(other);
}

[ConfigKey(ConfigKey, ConfigStorage.Runtime)]
public record class HistoryWindowConfig
{
    public const string ConfigKey = "HistoryWindow";

    public HistoryCategory[] Categories { get; init; } = [];
    public string[] CategoryOrder { get; init; } = [];
    public string[] HiddenCategories { get; init; } = [];
    public string[] PinnedTags { get; init; } = [];

    public int Width { get; set; } = 850;
    public int Height { get; set; } = 530;
    public bool IsTopmost { get; set; } = false;
    public bool ScrollToTopOnReopen { get; set; } = false;
    public bool CloseWhenLostFocus { get; set; } = true;
    public bool ShowSyncState { get; set; } = true;
    public bool OnlyShowStarred { get; set; } = false;
    public bool MultiTagFilter { get; init; } = false;
    public bool ShowTagCounts { get; init; } = false;
    public bool ShowTagBar { get; init; } = true;
    public bool ShowStarredFilter { get; set; } = false;
    public bool SortByLastAccessed { get; set; } = false;
    public int FontScalePercent { get; set; } = 100;
    public bool FollowCaretPosition { get; set; } = false;
    public bool FollowForegroundWindowScreen { get; set; } = false;
    public bool FollowMousePosition { get; set; } = false;
    public bool ShowPreviewPanel { get; set; } = false;
    public int ListViewWidth { get; set; } = 352;
    public bool CompactListWhenPreview { get; set; } = true;
    public int PasteDelayAfterWindowHiddenMilliseconds { get; set; } = 200;
}
