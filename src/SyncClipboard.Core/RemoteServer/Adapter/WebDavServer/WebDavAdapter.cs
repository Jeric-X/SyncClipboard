using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.Utilities.Web;
using System.Net;

namespace SyncClipboard.Core.RemoteServer.Adapter.WebDavServer;

public sealed class WebDavAdapter : IServerAdapter<WebDavConfig>, IEncryptedStorageAdapter, IDisposable
{
    #region constants
    private const string RemoteProfilePath = "SyncClipboard.json";
    private const string RemoteFileFolder = "file";
    #endregion

    private WebDav _webDav;
    private readonly ILogger _logger;
    private readonly IAppConfig _appConfig;

    private IWebProxy _proxy = new WebProxy();

    private WebDavConfig _webDavConfig;
    private SyncConfig? _syncConfig;

    public WebDavAdapter(ILogger logger, IAppConfig appConfig)
    {
        _logger = logger;
        _appConfig = appConfig;

        _webDavConfig = new WebDavConfig(); // 默认配置，将通过SetConfig更新
        _syncConfig = new SyncConfig(); // 默认SyncConfig，将通过SetConfig更新
        _webDav = CreateWebDavInstance();
    }

    public void SetConfig(WebDavConfig config, SyncConfig syncConfig)
    {
        _webDavConfig = config;
        _syncConfig = syncConfig;
    }

    public void SetProxy(IWebProxy proxy)
    {
        _proxy = proxy;
        _webDav.SetProxy(proxy); // 透传给当前 WebDav 实例（如果 HttpClient 已懒加载会立即重建）
    }

    public void ApplyConfig()
    {
        _webDav?.Dispose();
        _webDav = CreateWebDavInstance();
    }

    private WebDav CreateWebDavInstance()
    {
        var credential = new WebDavCredential
        {
            Username = _webDavConfig.UserName,
            Password = _webDavConfig.Password,
            Url = _webDavConfig.RemoteURL
        };

        var timeout = _syncConfig?.TimeOut != 0 ? _syncConfig?.TimeOut ?? 100u : 100u; // 默认100秒
        var trustInsecureCertificate = _syncConfig?.IgnoreCertificateErrors ?? false;
        var webDav = new WebDav(credential, _appConfig, trustInsecureCertificate, _logger) { Timeout = timeout };
        webDav.SetProxy(_proxy);
        return webDav;
    }

