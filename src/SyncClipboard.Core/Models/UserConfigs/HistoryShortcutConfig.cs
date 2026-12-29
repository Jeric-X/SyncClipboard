using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Shared.Attributes;

namespace SyncClipboard.Core.Models.UserConfigs;

public enum HistoryShortcutAction
{
    Search, PreviousItem, NextItem, FirstItem, LastItem, ToggleStar, ToggleStarredFilter,
    ToggleTopmost, Delete, TogglePreview, NextFilter, PreviousFilter, CopyAndPaste, Copy, ExecuteRecommendedAction,
    PreviousTag, NextTag, ToggleTagsExpanded, TagAbove, TagBelow, EditTags, EditTitle, QuickActionPrefix,
    ZoomIn, ZoomOut
}

public enum HistoryQuickAction
{
    Copy, Paste
}

public enum HistoryMouseAction
{
    Copy = 1,
    CopyAndPaste = 2,
    ExecuteRecommendedAction = 6
}

public enum HistoryShortcutError
{
    None, Reserved, ModifierOnly, MultipleMainKeys, SingleInputCharacter, Conflict, PrefixModifiersOnly, RecordConflict
}

public sealed record HistoryRecordShortcut(HistoryRecordKey Record, Hotkey Hotkey);

[ConfigKey(ConfigKey, ConfigStorage.SyncClipboard)]
public record HistoryShortcutConfig
{
    public const string ConfigKey = "HistoryShortcuts";

    public Dictionary<HistoryShortcutAction, Hotkey> Shortcuts { get; set; } = [];
    public HistoryRecordShortcut[] RecordShortcuts { get; init; } = [];
    private HistoryQuickAction quickAction = HistoryQuickAction.Paste;

    public HistoryQuickAction QuickAction
    {
        get => quickAction;
        init => quickAction = Enum.IsDefined(value) ? value : HistoryQuickAction.Paste;
    }

    private HistoryMouseAction doubleClickAction = HistoryMouseAction.Copy;
    private HistoryMouseAction middleClickAction = HistoryMouseAction.CopyAndPaste;

    public HistoryMouseAction DoubleClickAction
    {
        get => doubleClickAction;
        set => doubleClickAction = Enum.IsDefined(value) ? value : HistoryMouseAction.Copy;
    }

    public HistoryMouseAction MiddleClickAction
    {
        get => middleClickAction;
        set => middleClickAction = Enum.IsDefined(value) ? value : HistoryMouseAction.CopyAndPaste;
    }

    public static Hotkey GetDefault(HistoryShortcutAction action) => action switch
    {
        HistoryShortcutAction.QuickActionPrefix => GetDefaultQuickActionPrefix(),
        HistoryShortcutAction.Search => new(Key.Ctrl, Key.F),
        HistoryShortcutAction.EditTags => new(Key.Ctrl, Key.T),
        HistoryShortcutAction.EditTitle => new(Key.F2),
        HistoryShortcutAction.PreviousItem => new(Key.Up),
        HistoryShortcutAction.NextItem => new(Key.Down),
        HistoryShortcutAction.FirstItem => new(Key.Ctrl, Key.Home),
        HistoryShortcutAction.LastItem => new(Key.Ctrl, Key.End),
        HistoryShortcutAction.ToggleStar => new(Key.Ctrl, Key.S),
        HistoryShortcutAction.ToggleStarredFilter => new(Key.Ctrl, Key.Shift, Key.S),
        HistoryShortcutAction.ToggleTopmost => new(Key.Ctrl, Key.Shift, Key.T),
        HistoryShortcutAction.Delete => new(Key.Ctrl, Key.D),
        HistoryShortcutAction.TogglePreview => new(Key.Ctrl, Key.P),
        HistoryShortcutAction.ZoomIn => new(Key.Ctrl, Key.Equal),
        HistoryShortcutAction.ZoomOut => new(Key.Ctrl, Key.Minus),
        HistoryShortcutAction.NextFilter => new(Key.Tab),
        HistoryShortcutAction.PreviousFilter => new(Key.Shift, Key.Tab),
        HistoryShortcutAction.PreviousTag => new(Key.Ctrl, Key.Left),
        HistoryShortcutAction.NextTag => new(Key.Ctrl, Key.Right),
        HistoryShortcutAction.ToggleTagsExpanded => new(Key.Ctrl, Key.G),
        HistoryShortcutAction.TagAbove => new(Key.Ctrl, Key.Up),
        HistoryShortcutAction.TagBelow => new(Key.Ctrl, Key.Down),
        HistoryShortcutAction.CopyAndPaste => new(Key.Enter),
        HistoryShortcutAction.Copy => new(Key.Alt, Key.Enter),
        _ => Hotkey.Nothing
    };

    private static Hotkey GetDefaultQuickActionPrefix()
    {
        if (OperatingSystem.IsMacOS())
            return new(Key.Meta);

        return new(Key.Ctrl);
    }

    public Hotkey GetShortcut(HistoryShortcutAction action)
    {
        if (Shortcuts.TryGetValue(action, out var hotkey))
            return hotkey;

        var fallback = GetDefault(action);
        // Older profiles may already use the new zoom defaults for another action or record.
        if (action is HistoryShortcutAction.ZoomIn or HistoryShortcutAction.ZoomOut &&
            (Shortcuts.ContainsValue(fallback) || RecordShortcuts.Any(binding => binding.Hotkey == fallback)))
            return Hotkey.Nothing;
        return fallback;
    }

    public static bool IsReserved(Hotkey hotkey) => hotkey.Keys.Contains(Key.Esc)
        || hotkey == new Hotkey(Key.Ctrl, Key.W)
        || (OperatingSystem.IsMacOS() && hotkey == new Hotkey(Key.Meta, Key.W));

