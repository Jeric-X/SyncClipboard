using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace SyncClipboard.Server.Core.Services.User;

internal static class UserNameValidator
{
    private const int MaxRunes = 64;

    // A migrated owner can keep the original Basic login until they choose a new name.
    internal static bool IsValidExistingName([NotNullWhen(true)] string? name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Contains(':');

    internal static bool IsTooLong(string name) => name.EnumerateRunes().Count() > MaxRunes;

    internal static void ValidateRename(string currentName, string userName, int maxBytes)
    {
        if (!IsValidNewName(userName) || userName == currentName || Encoding.UTF8.GetByteCount(userName) > maxBytes)
            throw new ArgumentException("Choose a different, valid username that fits in the Basic header.", nameof(userName));
    }

    internal static bool IsValidNewName([NotNullWhen(true)] string? name) =>
        GetNewNameError(name) is null;

    internal static string? GetNewNameError(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return "must not be empty.";
        if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]))
            return "does not support leading or trailing whitespace.";
        if (IsTooLong(name))
            return $"must not exceed {MaxRunes} characters.";

        foreach (var rune in name.EnumerateRunes())
        {
            if (rune.Value == ':' || IsInvisible(rune))
            {
                var character = rune.Value == ':' ? "':' (U+003A)" : $"U+{rune.Value:X4}";
                return $"does not support {character}.";
            }
        }
        return null;
    }

    // Include Braille Pattern Blank and Default_Ignorable_Code_Point ranges not covered by Format
    // (Unicode DerivedCoreProperties.txt).
    private static bool IsInvisible(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format ||
        rune.Value == 0x2800 ||
        rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or
            0x2065 or 0x3164 or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xFFF0 and <= 0xFFF8) or
            (>= 0xE0000 and <= 0xE0FFF);
}
