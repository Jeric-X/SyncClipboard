namespace SyncClipboard.Server.Core.Utilities;

public static class ServerUserId
{
    public static string Normalize(string userId)
    {
        if (string.IsNullOrEmpty(userId) || userId.Length > 255 || !userId.All(char.IsAscii))
            throw new InvalidDataException("Invalid internal user ID.");

        var normalized = userId.ToLowerInvariant();
        return IsValid(normalized) ? normalized : throw new InvalidDataException("Invalid internal user ID.");
    }

    // Internal keys must name one portable directory without case aliases.
    public static bool IsValid(string? userId) =>
        userId is { Length: > 0 and <= 255 }
        && userId.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_')
        && userId is not ("con" or "prn" or "aux" or "nul")
        && userId is not ['c', 'o', 'm', >= '1' and <= '9'] and not ['l', 'p', 't', >= '1' and <= '9'];
}
