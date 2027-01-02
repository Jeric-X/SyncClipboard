using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Core.RemoteServer.Adapter.S3Server;
using SyncClipboard.Core.RemoteServer.Adapter.WebDavServer;
using SyncClipboard.Core.Utilities;

namespace SyncClipboard.Core.ViewModels;

public sealed record EncryptionSettingsState
{
    internal EncryptionState State { get; }
    internal Uri? SettingsUrl { get; }
    public bool IsResettingStorage { get; internal init; }

    internal EncryptionSettingsState(EncryptionState state, Uri? settingsUrl)
    {
        State = state;
        SettingsUrl = settingsUrl;
    }

    public EncryptionStatus Status => State.Status;
    public bool Required => State.Required;
    public bool IsStorage => State.IsStorage;
    public bool ServerEnabled => !IsStorage && State.Mode?.Enabled == true;
    public bool CanEnableStorage => IsStorage && Status == EncryptionStatus.Setup;
    public bool HasStoredKey => State.HasStoredKey;
    public bool HasWebSettings => SettingsUrl != null;
    public bool ConfirmPassword => IsResettingStorage || Status == EncryptionStatus.Setup;
    public bool ShowPassword => Status == EncryptionStatus.Locked || ConfirmPassword;
    public bool CanResetStorage => State.CanResetStorage && !IsResettingStorage;
    public bool ShowPasswordActions => ShowPassword || CanResetStorage;
    public bool CanClearStorage => State.CanClearStorage;
    public bool CanForget => !IsResettingStorage && (Status == EncryptionStatus.Unlocked || HasStoredKey &&
        Status is not (EncryptionStatus.Disconnected or EncryptionStatus.Checking or EncryptionStatus.WaitingForKeychain));
    public bool ShowResetHelp => HasWebSettings && Status == EncryptionStatus.Locked;
    public bool ShowWebSettings => HasWebSettings && (Status is EncryptionStatus.Plain or EncryptionStatus.Unlocked
        or EncryptionStatus.Setup || Status == EncryptionStatus.ModeMismatch && Required
        || State.Issue == EncryptionIssue.InvalidCheck);
    public bool IsActive => Status == EncryptionStatus.Unlocked;
    public bool IsBlocked => Status == EncryptionStatus.Error || State.NeedsAction;
    public string EntryStatus => Status switch
    {
        EncryptionStatus.Unlocked => Strings.EncryptionActive,
        EncryptionStatus.Setup => Strings.EncryptionNeedsSetup,
        EncryptionStatus.Locked => Strings.EncryptionNeedsPassword,
        EncryptionStatus.WaitingForKeychain => EncryptionKeyStoreText.Waiting,
        _ when IsBlocked => Strings.EncryptionPaused,
        _ => Heading
    };
    public string KeyDescription => !IsActive ? Strings.EncryptionKeyNotInUse
        : State.Remembered ? EncryptionKeyStoreText.Remembered : Strings.EncryptionUnlocked;
    public string RememberText { get; } = EncryptionKeyStoreText.Remember;
    public string ForgetText => HasStoredKey ? Strings.EncryptionForget : Strings.EncryptionLock;
    public string SubmitText => IsResettingStorage ? Strings.EncryptionConfirmResetStorage
        : ConfirmPassword ? Strings.EncryptionSetPassword : Strings.EncryptionUnlock;

    public string Heading => Status switch
    {
        _ when IsResettingStorage => Strings.EncryptionResetStorage,
        EncryptionStatus.Checking => Strings.EncryptionChecking,
        EncryptionStatus.Setup => Strings.EncryptionStatusSetup,
        EncryptionStatus.ModeMismatch => IsStorage ? Strings.EncryptionStatusStorageMismatch : Strings.EncryptionStatusMismatch,
        EncryptionStatus.Plain => Strings.EncryptionStatusPlain,
        EncryptionStatus.Locked => Strings.EncryptionStatusLocked,
        EncryptionStatus.Unlocked => Strings.EncryptionStatusUnlocked,
        EncryptionStatus.WaitingForKeychain => EncryptionKeyStoreText.Waiting,
        _ => Strings.EncryptionStatusError
    };

