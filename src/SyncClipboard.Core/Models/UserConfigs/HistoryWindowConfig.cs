using SyncClipboard.Shared.Attributes;
using System.Text.Json.Serialization;

namespace SyncClipboard.Core.Models.UserConfigs;

public enum HistoryListMode
{
    MultiLine,
    SingleLine,
    SingleLineWhenPreview
}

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
    public bool FollowCaretPosition { get; set; } = false;
    public bool FollowForegroundWindowScreen { get; set; } = false;
    public bool FollowMousePosition { get; set; } = false;
    public bool ShowPreviewPanel { get; set; } = false;
    public int ListViewWidth { get; set; } = 352;
    public int PasteDelayAfterWindowHiddenMilliseconds { get; set; } = 200;

    internal static IReadOnlyList<int> UiScalePresets { get; } = [50, 60, 70, 80, 90, 100, 110, 125, 150, 175, 200];

    public int UiScalePercent
    {
        get;
        init => field = UiScalePresets.Contains(value) ? value : 100;
    } = 100;

    private readonly HistoryListMode? listMode;
    public HistoryListMode ListMode
    {
        get => listMode ?? HistoryListMode.SingleLineWhenPreview;
        init => listMode = Enum.IsDefined(value) ? value : HistoryListMode.SingleLineWhenPreview;
    }

    // 兼容旧配置，ListMode 优先级与 JSON 属性顺序无关。
    [JsonInclude]
    private bool CompactListWhenPreview
    {
        init => listMode ??= value ? HistoryListMode.SingleLineWhenPreview : HistoryListMode.MultiLine;
    }
}
