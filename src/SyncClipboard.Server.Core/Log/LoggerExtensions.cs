using System.Text.RegularExpressions;

namespace SyncClipboard.Server.Core.Log;

internal static partial class LoggerExtensions
{
    internal static void LogOperation(this ILogger logger, string? actor, string? target, string operation,
        string result, string reason = "ok")
    {
        try
        {
            logger.LogWarning("Operation {TimestampUtc:O} actor={Actor} target={TargetId} " +
                "operation={Operation} result={Result} reason={Reason}",
                DateTimeOffset.UtcNow, actor is "@system" or "@local" ? actor : ValidId(actor) ?? "@anonymous",
                ValidId(target), operation, result, reason);
        }
        catch (Exception)
        {
            // A log provider failure must not interrupt account changes or cleanup.
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,255}\z")]
    private static partial Regex AccountId { get; }

    internal static string? ValidId(string? id) =>
        id is not null && AccountId.Match(id) is { Success: true } match ? match.Value : null;
}