    public string Description => Status switch
    {
        _ when IsResettingStorage => Strings.EncryptionResetStorageHint,
        EncryptionStatus.Checking or EncryptionStatus.Unlocked => string.Empty,
        EncryptionStatus.ModeMismatch when IsStorage => Strings.EncryptionStorageMismatch,
        EncryptionStatus.ModeMismatch => Required ? Strings.EncryptionPlainBlocked : Strings.EncryptionLocalDisabled,
        EncryptionStatus.Plain => IsStorage ? Strings.EncryptionStoragePlain : Strings.EncryptionPlain,
        EncryptionStatus.Setup => IsStorage ? Strings.EncryptionStorageSetup : Strings.EncryptionSetup,
        EncryptionStatus.Locked when HasStoredKey => Strings.EncryptionStoredKeyUnavailable,
        EncryptionStatus.Locked => Strings.EncryptionLocked,
        EncryptionStatus.WaitingForKeychain => EncryptionKeyStoreText.Hint,
        EncryptionStatus.Error when State.Issue == EncryptionIssue.InvalidCheck => Strings.EncryptionInvalidCheck,
        EncryptionStatus.Error when CanResetStorage => Strings.EncryptionStorageConfigError,
        EncryptionStatus.Error => EncryptionSyncException.DescribeFailure(State.Issue),
        _ => Strings.EncryptionDisconnected
    };

    internal string? ValidatePassword(string password, string confirmation)
    {
        if (string.IsNullOrWhiteSpace(password))
            return Strings.EncryptionPasswordRequired;
        if (!ConfirmPassword)
            return null;
        if (password.Length < EncryptionManager.MinimumPasswordLength)
            return Strings.EncryptionPasswordHint;
        return password == confirmation ? null : Strings.EncryptionPasswordMismatch;
    }
}

public partial class SyncSettingViewModel
{
    private readonly EncryptionManager _encryptionManager;
    private readonly Func<ServerEncryption?> _currentEncryption;
    private ServerEncryption ServerEncryption => _currentEncryption()
        ?? throw new InvalidOperationException("Encryption is unavailable for this server.");

    public event Action? ClearEncryptionInput;

    public bool RequireEndToEndEncryption => EncryptionSettings.Required;
    public bool ShowEncryptionEntry => HasSelectedAccount && (EncryptionSettings.ServerEnabled || EncryptionSettings.Required);
    public bool ShowStorageMismatch => HasSelectedAccount && EncryptionSettings.CanClearStorage;
    public string StorageMismatchDescription => HasEncryptionError ? EncryptionError : Strings.EncryptionStorageMismatch;
    public bool ShowEncryptionDetails => HasEncryptionError ||
        EncryptionSettings.Status is not (EncryptionStatus.Checking or EncryptionStatus.Unlocked);
    public string EncryptionRefreshTip => EncryptionFeedback.Length > 0
        ? $"{Strings.Refresh} · {EncryptionFeedback}" : Strings.Refresh;

    [RelayCommand]
    private void OpenEncryptionPage()
    {
        if (ShowEncryptionEntry && IsCurrentAccount())
            _mainVM.NavigateToNextLevel(PageDefinition.EncryptionSettings);
    }