    public Task TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        return _webDav.Test(cancellationToken);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _webDav.CreateDirectory(RemoteFileFolder, cancellationToken);
    }

    bool IEncryptionTarget.RequireEndToEndEncryption => _webDavConfig.RequireEndToEndEncryption;

    async Task<(string? Json, string? Version)> IEncryptedStorageAdapter.ReadStateJsonAsync(CancellationToken token)
    {
        try
        {
            return await _webDav.GetTextWithVersion(IEncryptedStorageAdapter.ModePath, token);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return (null, null);
        }
    }

    Task<bool> IEncryptedStorageAdapter.CreateStateAsync(EncryptedState state, CancellationToken token) =>
        _webDav.PutJsonIfAbsent(IEncryptedStorageAdapter.ModePath, state, token);

    Task<bool> IEncryptedStorageAdapter.ReplaceStateAsync(EncryptedState state, string version, CancellationToken token) =>
        _webDav.PutJsonIfVersion(IEncryptedStorageAdapter.ModePath, state, version, token);

    Task<bool> IEncryptedStorageAdapter.DeleteStateAsync(string version, CancellationToken token) =>
        IEncryptedStorageAdapter.StrongETag(version) is { } tag
            ? _webDav.DeleteIfVersion(IEncryptedStorageAdapter.ModePath, tag, token)
            : Task.FromResult(false);

    Task IEncryptedStorageAdapter.DeleteUnusedFileAsync(string name, CancellationToken token)
    {
        return _webDavConfig.DeletePreviousFilesOnPush
            ? _webDav.Delete(BuildRemoteFilePath(name), token)
            : Task.CompletedTask;
    }

    public async Task<ProfileDto?> GetProfileAsync(CancellationToken cancellationToken = default)
    {
        var profileDto = await _webDav.GetJson<ProfileDto>(RemoteProfilePath, cancellationToken);
        return profileDto;
    }

    public async Task<StorageProfileSnapshot?> GetProfileSnapshotAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var (profileDto, version) = await _webDav.GetJsonWithVersion<ProfileDto>(RemoteProfilePath, cancellationToken);
            return new StorageProfileSnapshot(profileDto ?? throw new InvalidDataException("Empty profile."), version);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task SetProfileAsync(ProfileDto profileDto, CancellationToken cancellationToken = default)
    {
        profileDto.SyncedAt ??= DateTimeOffset.Now;
        await _webDav.PutJson(RemoteProfilePath, profileDto, cancellationToken);
    }

    public Task<bool> TrySetProfileAsync(
        ProfileDto profileDto,
        string? expectedVersion,
        CancellationToken cancellationToken = default)
    {
        profileDto.SyncedAt ??= DateTimeOffset.Now;
        return _webDav.PutJsonIfVersion(
            RemoteProfilePath,
            profileDto,
            expectedVersion,
            cancellationToken);
    }

    public async Task UploadFileAsync(string fileName, string localPath, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var remotePath = BuildRemoteFilePath(fileName);
        await _webDav.PutFile(remotePath, localPath, progress, cancellationToken);
        _logger.Write("[WEBDAV] Upload completed.");
    }

    public async Task DownloadFileAsync(string fileName, string localPath, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var remotePath = BuildRemoteFilePath(fileName);

        var directory = Path.GetDirectoryName(localPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await _webDav.GetFile(remotePath, localPath, progress, cancellationToken);
        _logger.Write($"[WEBDAV] Downloaded {_logger.Redact(localPath)}");
    }

    private static string BuildRemoteFilePath(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            throw new ArgumentException("fileName cannot be null or empty", nameof(fileName));
        }

        var encodedFileName = Uri.EscapeDataString(fileName);
        return $"{RemoteFileFolder}/{encodedFileName}";
    }

    public async Task CleanupTempFilesAsync(CancellationToken token = default)
    {
        if (!_webDavConfig.DeletePreviousFilesOnPush)
        {
            return;
        }

        if (_webDavConfig.PreciseDelete)
        {
            await CleanupTempFilesPreciselyAsync(token);
        }
        else
        {
            try
            {
                await _webDav.DirectoryDelete(RemoteFileFolder, token);
            }
            catch when (token.IsCancellationRequested == false)
            {
                // 如果目录不存在，直接忽略
            }

            if (!await _webDav.DirectoryExist(RemoteFileFolder, token))
            {
                await _webDav.CreateDirectory(RemoteFileFolder, token);
            }
        }
    }

    private async Task CleanupTempFilesPreciselyAsync(CancellationToken token = default)
    {
        if (!await _webDav.DirectoryExist(RemoteFileFolder, token))
        {
            await _webDav.CreateDirectory(RemoteFileFolder, token);
            return;
        }

        var subList = await _webDav.GetFolderSubList(RemoteFileFolder, token);
        foreach (var node in subList)
        {
            token.ThrowIfCancellationRequested();
            if (node.IsFolder)
            {
                try
                {
                    await _webDav.DirectoryDelete(node.FullPath, token);
                }
                catch when (token.IsCancellationRequested == false)
                {
                    // 忽略删除失败的情况
                }
            }
            else
            {
                try
                {
                    await _webDav.Delete(node.FullPath, token);
                }
                catch when (token.IsCancellationRequested == false)
                {
                    // 忽略删除失败的情况
                }
            }
        }
    }

    public void Dispose()
    {
        _webDav?.Dispose();
    }
}
