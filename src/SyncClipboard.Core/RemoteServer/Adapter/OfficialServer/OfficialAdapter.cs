using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using NativeNotification.Interface;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter.WebDavServer;
using SyncClipboard.Server.Core.Constants;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Hubs;
using System.Text.Json;
using System.Web;
using SyncClipboard.Core.Utilities.Web;
using System.Net.Http.Json;
using System.Net;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Utilities.Updater;
using SyncClipboard.Core.Utilities;
using System.Security.Cryptography;

namespace SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;

public sealed partial class OfficialAdapter(
    ILogger logger,
    IAppConfig appConfig,
    INotificationManager? notifications = null,
    [FromKeyedServices(Env.RuntimeConfigName)] ConfigBase? runtimeConfig = null,
    IThreadDispatcher? dispatcher = null)
    : IServerAdapter<OfficialConfig>, IOfficialServerAdapter, IOfficialSyncServer, IDisposable
{
    private const int DownloadBufferSize = 102400;
    private readonly ILogger _logger = logger;
    private readonly IAppConfig _appConfig = appConfig;
    private readonly WebDavAdapter _webDavAdapter = new(logger, appConfig);
    private readonly Lock _hubLock = new();
    private readonly Lock _httpClientLock = new();
    private HubConnection? _hubConnection;
    private Task<ServerCapabilitiesDto>? _capabilitiesTask;
    private OfficialConfig _officialConfig = new OfficialConfig();
    private TimeSpan _requestTimeout = TimeSpan.FromSeconds(100);
    private HttpClient _httpClient = new HttpClient();
    private IWebProxy _proxy = new WebProxy();
    private bool _notifyCapabilitiesOnApply = true;
    private bool _disposed;

    public event Action<ProfileDto>? ProfileDtoChanged;
    public event Action<HistoryRecordDto>? HistoryChanged;
    public event Action<Exception?>? ServerDisconnected;
    public event Action? ServerConnected;

    public void SetConfig(OfficialConfig config, SyncConfig syncConfig)
    {
        if (!Equals(_officialConfig, config))
        {
            ClearCapabilities();
            _encryptionSalt = null;
            _notifyCapabilitiesOnApply = true;
        }
        _officialConfig = config;
        var timeoutSeconds = syncConfig.TimeOut == 0 ? 100u : syncConfig.TimeOut;
        _requestTimeout = TimeSpan.FromSeconds(Math.Min(timeoutSeconds, int.MaxValue / 1000u));
        _webDavAdapter.SetConfig(new WebDavConfig
        {
            RemoteURL = config.RemoteURL,
            UserName = config.UserName,
            Password = config.Password,
            DeletePreviousFilesOnPush = config.DeletePreviousFilesOnPush
        }, syncConfig);
    }

    public void SetProxy(IWebProxy proxy)
    {
        _proxy = proxy;
        _webDavAdapter.SetProxy(proxy);
    }

    public void ApplyConfig()
    {
        try
        {
            _webDavAdapter.ApplyConfig();
            ReCreateHttpClient();
            ReConnectSignalR();
            _ = NotifyCapabilitiesOnConfigChangedAsync();
        }
        catch (Exception ex)
        {
            DisconnectSignalR();
            ServerDisconnected?.Invoke(ex);
            _logger.Write("OfficialAdapter", $"Connection failed: {ex.Message}");
        }
    }

    private void ReConnectSignalR()
    {
        DisconnectSignalR();

        HubConnection connection;
        lock (_hubLock)
        {
            if (_disposed || _hubConnection != null)
                return;

            var serverUrl = _officialConfig.RemoteURL.TrimEnd('/');
            var signalRUrl = $"{serverUrl}{SignalRConstants.HubPath}";
            if (string.IsNullOrWhiteSpace(signalRUrl))
                return;
            connection = new HubConnectionBuilder()
                .WithUrl(new Uri(signalRUrl), config =>
                {
                    var authorization = BasicAuthentication.CreateHeader(_officialConfig.UserName, _officialConfig.Password);
                    config.Headers.Add("Authorization", authorization.ToString());
                    config.Proxy = _proxy;
                })
                .Build();
            RegisterHubEvents(connection);
            _hubConnection = connection;
        }

        _ = StartSignalRConnectionAsync(connection);
    }

    private bool IsCurrentConnection(HubConnection connection, bool clearCapabilities = false)
    {
        lock (_hubLock)
        {
            if (_disposed || !ReferenceEquals(connection, _hubConnection))
                return false;
            if (clearCapabilities)
                _capabilitiesTask = null;
            return true;
        }
    }

    private void RegisterHubEvents(HubConnection connection)
    {
        connection.Closed += error =>
        {
            if (IsCurrentConnection(connection, clearCapabilities: true))
                ServerDisconnected?.Invoke(error);
            return Task.CompletedTask;
        };
        connection.On(nameof(ISyncClipboardClient.EncryptionChanged), () =>
        {
            if (IsCurrentConnection(connection))
                InvalidateEncryption();
        });
        var encrypted = _officialConfig.RequireEndToEndEncryption;
        var profileEvent = encrypted
            ? nameof(ISyncClipboardClient.EncryptedProfileChanged) : nameof(ISyncClipboardClient.RemoteProfileChanged);
        var historyEvent = encrypted
            ? nameof(ISyncClipboardClient.EncryptedHistoryChanged) : nameof(ISyncClipboardClient.RemoteHistoryChanged);
        connection.On<ProfileDto>(profileEvent, profile =>
        {
            if (IsCurrentConnection(connection))
                ProfileDtoChanged?.Invoke(profile);
        });
        connection.On<HistoryRecordDto>(historyEvent, record =>
        {
            if (IsCurrentConnection(connection))
                HistoryChanged?.Invoke(record);
        });
    }

    private async Task StartSignalRConnectionAsync(HubConnection connection)
    {
        try
        {
            await connection.StartAsync().ConfigureAwait(false);
            if (IsCurrentConnection(connection, clearCapabilities: true) && connection.State == HubConnectionState.Connected)
                ServerConnected?.Invoke();
        }
        catch (Exception ex)
        {
            if (!IsCurrentConnection(connection))
                return;
            ServerDisconnected?.Invoke(ex);
            await _logger.WriteAsync("OfficialAdapter", $"SignalR连接失败: {ex.Message}");
        }
    }

    private void DisconnectSignalR()
    {
        HubConnection? old;
        lock (_hubLock)
        {
            old = _hubConnection;
            _hubConnection = null;
            _capabilitiesTask = null;
        }

        // Detach synchronously. A configuration change may run on the UI thread under the server factory lock.
        if (old != null)
            _ = DisposeConnectionAsync(old);
    }

    private async Task DisposeConnectionAsync(HubConnection connection)
    {
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Write("OfficialAdapter", $"SignalR关闭失败: {ex.Message}");
        }
    }

    public async Task TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        await TestHistoryConnectionAsync(cancellationToken);
    }

    public async Task<string?> TestConfigurationAsync(CancellationToken cancellationToken = default)
    {
        _webDavAdapter.ApplyConfig();
        ReCreateHttpClient();
        var capabilities = await TestHistoryConnectionAsync(cancellationToken);
        return GetHistoryCapabilityWarning(capabilities)?.Message;
    }

    private async Task<ServerCapabilitiesDto> TestHistoryConnectionAsync(CancellationToken token)
    {
        await _webDavAdapter.TestConnectionAsync(token);
        return await GetCapabilitiesAsync(token);
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        return _webDavAdapter.InitializeAsync(cancellationToken);
    }

    public Task<ProfileDto?> GetProfileAsync(CancellationToken cancellationToken = default)
    {
        return _webDavAdapter.GetProfileAsync(cancellationToken);
    }

    public Task SetProfileAsync(ProfileDto profileDto, CancellationToken cancellationToken = default)
    {
        return _webDavAdapter.SetProfileAsync(profileDto, cancellationToken);
    }

    public Task DownloadFileAsync(string fileName, string localPath, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return _webDavAdapter.DownloadFileAsync(fileName, localPath, progress, cancellationToken);
    }

    public Task UploadFileAsync(string fileName, string localPath, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return _webDavAdapter.UploadFileAsync(fileName, localPath, progress, cancellationToken);
    }

    public Task CleanupTempFilesAsync(CancellationToken cancellationToken = default)
    {
        return _webDavAdapter.CleanupTempFilesAsync(cancellationToken);
    }

    public void Dispose()
    {
        _disposed = true;
        DisconnectSignalR();
        _webDavAdapter.Dispose();
        _httpClient?.Dispose();
    }

    public void StartListening()
    {
        ReConnectSignalR();
    }

    public void StopListening()
    {
        DisconnectSignalR();
    }

    public async Task<DateTimeOffset> GetServerTimeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{_officialConfig.RemoteURL.TrimEnd('/')}/api/time";
            var response = await AwaitResponseAsync(_httpClient.GetAsync(url, cancellationToken));
            response.EnsureSuccessStatusCode();

            var result = await response.Content.ReadFromJsonAsync<DateTimeOffset>(JsonSerializerOptions.Web, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to get server time: {ex.Message}");
            throw;
        }
    }

    internal async Task NotifyCapabilitiesOnConfigChangedAsync()
    {
        if (!_notifyCapabilitiesOnApply || _disposed)
            return;
        _notifyCapabilitiesOnApply = false;
        var client = _httpClient;
        var config = _officialConfig;
        try
        {
            var capabilities = await GetCapabilitiesAsync(CancellationToken.None);
            var warning = GetHistoryCapabilityWarning(capabilities);
            if (warning is null)
                return;

            void NotifyIfCurrent()
            {
                if (!_disposed && ReferenceEquals(client, _httpClient) && Equals(config, _officialConfig))
                    ShowHistoryCapabilityNotification(config, warning.Value.Title, warning.Value.Message);
            }

            if (dispatcher is null)
                NotifyIfCurrent();
            else
                await dispatcher.RunOnMainThreadAsync(NotifyIfCurrent);
        }
        catch (Exception ex)
        {
            _logger.Write("OfficialAdapter", $"Failed to check history capabilities: {ex.Message}");
        }
    }

    private static (string Title, string Message)? GetHistoryCapabilityWarning(ServerCapabilitiesDto capabilities)
    {
        (bool Supported, string Name)[] optionalCapabilities =
        [
            (capabilities.HistoryTags, Strings.HistoryCapabilityTags),
            (capabilities.HistoryTitle, Strings.HistoryCapabilityTitle)
        ];
        var missing = optionalCapabilities.Where(capability => !capability.Supported)
            .Select(capability => capability.Name).ToArray();
        if (missing.Length == 0)
            return null;

        var names = string.Join(Strings.HistoryCapabilitySeparator, missing);
        return (Strings.HistoryCapabilitiesSyncTitle, string.Format(Strings.HistoryCapabilitiesUpgrade, names));
    }

    private void ShowHistoryCapabilityNotification(OfficialConfig config, string title, string message)
    {
        var serverAddress = new Uri(config.RemoteURL).GetComponents(
            UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
        if (runtimeConfig?.GetConfig<HistoryNotificationConfig>().SuppressedTagSyncNotificationServers
            .Contains(serverAddress, StringComparer.Ordinal) is true)
            return;

        ActionButton[] buttons = runtimeConfig is not null && dispatcher is not null
            ? [new(Strings.HistoryTagsDontNotifyServer, () => DelegateExtention.SafeFireAndForget(
                () => dispatcher.RunOnMainThreadAsync(() => IgnoreHistoryCapabilityNotification(serverAddress)), nameof(OfficialAdapter)))]
            : [];
        notifications?.Show(title, message, buttons);
    }

    private void IgnoreHistoryCapabilityNotification(string serverAddress)
    {
        if (runtimeConfig is null)
            return;
        var config = runtimeConfig.GetConfig<HistoryNotificationConfig>();
        if (!config.SuppressedTagSyncNotificationServers.Contains(serverAddress, StringComparer.Ordinal))
            runtimeConfig.SetConfig(config with
            {
                SuppressedTagSyncNotificationServers = [.. config.SuppressedTagSyncNotificationServers, serverAddress]
            });
    }

    private Task<ServerCapabilitiesDto> GetCapabilitiesAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_hubLock)
        {
            if (_capabilitiesTask is null || _capabilitiesTask.IsFaulted || _capabilitiesTask.IsCanceled)
                _capabilitiesTask = CheckHistorySupportAsync(_httpClient, token);
            return _capabilitiesTask.WaitAsync(token);
        }
    }

    internal static async Task<ServerCapabilitiesDto> CheckHistorySupportAsync(HttpClient client, CancellationToken token)
    {
        using var response = await AwaitResponseAsync(client.GetAsync("api/capabilities", token));
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            var version = await ReadVersionAsync(client, token);
            if (!AppVersion.TryParse(version, out var serverVersion) || !AppVersion.TryParse(Env.RequestServerVersion, out var requiredVersion))
                throw new InvalidDataException("Invalid server version response.");
            if (serverVersion < requiredVersion)
                throw new InvalidOperationException($"Server version ({version}) is lower than requested version ({Env.RequestServerVersion}). Please upgrade your server.");
            return new() { HistorySync = true, HistoryTags = false };
        }
        response.EnsureSuccessStatusCode();
        var capabilities = await response.Content.ReadFromJsonAsync<ServerCapabilitiesDto>(JsonSerializerOptions.Web, token)
            ?? throw new InvalidDataException("Invalid server capabilities response.");
        if (!capabilities.HistorySync)
            throw new InvalidOperationException(Strings.HistorySyncUnsupported);
        return capabilities;
    }

    public async Task<bool> SupportsHistoryTagsAsync(CancellationToken cancellationToken = default)
    {
        var capabilities = await GetCapabilitiesAsync(cancellationToken);
        return capabilities.HistoryTags;
    }

    public async Task<bool> SupportsHistoryTitleAsync(CancellationToken cancellationToken = default)
    {
        var capabilities = await GetCapabilitiesAsync(cancellationToken);
        return capabilities.HistoryTitle;
    }

    private static async Task<string> ReadVersionAsync(HttpClient client, CancellationToken token)
    {
        using var response = await AwaitResponseAsync(client.GetAsync("api/version", token));
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(token);
    }

    public async Task<string> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var url = $"{_officialConfig.RemoteURL.TrimEnd('/')}/api/version";
            var response = await AwaitResponseAsync(_httpClient.GetAsync(url, cancellationToken));
            response.EnsureSuccessStatusCode();

            var result = await response.Content.ReadAsStringAsync(cancellationToken);
            return result ?? "Unknown";
        }
        catch (Exception ex)
        {
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to get version: {ex.Message}");
            throw;
        }
    }

    public async Task<IEnumerable<HistoryRecordDto>> GetHistoryAsync(
        int page = 1, DateTimeOffset? before = null, DateTimeOffset? after = null, DateTimeOffset? modifiedAfter = null,
        ProfileTypeFilter types = ProfileTypeFilter.All, string? searchText = null, bool? starred = null,
        bool sortByLastAccessed = false, CancellationToken token = default)
    {
        try
        {
            var url = new Uri(_httpClient.BaseAddress!, "api/history/query");

            using var content = new MultipartFormDataContent
            {
                { new StringContent(page.ToString()), nameof(HistoryQueryDto.Page) },
                { new StringContent(before?.ToString() ?? string.Empty), nameof(HistoryQueryDto.Before) },
                { new StringContent(after?.ToString() ?? string.Empty), nameof(HistoryQueryDto.After) },
                { new StringContent(modifiedAfter?.ToString() ?? string.Empty), nameof(HistoryQueryDto.ModifiedAfter) },
                { new StringContent(types.ToString()), nameof(HistoryQueryDto.Types) },
                { new StringContent(searchText ?? string.Empty), nameof(HistoryQueryDto.SearchText) },
                { new StringContent(starred?.ToString() ?? string.Empty), nameof(HistoryQueryDto.Starred) },
                { new StringContent(sortByLastAccessed.ToString()), nameof(HistoryQueryDto.SortByLastAccessed) }
            };

            using var response = await AwaitResponseAsync(_httpClient.PostAsync(url, content, token));
            response.EnsureSuccessStatusCode();

            using var stream = await response.Content.ReadAsStreamAsync(token);
            var records = await JsonSerializer.DeserializeAsync<List<HistoryRecordDto>>(
                stream, JsonSerializerOptions.Web, token);

            return records ?? [];
        }
        catch (Exception ex)
        {
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to get history: {ex.Message}");
            throw;
        }
    }

    public async Task<HistoryRecordDto?> GetHistoryByProfileIdAsync(string profileId, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = new Uri(_httpClient.BaseAddress!, $"api/history/{HttpUtility.UrlEncode(profileId)}");
            using var response = await AwaitResponseAsync(_httpClient.GetAsync(url, cancellationToken));

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();

            var dto = await response.Content.ReadFromJsonAsync<HistoryRecordDto>(cancellationToken: cancellationToken);
            if (dto is not null && dto.IsDeleted)
            {
                return null;
            }
            return dto;
        }
        catch (Exception ex)
        {
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to get history by profileId {profileId}: {ex.Message}");
            throw;
        }
    }

    public async Task<HistoryRecordUpdateDto?> UpdateHistoryAsync(
        ProfileType type, string hash, HistoryRecordUpdateDto dto, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = new Uri(_httpClient.BaseAddress!, $"api/history/{type}/{hash}");
            using var response = await AwaitResponseAsync(_httpClient.PatchAsJsonAsync(url, dto, cancellationToken));

            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStringAsync(cancellationToken);
                return string.IsNullOrWhiteSpace(content) ? null
                    : JsonSerializer.Deserialize<HistoryRecordUpdateDto>(content, JsonSerializerOptions.Web);
            }
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                var serverDto = await response.Content.ReadFromJsonAsync<HistoryRecordUpdateDto>(cancellationToken: cancellationToken);
                throw new RemoteHistoryConflictException($"History update conflict {type}/{hash}", serverDto);
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new RemoteHistoryNotFoundException($"History record not found {type}/{hash}");
            }

            if (await GetQuotaMessageAsync(response, cancellationToken) is { } message)
                throw new HttpRequestException(message, null, response.StatusCode);
            response.EnsureSuccessStatusCode();
            return null; // unreachable
        }
        catch (Exception ex)
        {
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to update history {type}/{hash}: {ex.Message}");
            throw;
        }
    }

    public async Task<HistoryRecordDto> UploadHistoryAsync(
        HistoryRecordDto dto, FileHashInfo? file, IProgress<HttpDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var url = new Uri(_httpClient.BaseAddress!, $"api/history");
            using var content = new MultipartFormDataContent
            {
                // 添加元数据字段
                { new StringContent(dto.Hash), "hash" },
                { new StringContent(dto.Type.ToString()), "type" },
                { new StringContent(dto.CreateTime.ToString("o")), "createTime" },
                { new StringContent(dto.LastModified.ToString("o")), "lastModified" },
                { new StringContent(dto.LastAccessed.ToString("o")), "lastAccessed" },
                { new StringContent(dto.Starred.ToString()), "starred" },
                { new StringContent(dto.Pinned.ToString()), "pinned" },
                { new StringContent(dto.Version.ToString()), "version" },
                { new StringContent(dto.IsDeleted.ToString()), "isDeleted" },
                { new StringContent(dto.Text), "text" },
                { new StringContent(dto.Size.ToString()), "size" },
                { new StringContent(dto.HasData.ToString()), "hasData" }
            };

            if (dto.Title is not null)
                content.Add(new StringContent(dto.Title), "title");
            if (dto.Tags is not null)
                content.Add(new StringContent(JsonSerializer.Serialize(dto.Tags)), "tags");

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = content,
            };

            // 添加文件字段（如果提供）
            if (file is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(file.Path);
                var normalizedTransferDataHash = Utility.NormalizeSHA256(file.Hash)
                    ?? throw new ArgumentException(
                        "Transfer data hash is required when uploading history data.", nameof(file));
                var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                HttpContent fileContent = progress is null
                    ? new StreamContent(stream)
                    : new ProgressableStreamContent(stream, progress, cancellationToken);
                fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                content.Add(fileContent, "data", Path.GetFileName(file.Path));

                request.Headers.Add(HistoryTransferDataHeaders.TransferDataHash, normalizedTransferDataHash);
            }

            using var response = await AwaitResponseAsync(_httpClient.SendAsync(request, cancellationToken));
            await EnsureHistoryUploadSucceeded(dto, response, cancellationToken);
            return await response.Content.ReadFromJsonAsync<HistoryRecordDto>(cancellationToken: cancellationToken)
                ?? throw new InvalidDataException("History upload response did not contain a record.");
        }
        catch (Exception ex)
        {
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to upload history {dto.Type}/{dto.Hash}: {ex.Message}");
            throw;
        }
    }

    private static async Task<string?> GetQuotaMessageAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.StatusCode != HttpStatusCode.InsufficientStorage)
            return null;

        try
        {
            using var problem = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            if (problem.RootElement.ValueKind != JsonValueKind.Object ||
                !problem.RootElement.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String)
                return null;

            if (code.ValueEquals("user_quota_exceeded"))
                return Strings.UserQuotaExceeded;
            if (code.ValueEquals("history_limit_exceeded"))
                return Strings.HistoryLimitExceeded;
            if (code.ValueEquals("instance_quota_exceeded"))
                return Strings.InstanceQuotaExceeded;
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task EnsureHistoryUploadSucceeded(
        HistoryRecordDto dto, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            HistoryRecordUpdateDto? serverDto = null;
            try
            {
                serverDto = await response.Content.ReadFromJsonAsync<HistoryRecordUpdateDto>(
                    cancellationToken: cancellationToken);
            }
            catch
            {
                // Ignore parse errors and fall back to a conflict without server metadata.
            }
            throw new RemoteHistoryConflictException(
                $"History already exists {dto.Type}/{dto.Hash}",
                serverDto);
        }

        if (await GetQuotaMessageAsync(response, cancellationToken) is { } message)
            throw new RemoteServerException(message);

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            throw new RemoteHistoryDataRejectedException(
                $"History data was rejected for {dto.Type}/{dto.Hash}. Code {response.StatusCode}: {responseBody}");
        }
        throw new RemoteServerException(
            $"Code {response.StatusCode}: {response.ReasonPhrase}. Response body: {responseBody}");
    }

    public async Task<string?> DownloadHistoryDataAsync(
        string profileId, string localPath, IProgress<HttpDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var client = _httpClient;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            // ResponseHeadersRead 模式下，收到响应头后仍需限制正文的读取时间。
            timeout.CancelAfter(client.Timeout);
            var url = $"api/history/{HttpUtility.UrlEncode(profileId)}/data";
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            return await SaveHistoryDataResponseAsync(response, localPath, progress, timeout.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested &&
            (timeout.IsCancellationRequested || ex.InnerException is TimeoutException))
        {
            var message = $"History download timed out after {client.Timeout.TotalSeconds} seconds.";
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to download history data for {profileId}: {message}");
            throw new TimeoutException(message, ex);
        }
        catch (Exception ex)
        {
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to download history data for {profileId}: {ex.Message}");
            throw;
        }
    }

    internal static async Task<string?> SaveHistoryDataResponseAsync(
        HttpResponseMessage response, string localPath, IProgress<HttpDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{localPath}.{Guid.NewGuid():N}.download";
        try
        {
            var expectedTransferDataHash = ReadTransferDataHash(response);
            var directory = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var downloadProgress = new HttpDownloadProgress
            {
                TotalBytesToReceive = (ulong?)response.Content.Headers.ContentLength,
            };
            progress?.Report(downloadProgress);

            using var incrementalHash = expectedTransferDataHash is null
                ? null
                : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using (var fileStream = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, DownloadBufferSize, useAsync: true))
            {
                var buffer = new byte[DownloadBufferSize];
                int bytesRead;
                while ((bytesRead = await responseStream.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    incrementalHash?.AppendData(buffer, 0, bytesRead);
                    downloadProgress.BytesReceived += (ulong)bytesRead;
                    progress?.Report(downloadProgress);
                }
            }

            string? actualTransferDataHash = null;
            if (incrementalHash is not null)
            {
                actualTransferDataHash = Convert.ToHexString(incrementalHash.GetHashAndReset());
                if (!Utility.SHA256Same(actualTransferDataHash, expectedTransferDataHash))
                {
                    throw new RemoteHistoryDataRejectedException(
                        $"Downloaded history data hash mismatch. Expected: {expectedTransferDataHash}, Actual: {actualTransferDataHash}.");
                }
            }

            File.Move(temporaryPath, localPath, overwrite: true);
            downloadProgress.End = true;
            progress?.Report(downloadProgress);
            return actualTransferDataHash;
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch
            { }
        }
    }

    private static string? ReadTransferDataHash(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues(HistoryTransferDataHeaders.TransferDataHash, out var values))
        {
            return null;
        }

        var headerValues = values.ToArray();
        if (headerValues.Length != 1)
        {
            throw new RemoteHistoryDataRejectedException(
                $"{HistoryTransferDataHeaders.TransferDataHash} must contain exactly one value.");
        }

        try
        {
            return Utility.NormalizeSHA256(headerValues[0])
                ?? throw new RemoteHistoryDataRejectedException(
                    $"{HistoryTransferDataHeaders.TransferDataHash} cannot be empty.");
        }
        catch (ArgumentException ex)
        {
            throw new RemoteHistoryDataRejectedException(
                $"{HistoryTransferDataHeaders.TransferDataHash} is not a valid SHA-256 hash: {ex.Message}");
        }
    }

    public async Task SetCurrentProfile(ProfileDto dto, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = new Uri(_httpClient.BaseAddress!, "SyncClipboard.json");
            object payload = _officialConfig.RequireEndToEndEncryption ? new { Type = dto.Type.ToString(), dto.Hash } : dto;
            using var response = await AwaitResponseAsync(
                _httpClient.PutAsJsonAsync(url, payload, JsonSerializerOptions.Web, cancellationToken));

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new RemoteHistoryNotFoundException($"Profile not found in history: {dto.Type}/{dto.Hash}");
            }

            if (await GetQuotaMessageAsync(response, cancellationToken) is { } message)
                throw new HttpRequestException(message, null, response.StatusCode);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to set current profile from history {dto.Type}/{dto.Hash}: {ex.Message}");
            throw;
        }
    }

    public async Task<ProfileDto?> GetCurrentProfileAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var url = new Uri(_httpClient.BaseAddress!, "SyncClipboard.json");
            using var response = await AwaitResponseAsync(_httpClient.GetAsync(url, cancellationToken));

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<ProfileDto>(JsonSerializerOptions.Web, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.Write($"[OFFICIAL_ADAPTER] Failed to get current profile: {ex.Message}");
            throw;
        }
    }

    private static async Task<HttpResponseMessage> AwaitResponseAsync(Task<HttpResponseMessage> request)
    {
        try
        {
            return await request;
        }
        catch (OperationCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            // HttpClient 将超时包装为取消异常，历史同步需要将其作为失败处理。
            throw new TimeoutException(ex.Message, ex);
        }
    }

    internal void ReCreateHttpClient()
    {
        ClearCapabilities();
        lock (_httpClientLock)
        {
            _httpClient.Dispose();

            var transport = new HttpClientHandler { Proxy = _proxy, AllowAutoRedirect = false };
            _httpClient = new HttpClient(new EncryptionHandler(this, transport))
            {
                BaseAddress = new Uri(_officialConfig.RemoteURL.TrimEnd('/') + '/'),
                Timeout = _requestTimeout
            };

            _httpClient.DefaultRequestHeaders.Authorization =
                BasicAuthentication.CreateHeader(_officialConfig.UserName, _officialConfig.Password);
            _httpClient.DefaultRequestHeaders.Add("User-Agent", "SyncClipboard");
        }
    }
}