    private void RefreshEncryptionAccount()
    {
        // An account can be edited without changing its ID or display name.
        IsEncryptionIdle = true;
        ClearEncryptionFeedback();
        ClearEncryptionInput?.Invoke();
        var config = HasSelectedAccount && SelectedAccount is { } account
            ? _accountManager.GetConfig(account.AccountType, account.AccountId) as IAdapterConfig : null;
        var web = config is OfficialConfig official ? GetWebSettingsAddress(official.RemoteURL) : null;
        EncryptionSettings = new(SelectedState(config?.RequireEndToEndEncryption == true), web);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshEncryption), nameof(ShowEncryptionProgress), nameof(ShowEncryptionEntry))]
    [NotifyPropertyChangedFor(nameof(ShowEncryptionDetails), nameof(ShowStorageMismatch))]
    private EncryptionSettingsState encryptionSettings = new(new(EncryptionStatus.Disconnected), null);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEncryptionBusy), nameof(CanRefreshEncryption), nameof(ShowEncryptionProgress))]
    private bool isEncryptionIdle = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEncryptionError), nameof(ShowEncryptionDetails), nameof(StorageMismatchDescription))]
    private string encryptionError = string.Empty;

    public bool HasEncryptionError => EncryptionError.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EncryptionRefreshTip))]
    private string encryptionFeedback = string.Empty;

    public bool IsEncryptionBusy => !IsEncryptionIdle;
    public bool CanRefreshEncryption => IsEncryptionIdle && EncryptionSettings.Status != EncryptionStatus.WaitingForKeychain;
    public bool ShowEncryptionProgress => IsEncryptionBusy && EncryptionSettings.Status != EncryptionStatus.WaitingForKeychain;

    internal static Uri? GetWebSettingsAddress(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
            || address.UserInfo.Length != 0)
            return null;
        return new Uri(address.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/settings/account");
    }

    [RelayCommand]
    private void OpenEncryptionSettings()
    {
        if (!IsCurrentAccount() || EncryptionSettings.SettingsUrl is not { } url)
            return;
        try
        {
            Sys.OpenWithDefaultApp(url.AbsoluteUri);
        }
        catch
        {
            EncryptionError = Strings.EncryptionOpenError;
        }
    }

    private EncryptionState SelectedState(bool required)
    {
        var state = _encryptionManager.State;
        if (HasSelectedAccount && SelectedAccount is { } account && state.Matches(account.AccountType, account.AccountId))
            return state.Required == required ? state : state with { Required = required };
        return new(EncryptionStatus.Disconnected, Required: required);
    }

    private EncryptionSettingsState CurrentEncryptionSettings()
    {
        var current = EncryptionSettings;
        var state = SelectedState(current.Required);
        return state == current.State ? current : new(state, current.SettingsUrl);
    }

    private void OnEncryptionChanged() =>
        _ = _threadDispatcher.RunOnMainThreadAsync(() => EncryptionSettings = CurrentEncryptionSettings());

    private void ClearEncryptionFeedback()
    {
        EncryptionError = string.Empty;
        EncryptionFeedback = string.Empty;
    }

    partial void OnEncryptionSettingsChanged(EncryptionSettingsState value)
    {
        ClearEncryptionInput?.Invoke();
        if (IsEncryptionIdle)
            ClearEncryptionFeedback();
    }

    public void CheckEncryptionOnEntry()
    {
        if (HasSelectedAccount && CanRefreshEncryption && _encryptionManager.Status != EncryptionStatus.Checking)
            RefreshEncryptionCommand.Execute(null);
    }

    [RelayCommand]
    private Task RefreshEncryptionAsync() => RunEncryptionActionAsync(async () =>
    {
        await ServerEncryption.RefreshAsync();
        return null;
    }, refresh: true);

    private string? StorageConfirmation(string template)
    {
        if (SelectedAccount is not { } account)
            return null;
        var location = _accountManager.GetConfig(account.AccountType, account.AccountId) switch
        {
            WebDavConfig dav when Uri.TryCreate(dav.RemoteURL, UriKind.Absolute, out var uri) =>
                uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/'),
            S3Config s3 => $"s3://{s3.BucketName}/{s3.ObjectPrefix.Replace('\\', '/').Trim('/')}".TrimEnd('/'),
            _ => null
        };
        return string.IsNullOrEmpty(location) ? null : string.Format(template, account.DisplayName,
            $"{location}/{IEncryptedStorageAdapter.ModePath}");
    }

    [RelayCommand]
    private Task ClearStorageEncryptionAsync() => RunEncryptionActionAsync(
        () => ChangeStorageAsync(null, false), Strings.EncryptionClearStorageError);

    [RelayCommand]
    private void BeginStorageReset()
    {
        if (IsEncryptionIdle && IsCurrentAccount() && EncryptionSettings.CanResetStorage)
            EncryptionSettings = EncryptionSettings with { IsResettingStorage = true };
    }

    [RelayCommand]
    private void CancelStorageReset()
    {
        if (EncryptionSettings.IsResettingStorage)
            EncryptionSettings = EncryptionSettings with { IsResettingStorage = false };
    }

    private async Task<bool> ConfirmAsync(string title, string message, AccountConfig? account) =>
        await _dialog.ShowConfirmationAsync(title, message) && IsCurrentAccount() && account == _encryptionManager.State.Account;

    private async Task<string?> ChangeStorageAsync(string? password, bool remember)
    {
        var reset = password != null;
        var account = EncryptionSettings.State.Account;
        var template = reset ? Strings.EncryptionResetStorageConfirm : Strings.EncryptionClearStorageConfirm;
        var title = reset ? Strings.EncryptionResetStorage : Strings.EncryptionClearStorage;
        if (StorageConfirmation(template) is not { } message)
            return Strings.EncryptionActionError;

        Task<bool> Confirm() => ConfirmAsync(title, message, account);
        var result = password == null
            ? await ServerEncryption.ClearStorageEncryptionAsync(Confirm)
            : await ServerEncryption.ResetStorageEncryptionAsync(password, remember, Confirm);
        if (result == EncryptionChangeResult.Changed && account == _encryptionManager.State.Account)
        {
            CancelStorageReset();
            await ServerEncryption.RefreshAsync();
        }
        return result switch
        {
            EncryptionChangeResult.Changed => reset ? Strings.EncryptionResetStorageChanged : Strings.EncryptionClearStorageChanged,
            EncryptionChangeResult.MissingVersion => reset ? Strings.EncryptionResetStorageNoVersion : Strings.EncryptionClearStorageNoVersion,
            _ => null
        };
    }

    [RelayCommand]
    private Task ForgetEncryptionKeyAsync() => RunEncryptionActionAsync(async () =>
    {
        var settings = EncryptionSettings;
        if (settings.CanForget && (!settings.HasStoredKey ||
            await ConfirmAsync(Strings.EncryptionForget, Strings.EncryptionForgetConfirm, settings.State.Account)))
            await _encryptionManager.LockAsync();
        return null;
    }, Strings.EncryptionForgetFailed);

    // The singleton VM never stores a password in a bindable property or in command state.
    public Task SubmitEncryptionPasswordAsync(string password, string confirmation, bool remember)
    {
        var settings = EncryptionSettings;
        if (!IsEncryptionIdle || !IsCurrentAccount() || !settings.ShowPassword)
            return Task.CompletedTask;
        if (settings.ValidatePassword(password, confirmation) is { } error)
        {
            ClearEncryptionFeedback();
            EncryptionError = error;
            return Task.CompletedTask;
        }

        ClearEncryptionInput?.Invoke();
        if (settings.IsResettingStorage)
            return RunEncryptionActionAsync(() => ChangeStorageAsync(password, remember), Strings.EncryptionResetStorageError);

        return RunEncryptionActionAsync(async () =>
        {
            var result = await ServerEncryption.UnlockAsync(password, remember);
            return result switch
            {
                EncryptionChangeResult.Applied => null,
                EncryptionChangeResult.Changed => Strings.EncryptionSetupConflict,
                _ => Strings.EncryptionStorageError
            };
        }, settings.CanEnableStorage ? Strings.EncryptionStorageError : Strings.EncryptionActionError);
    }

    private bool IsCurrentAccount()
    {
        var current = _configManager.GetConfig<AccountConfig>();
        return HasSelectedAccount && SelectedAccount is { } account
            && current.AccountId == account.AccountId && current.AccountType == account.AccountType;
    }

    private async Task RunEncryptionActionAsync(Func<Task<string?>> action, string? fallback = null, bool refresh = false)
    {
        if (!IsEncryptionIdle || !IsCurrentAccount())
            return;
        IsEncryptionIdle = false;
        ClearEncryptionFeedback();
        var account = _configManager.GetConfig<AccountConfig>();
        var storage = EncryptionSettings.IsStorage;
        string? error = null;
        try
        {
            error = await action();
        }
        catch (Exception ex)
        {
            error = EncryptionSyncException.DescribeAction(ex, storage, fallback ?? Strings.EncryptionActionError);
        }
        finally
        {
            if (account == _configManager.GetConfig<AccountConfig>())
            {
                EncryptionSettings = CurrentEncryptionSettings();
                EncryptionError = error ?? string.Empty;
                if (refresh && error == null && EncryptionSettings.Status is not (EncryptionStatus.Disconnected or EncryptionStatus.Error))
                    EncryptionFeedback = string.Format(Strings.EncryptionRefreshDone, DateTime.Now);
                IsEncryptionIdle = true;
            }
        }
    }
}
