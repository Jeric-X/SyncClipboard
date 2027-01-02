using SyncClipboard.Core.Encryption;
using System.Net;
using System.Net.Http.Json;

namespace SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;

public sealed partial class OfficialAdapter : IEncryptionTarget
{
    private volatile string? _encryptionSalt;
    internal event Action? EncryptionChanged;

    bool IEncryptionTarget.RequireEndToEndEncryption => _officialConfig.RequireEndToEndEncryption;
    bool IEncryptionTarget.IsStorage => false;

    void IEncryptionTarget.ClearModeCache() => ClearCapabilities();

    private void ClearCapabilities()
    {
        lock (_hubLock)
            _capabilitiesTask = null;
    }

    async Task<EncryptionMode> IEncryptionTarget.ReadModeAsync(CancellationToken token)
    {
        var mode = (await GetCapabilitiesAsync(token)).Encryption
            ?? throw new InvalidDataException("Missing server encryption mode.");
        _encryptionSalt = _officialConfig.RequireEndToEndEncryption ? mode.Salt : null;
        return mode;
    }

    async Task<EncryptionChangeResult> IEncryptionTarget.InitializeModeAsync(EncryptionMode mode, CancellationToken token)
    {
        using var response = await _httpClient.PutAsJsonAsync("api/encryption/check", new { mode.Check, mode.Salt }, token);
        ClearCapabilities();
        if (response.StatusCode == HttpStatusCode.Conflict)
            return EncryptionChangeResult.Changed;
        response.EnsureSuccessStatusCode();
        if (await response.Content.ReadFromJsonAsync<EncryptionMode>(token) != mode)
            throw new InvalidDataException("Unexpected encryption parameters.");
        return EncryptionChangeResult.Applied;
    }

    private void InvalidateEncryption()
    {
        ClearCapabilities();
        EncryptionChanged?.Invoke();
    }

    private sealed class EncryptionHandler(OfficialAdapter owner, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (owner._encryptionSalt is { } salt)
                request.Headers.Add(EncryptionMode.EncryptedHeader, salt);
            var response = await base.SendAsync(request, token);
            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
                owner.InvalidateEncryption();
            return response;
        }
    }
}