    public bool CanAssign(HistoryShortcutAction action, Hotkey hotkey) =>
        Validate(action, hotkey).Error == HistoryShortcutError.None;

    public (HistoryShortcutError Error, HistoryShortcutAction? ConflictingAction) Validate(
        HistoryShortcutAction action, Hotkey hotkey) => ValidateBinding(action, hotkey);

    public (HistoryShortcutError Error, HistoryShortcutAction? ConflictingAction) ValidateRecordShortcut(Hotkey hotkey) =>
        ValidateBinding(null, hotkey);

    private (HistoryShortcutError Error, HistoryShortcutAction? ConflictingAction) ValidateBinding(
        HistoryShortcutAction? action, Hotkey hotkey)
    {
        if (hotkey == Hotkey.Nothing)
            return (HistoryShortcutError.None, null);
        if (IsReserved(hotkey))
            return (HistoryShortcutError.Reserved, null);

        var mainKeyCount = hotkey.Keys.Count(key => key is not (Key.Ctrl or Key.Shift or Key.Alt or Key.Meta));
        if (action == HistoryShortcutAction.QuickActionPrefix)
            return mainKeyCount == 0
                ? (HistoryShortcutError.None, null) : (HistoryShortcutError.PrefixModifiersOnly, null);
        if (mainKeyCount == 0)
            return (HistoryShortcutError.ModifierOnly, null);
        if (mainKeyCount > 1)
            return (HistoryShortcutError.MultipleMainKeys, null);
        if (action.HasValue && IsSingleInputCharacter(hotkey))
            return (HistoryShortcutError.SingleInputCharacter, null);

        return FindBindingConflict(action, hotkey);
    }

    private (HistoryShortcutError, HistoryShortcutAction?) FindBindingConflict(HistoryShortcutAction? action, Hotkey hotkey)
    {
        if (action.HasValue && RecordShortcuts.Any(binding => binding.Hotkey == hotkey))
            return (HistoryShortcutError.RecordConflict, null);

        foreach (var other in Enum.GetValues<HistoryShortcutAction>())
        {
            if (other != action && GetShortcut(other) == hotkey)
                return (HistoryShortcutError.Conflict, other);
        }
        return (HistoryShortcutError.None, null);
    }

    public static int GetQuickActionNumber(Hotkey prefix, Hotkey hotkey)
    {
        if (prefix.Keys.Length == 0 || hotkey.Keys.Length != prefix.Keys.Length + 1 ||
            !hotkey.Keys.AsSpan(0, prefix.Keys.Length).SequenceEqual(prefix.Keys))
            return 0;

        return hotkey.Keys[^1] switch
        {
            >= Key._1 and <= Key._9 => hotkey.Keys[^1] - Key._1 + 1,
            >= Key.NumPad1 and <= Key.NumPad9 => hotkey.Keys[^1] - Key.NumPad1 + 1,
            _ => 0
        };
    }

    /// <summary>Returns a new configuration with the shortcut assigned to the record, or cleared for <see cref="Hotkey.Nothing"/>.</summary>
    public HistoryShortcutConfig SetRecordShortcut(HistoryRecordKey record, Hotkey hotkey)
    {
        var bindings = RecordShortcuts.Where(binding => binding.Record != record);
        if (hotkey != Hotkey.Nothing)
            bindings = bindings.Where(binding => binding.Hotkey != hotkey).Append(new(record, hotkey));
        return this with { RecordShortcuts = bindings.ToArray() };
    }

    private static bool IsSingleInputCharacter(Hotkey hotkey)
    {
        if (hotkey.Keys.Length != 1)
            return false;

        var key = hotkey.Keys[0];
        return (key >= Key._0 && key <= Key.Z)
            || (key >= Key.NumPad0 && key <= Key.NumPadEqual)
            || (key >= Key.Semicolon && key <= Key.Quote)
            || key is Key.Space or Key.OEM_8 or Key.OEM_102 or Key.Underscore or Key.Yen or Key.JpComma;
    }

    public HistoryShortcutAction? Match(Hotkey hotkey)
    {
        if (hotkey == Hotkey.Nothing || IsReserved(hotkey) || IsSingleInputCharacter(hotkey))
            return null;
        foreach (var action in Enum.GetValues<HistoryShortcutAction>())
        {
            if (action != HistoryShortcutAction.QuickActionPrefix && GetShortcut(action) == hotkey)
                return action;
        }

        // The shifted plus and keypad keys are alternatives only while the default binding is active.
        HistoryShortcutAction? alias = hotkey.Keys switch
        {
            [Key.Ctrl, Key.Shift, Key.Equal] or [Key.Ctrl, Key.Add] => HistoryShortcutAction.ZoomIn,
            [Key.Ctrl, Key.Subtract] => HistoryShortcutAction.ZoomOut,
            _ => null
        };
        return alias is { } zoom && GetShortcut(zoom) == GetDefault(zoom) &&
            !RecordShortcuts.Any(binding => binding.Hotkey == hotkey) ? zoom : null;
    }

    public virtual bool Equals(HistoryShortcutConfig? other) => other is not null
        && RecordShortcuts.SequenceEqual(other.RecordShortcuts)
        && QuickAction == other.QuickAction
        && DoubleClickAction == other.DoubleClickAction
        && MiddleClickAction == other.MiddleClickAction
        && Shortcuts.Count == other.Shortcuts.Count
        && !Shortcuts.Except(other.Shortcuts).Any();

    public override int GetHashCode() => HashCode.Combine(
        QuickAction, DoubleClickAction, MiddleClickAction, RecordShortcuts.Aggregate(0, HashCode.Combine),
        Shortcuts.Aggregate(0, (hash, pair) => hash ^ pair.GetHashCode()));
}
