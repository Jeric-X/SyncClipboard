using System.Text.Json.Serialization;

namespace SyncClipboard.Server.Core.Models;

internal sealed class UserStorageQuotaEntity
{
    public required string UserId { get; init; }
    // Null until the first successful measurement. Zero is a measured value.
    public long? UsedBytes { get; set; }
    public long? MaxStorageBytes { get; set; }
    public int? MaxHistoryCount { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed record InstanceQuota(
    [property: JsonRequired] long InstanceBytes,
    [property: JsonRequired] UserQuotaLimits Defaults)
{
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Defaults);
        ValidateBytes(InstanceBytes);
        ValidateBytes(Defaults.StorageBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(Defaults.HistoryCount);
    }

    internal static void ValidateBytes(long? bytes)
    {
        const long maxSafeInteger = (1L << 53) - 1;
        if (bytes is < 0 or > maxSafeInteger)
            throw new ArgumentOutOfRangeException(nameof(bytes));
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed record UserQuotaLimits(
    [property: JsonRequired] long StorageBytes,
    [property: JsonRequired] int HistoryCount);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed record UserQuotaOverrides(
    [property: JsonRequired] long? StorageBytes,
    [property: JsonRequired] int? HistoryCount);

public sealed record UserQuota(long InstanceBytes, UserQuotaLimits Defaults, UserQuotaOverrides Overrides, long? UsedBytes)
{
    public UserQuotaLimits EffectiveLimits => new(
        Overrides.StorageBytes ?? Defaults.StorageBytes,
        Overrides.HistoryCount ?? Defaults.HistoryCount);
}
