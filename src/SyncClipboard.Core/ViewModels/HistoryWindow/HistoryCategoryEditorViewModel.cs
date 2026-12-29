using CommunityToolkit.Mvvm.ComponentModel;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.UserConfigs;

namespace SyncClipboard.Core.ViewModels;

public sealed partial class HistoryCategoryEditorViewModel : ObservableObject
{
    public sealed class Choice(string name, bool selected)
    {
        public string Name { get; } = name;
        public bool Selected { get; set; } = selected;
    }

    private readonly Guid id;
    private readonly Action<HistoryCategory> save;

    internal HistoryCategoryEditorViewModel(HistoryCategory? rule, IEnumerable<string> tags,
        HistoryCategoryOption current, string[] selectedTags, Action<HistoryCategory> save)
    {
        this.save = save;
        Title = rule is null ? Strings.HistoryCategoryNew : Strings.HistoryCategoryEdit;
        id = rule?.Id ?? Guid.NewGuid();
        Name = rule?.Name ?? "";
        var types = rule?.Types ?? current.Types;
        Link = rule?.IncludeLinks ?? current.IncludeLinks;
        Text = types.HasFlag(ProfileTypeFilter.Text);
        Image = types.HasFlag(ProfileTypeFilter.Image);
        File = types.HasFlag(ProfileTypeFilter.File);
        MatchAllTags = rule?.MatchAllTags ?? false;
        var chosen = rule?.Tags ?? selectedTags;
        Tags = tags.Concat(chosen).Distinct(StringComparer.Ordinal).Select(name => new Choice(name, chosen.Contains(name))).ToArray();
    }

    [ObservableProperty]
    private string error = string.Empty;

    public string Title { get; }
    public string Name { get; set; }
    public bool Text { get; set; }
    public bool Link { get; set; }
    public bool Image { get; set; }
    public bool File { get; set; }
    public bool MatchAllTags { get; set; }
    public Choice[] Tags { get; }

    public bool TrySave()
    {
        try
        {
            save(Build());
            Error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            Error = ex.Message;
            return false;
        }
    }

    private ProfileTypeFilter SelectedTypes => (Text ? ProfileTypeFilter.Text : 0) | (Image ? ProfileTypeFilter.Image : 0)
        | (File ? ProfileTypeFilter.FileAndGroup : 0);

    private HistoryCategory Build()
    {
        var name = Name.Trim();
        var types = SelectedTypes;
        if (name.Length is 0 or > 40 || name.Any(char.IsControl) || (!Link && types == ProfileTypeFilter.None))
            throw new ArgumentException(Strings.HistoryCategoryInvalid);
        var tags = HistoryTags.NormalizeNames(Tags.Where(item => item.Selected).Select(item => item.Name));
        if (MatchAllTags && tags.Length > HistoryTags.MaxCount)
            throw new ArgumentException(Strings.HistoryTagsInvalid);
        return new HistoryCategory(id, name, types, tags, MatchAllTags, Link);
    }
}
