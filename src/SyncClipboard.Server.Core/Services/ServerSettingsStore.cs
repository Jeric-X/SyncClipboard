using System.Text;
using System.Text.Json;

namespace SyncClipboard.Server.Core.Services;

public sealed class ServerSettingsStore(ServerEnvProvider env)
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowDuplicateProperties = false
    };

    private readonly string _path = Path.Combine(env.GetDbDir(), "settings.json");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Dictionary<string, JsonElement>? _current;

    public async Task<T?> GetAsync<T>(string section, CancellationToken token) where T : class
    {
        token.ThrowIfCancellationRequested();
        var settings = _current;
        if (settings is null)
        {
            await _gate.WaitAsync(token);
            try
            {
                settings = _current ??= await LoadAsync(replaceDamaged: false, token);
            }
            finally
            {
                _gate.Release();
            }
        }

        if (!settings.TryGetValue(section, out var value))
            return null;

        try
        {
            return value.Deserialize<T>(JsonOptions) ?? throw new InvalidDataException($"Null settings for {section}.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Invalid settings for {section}.", ex);
        }
    }

    public async Task SaveAsync<T>(string section, T value, CancellationToken token) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        await _gate.WaitAsync(token);
        try
        {
            // Merge into a fresh copy so readers see only successfully published settings.
            var settings = await LoadAsync(replaceDamaged: true, token);
            settings[section] = JsonSerializer.SerializeToElement(value, JsonOptions);
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions), token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
            _current = settings;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, JsonElement>> LoadAsync(bool replaceDamaged, CancellationToken token)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(_path, token);
            var offset = bytes.AsSpan().StartsWith(Utf8.Preamble) ? Utf8.Preamble.Length : 0;
            var json = Utf8.GetString(bytes, offset, bytes.Length - offset);
            return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions)
                ?? throw new JsonException("Missing server settings.");
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            if (replaceDamaged)
                return [];

            throw new InvalidDataException("Invalid server settings.", ex);
        }
    }
}
