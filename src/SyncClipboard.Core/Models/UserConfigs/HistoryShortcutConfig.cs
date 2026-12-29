using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Shared.Attributes;

namespace SyncClipboard.Core.Models.UserConfigs;

public enum HistoryShortcutAction
{
    Search, PreviousItem, NextItem, FirstItem, LastItem, ToggleStar, ToggleStarredFilter,
    ToggleTopmost, Delete, TogglePreview, NextFilter, PreviousFilter, CopyAndPaste, Copy, ExecuteRecommendedAction,
    PreviousTag, NextTag, ToggleTagsExpanded, TagAbove, TagBelow, EditTags, EditTitle, QuickActionPrefix,
    ZoomIn, ZoomOut, ZoomPrefix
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

    internal static IReadOnlyList<HistoryShortcutAction> ConfigurableActions { get; } =
        Enum.GetValues<HistoryShortcutAction>().Where(action => !IsZoomAction(action)).ToArray();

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
        HistoryShortcutAction.ZoomPrefix => new(Key.Ctrl),
        HistoryShortcutAction.ZoomIn or HistoryShortcutAction.ZoomOut =>
            ZoomShortcut(GetDefault(HistoryShortcutAction.ZoomPrefix), action),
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

    private static bool IsPrefix(HistoryShortcutAction? action) =>
        action is HistoryShortcutAction.QuickActionPrefix or HistoryShortcutAction.ZoomPrefix;

    private static bool IsModifier(Key key) => key is Key.Ctrl or Key.Shift or Key.Alt or Key.Meta;

    private static bool IsZoomAction(HistoryShortcutAction action) =>
        action is HistoryShortcutAction.ZoomIn or HistoryShortcutAction.ZoomOut;

    private static Hotkey ZoomShortcut(Hotkey prefix, HistoryShortcutAction action) => prefix == Hotkey.Nothing
        ? Hotkey.Nothing : new Hotkey([.. prefix.Keys, action == HistoryShortcutAction.ZoomIn ? Key.Equal : Key.Minus]);

    public Hotkey GetShortcut(HistoryShortcutAction action)
    {
        if (!IsZoomAction(action))
            return GetBinding(action);

        var shortcut = ZoomShortcut(GetBinding(HistoryShortcutAction.ZoomPrefix), action);
        return Match(shortcut) == action ? shortcut : Hotkey.Nothing;
    }

    private Hotkey GetBinding(HistoryShortcutAction action)
    {
        var configured = Shortcuts.GetValueOrDefault(action);
        return configured is not null && (!IsPrefix(action) || configured.Keys.All(IsModifier))
            ? configured : GetDefault(action);
    }

    public static bool IsReserved(Hotkey hotkey) => hotkey.Keys.Contains(Key.Esc)
        || hotkey == new Hotkey(Key.Ctrl, Key.W)
        || (OperatingSystem.IsMacOS() && hotkey == new Hotkey(Key.Meta, Key.W));

    public bool CanAssign(HistoryShortcutAction action, Hotkey hotkey) =>
        Validate(action, hotkey).Error == HistoryShortcutError.None;

    public (HistoryShortcutError Error, HistoryShortcutAction? ConflictingAction) Validate(
        HistoryShortcutAction action, Hotkey hotkey) => Validate(action, hotkey, out _);

    internal (HistoryShortcutError Error, HistoryShortcutAction? ConflictingAction) Validate(
        HistoryShortcutAction action, Hotkey hotkey, out Hotkey checkedHotkey)
    {
        checkedHotkey = hotkey;
        var result = ValidateBinding(action, hotkey);
        if (action != HistoryShortcutAction.ZoomPrefix || result.Error != HistoryShortcutError.None || hotkey == Hotkey.Nothing)
            return result;

        // Only the two main keys are required. Explicit bindings on alternate keys still take priority.
        foreach (var zoom in new[] { HistoryShortcutAction.ZoomIn, HistoryShortcutAction.ZoomOut })
        {
            var shortcut = ZoomShortcut(hotkey, zoom);
            var conflict = FindBindingConflict(zoom, shortcut);
            if (conflict.Error != HistoryShortcutError.None)
            {
                checkedHotkey = shortcut;
                return conflict;
            }
        }
        return result;
    }

    public (HistoryShortcutError Error, HistoryShortcutAction? ConflictingAction) ValidateRecordShortcut(Hotkey hotkey) =>
        ValidateBinding(null, hotkey);

    private (HistoryShortcutError Error, HistoryShortcutAction? ConflictingAction) ValidateBinding(
        HistoryShortcutAction? action, Hotkey hotkey)
    {
        if (hotkey == Hotkey.Nothing)
            return (HistoryShortcutError.None, null);
        if (IsReserved(hotkey))
            return (HistoryShortcutError.Reserved, null);

        var mainKeyCount = hotkey.Keys.Count(key => !IsModifier(key));
        if (IsPrefix(action))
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

    private (HistoryShortcutError Error, HistoryShortcutAction? ConflictingAction) FindBindingConflict(
        HistoryShortcutAction? action, Hotkey hotkey)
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

    private static bool MatchesPrefix(Hotkey prefix, Hotkey hotkey) =>
        prefix.Keys.Length > 0 && hotkey.Keys.Length == prefix.Keys.Length + 1 &&
        hotkey.Keys.AsSpan(0, prefix.Keys.Length).SequenceEqual(prefix.Keys);

    public static int GetQuickActionNumber(Hotkey prefix, Hotkey hotkey)
    {
        if (!MatchesPrefix(prefix, hotkey))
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
        foreach (var action in ConfigurableActions)
        {
            if (!IsPrefix(action) && GetBinding(action) == hotkey)
                return action;
        }

        return MatchZoomShortcut(hotkey);
    }

    private HistoryShortcutAction? MatchZoomShortcut(Hotkey hotkey)
    {
        // Explicit bindings take priority on each physical key.
        var key = hotkey.Keys[^1];
        if (key is not (Key.Equal or Key.Add or Key.Minus or Key.Subtract) ||
            RecordShortcuts.Any(binding => binding.Hotkey == hotkey))
            return null;

        var prefix = GetBinding(HistoryShortcutAction.ZoomPrefix);
        if (key == Key.Equal && hotkey.Keys.Contains(Key.Shift) && !prefix.Keys.Contains(Key.Shift))
        {
            // The main keyboard may report '+' as Shift + '='.
            hotkey = new Hotkey(hotkey.Keys.Where(k => k != Key.Shift));
        }
        if (!MatchesPrefix(prefix, hotkey))
            return null;
        return key is Key.Equal or Key.Add ? HistoryShortcutAction.ZoomIn : HistoryShortcutAction.ZoomOut;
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
