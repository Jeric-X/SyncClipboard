using SyncClipboard.Core.Encryption;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncClipboard.Core.RemoteServer.Adapter;

public sealed record StorageProfileSnapshot(ProfileDto Profile, string? Version);

public interface IStorageBasedServerAdapter : IServerAdapter
{
    Task<StorageProfileSnapshot?> GetProfileSnapshotAsync(CancellationToken cancellationToken = default);

    Task<bool> TrySetProfileAsync(ProfileDto profileDto, string? expectedVersion, CancellationToken cancellationToken = default);
}

// A single conditional write publishes the password parameters and the profile together.
internal sealed record EncryptedState(
    EncryptionMode Mode,
    [property: JsonConverter(typeof(StoredProfileConverter))] ProfileDto? Profile = null)
{
    internal static EncryptedState Parse(string json)
    {
        var state = JsonSerializer.Deserialize<EncryptedState>(json, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing encryption settings.");
        ValidateMode(state.Mode);
        return state;
    }

    internal static void ValidateMode(EncryptionMode? mode)
    {
        // Only an absent config denotes a legacy directory. An empty or replaced config must fail closed.
        if (mode == null || mode.Pending || string.IsNullOrWhiteSpace(mode.Check) || !mode.HasValidParameters())
            throw new InvalidDataException("Invalid encrypted storage configuration.");
    }
}

// A malformed profile must not prevent the account from reading and verifying Mode.
internal sealed class StoredProfileConverter : JsonConverter<ProfileDto>
{
    public override ProfileDto? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var start = reader;
        try
        {
            return JsonSerializer.Deserialize<ProfileDto>(ref reader, options);
        }
        catch (JsonException)
        {
            reader = start;
            reader.Skip(); // Still reject broken JSON syntax.
            return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, ProfileDto value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}

internal sealed record StorageSnapshot(EncryptedState State, string? Version);

internal interface IEncryptedStorageAdapter : IStorageBasedServerAdapter, IEncryptionTarget
{
    const string ModePath = "SyncClipboard.encryption.json";

    bool IEncryptionTarget.IsStorage => true;
    Task<(string? Json, string? Version)> ReadStateJsonAsync(CancellationToken token);
    Task<bool> CreateStateAsync(EncryptedState state, CancellationToken token);
    Task<bool> ReplaceStateAsync(EncryptedState state, string version, CancellationToken token);
    Task<bool> DeleteStateAsync(string version, CancellationToken token);
    Task DeleteUnusedFileAsync(string name, CancellationToken token);

    async Task<StorageSnapshot?> ReadStateAsync(CancellationToken token)
    {
        var (json, version) = await ReadStateJsonAsync(token);
        return json is null ? null : new StorageSnapshot(EncryptedState.Parse(json), version);
    }

    static EncryptionMode ModeOf(StorageSnapshot? current) => current?.State.Mode ?? new EncryptionMode();

    async Task<EncryptionMode> IEncryptionTarget.ReadModeAsync(CancellationToken token) =>
        ModeOf(await ReadStateAsync(token));

    Task<EncryptionChangeResult> IEncryptionTarget.InitializeModeAsync(EncryptionMode mode, CancellationToken token) =>
        WriteModeAsync(mode, token);

    async Task<EncryptionChangeResult> WriteModeAsync(EncryptionMode mode, CancellationToken token, string? version = null)
    {
        EncryptedState.ValidateMode(mode);
        var state = new EncryptedState(mode);
        var applied = version is null
            ? await CreateStateAsync(state, token)
            : await ReplaceStateAsync(state, version, token);

        // An SDK retry can return a conflict after the first PUT committed. Compare the randomly
        // generated parameters, not the profile: a peer may already have updated the clipboard.
        if (!applied && (await ReadStateAsync(token))?.State.Mode != mode)
            return EncryptionChangeResult.Changed;
        return EncryptionChangeResult.Applied;
    }

    static EntityTagHeaderValue? StrongETag(string? version)
    {
        // A wildcard would allow deleting a newer clipboard published after confirmation.
        return EntityTagHeaderValue.TryParse(version, out var tag) && !tag.IsWeak &&
            tag.Tag is not ("*" or "\"*\"" or "\"\"") ? tag : null;
    }
}
