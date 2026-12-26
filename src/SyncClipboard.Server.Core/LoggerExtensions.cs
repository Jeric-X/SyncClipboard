namespace SyncClipboard.Server.Core;

internal static class LoggerExtensions
{
    internal static void LogAccountOperation(this ILogger logger, string? actor, string? target, string operation,
        string result, string reason = "ok")
    {
        try
        {
            logger.LogWarning("Account operation {TimestampUtc:O} actor={Actor} target={TargetId} " +
                "operation={Operation} result={Result} reason={Reason}",
                DateTimeOffset.UtcNow, actor is "@system" or "@local" ? actor : ValidId(actor) ?? "@anonymous",
                ValidId(target), operation, result, reason);
        }
        catch (Exception)
        {
            // A log provider failure must not interrupt account changes or cleanup.
        }
    }

    private static string? ValidId(string? id) =>
        id is { Length: > 0 and <= 255 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? id : null;
}
