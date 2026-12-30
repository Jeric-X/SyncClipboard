using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Core.Utilities.Runner;

namespace SyncClipboard.Core.RemoteServer;

public sealed class PollingDrivenServer : IRemoteClipboardServer
{
    private readonly ILogger _logger;
    private readonly IStorageBasedServerAdapter _serverAdapter;

    // 轮询相关
    private Profile _lastKnownProfile = new UnknownProfile();
    private readonly SingletonTask _pollingTask = new SingletonTask();
    private bool _isPollingStoppedDueToNetworkIssues = false;

    // Helpers
    private readonly TestAliveHelper _testAliveHelper;
    private readonly StorageBasedServerHelper _storageHelper;
    ServerEncryption? IRemoteClipboardServer.Encryption => _storageHelper.Encryption;

    // 配置
    private SyncConfig _syncConfig = new();

    private event EventHandler<ProfileChangedEventArgs>? RemoteProfileChangedImpl;
    public event EventHandler<ProfileChangedEventArgs>? RemoteProfileChanged
    {
        add
        {
            RemoteProfileChangedImpl += value;
            if (RemoteProfileChangedImpl != null)
            {
                StartPolling(false);
            }
        }
        remove
        {
            RemoteProfileChangedImpl -= value;
            if (RemoteProfileChangedImpl == null)
            {
                StopPolling();
            }
        }
    }

    private event EventHandler<PollStatusEventArgs>? PollStatusEventImpl;
    public event EventHandler<PollStatusEventArgs>? PollStatusEvent
    {
        add => PollStatusEventImpl += value;
        remove => PollStatusEventImpl -= value;
    }

    public PollingDrivenServer(IServiceProvider sp, IStorageBasedServerAdapter serverAdapter)
    {
        _logger = sp.GetRequiredService<ILogger>();
        _serverAdapter = serverAdapter;

        _storageHelper = new StorageBasedServerHelper(sp, serverAdapter);
        _storageHelper.ExceptionOccurred += () => _lastKnownProfile = new UnknownProfile();

        _testAliveHelper = new TestAliveHelper(TestConnectionAsync);
        _testAliveHelper.TestSuccessed += ResumePolling;
    }

    public void OnSyncConfigChanged(SyncConfig syncConfig)
    {
        _syncConfig = syncConfig;
        _serverAdapter.ApplyConfig();
        _storageHelper.InitializeAsync();
        StartTestAliveBackgroudService();
    }

    public Task<Profile> GetProfileAsync(CancellationToken cancellationToken = default)
    {
        return _storageHelper.GetProfileAsync(cancellationToken);
    }

    public Task SetProfileAsync(Profile profile, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return _storageHelper.SetProfileAsync(profile, progress, cancellationToken);
    }

    public Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        return _storageHelper.TestConnectionAsync(cancellationToken);
    }

    public Task DownloadProfileDataAsync(Profile profile, IProgress<HttpDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        return _storageHelper.DownloadProfileDataAsync(profile, progress, cancellationToken);
    }

    public void StartPolling(bool cancelPreviouslyRunning = true)
    {
        _logger.Write("[POLLING] Starting monitoring remote profile changes");
        _ = _pollingTask.Run(RunPollingLoopAsync, cancelPreviouslyRunning);
    }

    private async Task RunPollingLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            var pollingInterval = TimeSpan.FromSeconds(Math.Max(0.5, _syncConfig.IntervalTime));
            var maxRetryCount = _syncConfig.RetryTimes;
            var currentRetryCount = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await CheckRemoteProfileChanges(cancellationToken);
                    currentRetryCount = 0;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex.GetBaseException() is EncryptionSyncException blocked)
                {
                    PollStatusEventImpl?.Invoke(this, new PollStatusEventArgs
                    {
                        Status = PollStatus.EncryptionRequired,
                        Message = blocked.Message,
                        Exception = blocked
                    });
                    // Account changes and unlocking start a new session. The periodic
                    // connection check can also discover changes from other devices.
                    break;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    currentRetryCount++;
                    _logger.Write($"[POLLING] Error in polling loop (attempt {currentRetryCount}/{maxRetryCount}): {ex.Message}");

                    if (currentRetryCount >= maxRetryCount)
                    {
                        _logger.Write($"[POLLING] Max retry count ({maxRetryCount}) exceeded. Stopping polling.");

                        PollStatusEventImpl?.Invoke(this, new PollStatusEventArgs
                        {
                            Status = PollStatus.StoppedDueToNetworkIssues,
                            Message = $"Polling stopped after {maxRetryCount} failed attempts",
                            Exception = ex
                        });
                        _isPollingStoppedDueToNetworkIssues = true;
                        break;
                    }
                }

                await Task.Delay(pollingInterval, cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Write($"[POLLING] Fatal error in polling loop: {ex.Message}");
        }
        finally
        {
            _logger.Write("[POLLING] Polling loop terminated");
        }
    }

    public void StopPolling()
    {
        _pollingTask.Cancel();
        _logger.Write("[POLLING] Stopped monitoring remote profile changes");
    }

    private void StartTestAliveBackgroudService()
    {
        if (isDisposed)
            return;

        _testAliveHelper.Restart();
    }

    private void ResumePolling()
    {
        if (RemoteProfileChangedImpl != null)
        {
            _logger.Write("[TEST_ALIVE] Connection restored, resuming polling");

            if (_isPollingStoppedDueToNetworkIssues)
            {
                _isPollingStoppedDueToNetworkIssues = false;
                PollStatusEventImpl?.Invoke(this, new PollStatusEventArgs
                {
                    Status = PollStatus.Resumed,
                    Message = "Network connection restored, polling resumed"
                });
            }

            StartPolling(false);
        }
    }

    private async Task CheckRemoteProfileChanges(CancellationToken cancellationToken = default)
    {
        var currentProfile = await GetProfileAsync(cancellationToken);

        if (!await Profile.Same(_lastKnownProfile, currentProfile, cancellationToken))
        {
            _lastKnownProfile = currentProfile;

            RemoteProfileChangedImpl?.Invoke(this, new ProfileChangedEventArgs
            {
                NewProfile = currentProfile,
            });

            _logger.Write($"[POLLING] Remote profile changed detected");
        }
    }

    bool isDisposed = false;
    public void Dispose()
    {
        isDisposed = true;
        StopPolling();
        _testAliveHelper.TestSuccessed -= ResumePolling;
        _testAliveHelper.Dispose();
        if (_serverAdapter is IDisposable disposableAdapter)
        {
            disposableAdapter.Dispose();
        }
    }
}