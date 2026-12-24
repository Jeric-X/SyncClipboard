using System.Text.Json.Serialization;

namespace SyncClipboard.Server.Core.Models;

internal sealed class StorageQuotaEntity
{
    public const int InstanceId = 1;
    public int Id { get; init; } = InstanceId;
    public long InstanceBytes { get; init; } = 20L << 30;
    public long DefaultStorageBytes { get; init; } = 2L << 30;
    public int DefaultHistoryCount { get; init; } = 10_000;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
[JsonNumberHandling(JsonNumberHandling.Strict)]
public sealed record InstanceQuota(
    [property: JsonRequired] long InstanceBytes,
    [property: JsonRequired] UserQuotaLimits Defaults);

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

public sealed record UserQuota(long InstanceBytes, UserQuotaOverrides Overrides, UserQuotaLimits EffectiveLimits);
