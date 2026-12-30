using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Encryption;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Core.UserServices;
using SyncClipboard.Core.Utilities.Network;
using System.Collections.ObjectModel;

namespace SyncClipboard.Core.ViewModels;

public partial class SyncSettingViewModel : ObservableObject
{
    #region account management
    private static readonly DisplayedAccountConfig NoAccountOption = new()
    {
        AccountId = string.Empty,
        AccountType = string.Empty,
        DisplayName = Strings.NoAccountSelected,
    };

    [ObservableProperty]
    private DisplayedAccountConfig? selectedAccount;

    [ObservableProperty]
    private bool isLoggedIn = false;

    [ObservableProperty]
    private bool hasMultipleAccounts = false;

    [ObservableProperty]
    private bool showQueryInterval = false;

    [ObservableProperty]
    private string accountAutoSwitchDescription = Strings.Disabled;

    [ObservableProperty]
    private bool accountAutoSwitchEnabled;

    partial void OnAccountAutoSwitchEnabledChanged(bool value)
    {
        var config = _configManager.GetConfig<NetworkAccountSwitchConfig>();
        if (config.Enabled != value)
        {
            _configManager.SetConfig(config with { Enabled = value });
        }
    }

    private bool _isUpdatingSelectedAccount;

    public bool IsNotLoggedIn => !IsLoggedIn;

    public bool HasSelectedAccount => SelectedAccount is not null
        && !string.IsNullOrWhiteSpace(SelectedAccount.AccountId)
        && !string.IsNullOrWhiteSpace(SelectedAccount.AccountType);

    public ObservableCollection<DisplayedAccountConfig> SavedAccounts { get; } = [];

    partial void OnIsLoggedInChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotLoggedIn));
    }

    partial void OnSelectedAccountChanged(DisplayedAccountConfig? value)
    {
        OnPropertyChanged(nameof(HasSelectedAccount));
        OnPropertyChanged(nameof(ShowEncryptionEntry));
        OnPropertyChanged(nameof(ShowStorageMismatch));
        if (_isUpdatingSelectedAccount)
            return;
        if (value != null)
        {
            var accountConfig = new AccountConfig
            {
                AccountId = value.AccountId,
                AccountType = value.AccountType
            };

            _accountManager.SelectAccount(accountConfig, AccountManager.AccountSelectionOrigin.Manual);
            ShowQueryInterval = !accountConfig.IsEmpty() && value.AccountType != OfficialConfig.ConfigTypeName;
        }
        RefreshEncryptionAccount();
    }

    [RelayCommand]
    private void AddAccount()
    {
        _mainVM.NavigateToNextLevel(PageDefinition.AddAccount);
    }

    [RelayCommand]
    private async Task RemoveAccount()
    {
        if (!HasSelectedAccount || SelectedAccount is not { } selectedAccount)
            return;

        var account = new AccountConfig
        {
            AccountId = selectedAccount.AccountId,
            AccountType = selectedAccount.AccountType,
        };
        var affectedRuleCount = _configManager.GetConfig<NetworkAccountSwitchConfig>().Rules
            .Count(rule => rule.TargetAccount == account);
        var message = string.Format(Strings.DeleteAccountConfirmMessage, selectedAccount.DisplayName);
        if (affectedRuleCount > 0)
        {
            message += Environment.NewLine + Environment.NewLine
                + string.Format(Strings.AccountRuleCleanup, affectedRuleCount);
        }

        bool keepLocalKey = false;
        if (_accountManager.MayHaveLocalKey(account))
        {
            message += Environment.NewLine + Environment.NewLine + Strings.DeleteAccountKeyChoice;
            var deleteKey = await _dialog.ShowThreeButtonConfirmationAsync(Strings.ConfirmDelete, message,
                Strings.DeleteAccountWithKey, Strings.DeleteAccountOnly, Strings.Cancel);
            if (deleteKey is null)
                return;
            keepLocalKey = !deleteKey.Value;
        }
        else if (!await _dialog.ShowConfirmationAsync(Strings.ConfirmDelete, message))
        {
            return;
        }

        if (!await _accountManager.RemoveConfigAsync(account.AccountType, account.AccountId, keepLocalKey))
        {
            var failure = string.Format(Strings.DeleteAccountFailed, selectedAccount.DisplayName);
            await _dialog.ShowMessageAsync(Strings.DeleteAccount, failure);
            return;
        }

        // The user may have edited other rules while the system was requesting key access.
        var current = _configManager.GetConfig<NetworkAccountSwitchConfig>();
        var cleanup = NetworkAccountSwitchConfigCleaner.RemoveAccount(current, account);
        if (cleanup.RemovedRuleCount > 0 || cleanup.RemovedDefaultAccount)
            _configManager.SetConfig(cleanup.Config);
    }

    [RelayCommand]
    private void EditAccount()
    {
        if (HasSelectedAccount && SelectedAccount != null)
        {
            var accountConfig = new AccountConfig
            {
                AccountId = SelectedAccount.AccountId,
                AccountType = SelectedAccount.AccountType
            };
            _mainVM.NavigateToNextLevel(PageDefinition.DefaultAddAccount, accountConfig);
        }
    }

    private void OnSavedAccountsChanged(IEnumerable<DisplayedAccountConfig> newAccounts) =>
        _ = _threadDispatcher.RunOnMainThreadAsync(LoadSavedAccounts);

    private void LoadSavedAccounts()
    {
        var actualAccounts = _accountManager.GetSavedAccounts().ToList();
        SavedAccounts.Clear();
        SavedAccounts.Add(NoAccountOption);
        foreach (var account in actualAccounts)
        {
            SavedAccounts.Add(account);
        }

        HasMultipleAccounts = actualAccounts.Count > 1;
        IsLoggedIn = actualAccounts.Count > 0;

        var currentConfig = _configManager.GetConfig<AccountConfig>();
        SetSelectedAccount(currentConfig);
    }

    [RelayCommand]
    private void OpenNetworkAccountSwitch() => _mainVM.NavigateToNextLevel(PageDefinition.NetworkAccountSwitch);

    private void OnNetworkAccountSwitchStatusChanged(object? sender, EventArgs e) =>
        _ = _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            if (_networkAccountSwitchStatusActive)
            {
                AccountAutoSwitchDescription = NetworkAccountSwitchStatusFormatter.Format(_networkAccountSwitchService.Status);
            }
        });

    private void OnNetworkAccountSwitchConfigChanged(NetworkAccountSwitchConfig config) =>
        _ = _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            AccountAutoSwitchEnabled = config.Enabled;
        });

    private void SetSelectedAccount(AccountConfig accountConfig)
    {
        _isUpdatingSelectedAccount = true;
        try
        {
            SelectedAccount = accountConfig.IsEmpty()
                ? NoAccountOption
                : SavedAccounts.FirstOrDefault(a =>
                    a.AccountId == accountConfig.AccountId
                    && a.AccountType == accountConfig.AccountType)
                    ?? NoAccountOption;
            ShowQueryInterval = HasSelectedAccount
                && SelectedAccount.AccountType != OfficialConfig.ConfigTypeName;
            RefreshEncryptionAccount();
        }
        finally
        {
            _isUpdatingSelectedAccount = false;
        }
    }

    private void OnCurrentAccountChanged(AccountConfig accountConfig, object? _)
    {
        _ = _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            if (accountConfig == _configManager.GetConfig<AccountConfig>())
                SetSelectedAccount(accountConfig);
        });
    }

    #endregion

    #region client
    [ObservableProperty]
    private bool syncEnable;
    partial void OnSyncEnableChanged(bool value) => ClientConfig = ClientConfig with { SyncSwitchOn = value };

    [ObservableProperty]
    private uint intervalTime;
    partial void OnIntervalTimeChanged(uint value) => ClientConfig = ClientConfig with { IntervalTime = value };

    [ObservableProperty]
    private uint retryTimes;
    partial void OnRetryTimesChanged(uint value) => ClientConfig = ClientConfig with { RetryTimes = value };

    [ObservableProperty]
    private uint timeOut;
    partial void OnTimeOutChanged(uint value) => ClientConfig = ClientConfig with { TimeOut = value };

    [ObservableProperty]
    private uint maxFileSize;
    partial void OnMaxFileSizeChanged(uint value) => ClientConfig = ClientConfig with { MaxFileByte = value * 1024 * 1024 };

    [ObservableProperty]
    private bool notifyOnDownloaded;
    partial void OnNotifyOnDownloadedChanged(bool value) => ClientConfig = ClientConfig with { NotifyOnDownloaded = value };

    [ObservableProperty]
    private bool notifyOnManualUpload;
    partial void OnNotifyOnManualUploadChanged(bool value) => ClientConfig = ClientConfig with { NotifyOnManualUpload = value };

    [ObservableProperty]
    private bool doNotUploadWhenCut;
    partial void OnDoNotUploadWhenCutChanged(bool value) => ClientConfig = ClientConfig with { DoNotUploadWhenCut = value };

    [ObservableProperty]
    private bool ignoreExcludeForSyncSuggestion;
    partial void OnIgnoreExcludeForSyncSuggestionChanged(bool value) => ClientConfig = ClientConfig with { IgnoreExcludeForSyncSuggestion = value };

    [ObservableProperty]
    private bool notifyFileSyncProgress;
    partial void OnNotifyFileSyncProgressChanged(bool value) => ClientConfig = ClientConfig with { NotifyFileSyncProgress = value };

    [ObservableProperty]
    private bool uploadEnable;
    partial void OnUploadEnableChanged(bool value) => ClientConfig = ClientConfig with { PushSwitchOn = value };

    [ObservableProperty]
    private bool downloadEnable;
    partial void OnDownloadEnableChanged(bool value) => ClientConfig = ClientConfig with { PullSwitchOn = value };

    [ObservableProperty]
    private bool textEnable;
    partial void OnTextEnableChanged(bool value) => ClientConfig = ClientConfig with { EnableUploadText = value };

    [ObservableProperty]
    private bool imageEnable;
    partial void OnImageEnableChanged(bool value) => ClientConfig = ClientConfig with { EnableUploadImage = value };

    [ObservableProperty]
    private bool singleFileEnable;
    partial void OnSingleFileEnableChanged(bool value) => ClientConfig = ClientConfig with { EnableUploadSingleFile = value };

    [ObservableProperty]
    private bool multiFileEnable;
    partial void OnMultiFileEnableChanged(bool value) => ClientConfig = ClientConfig with { EnableUploadMultiFile = value };

    [ObservableProperty]
    private SyncConfig clientConfig;
    partial void OnClientConfigChanged(SyncConfig value)
    {
        IntervalTime = value.IntervalTime;
        RetryTimes = value.RetryTimes;
        SyncEnable = value.SyncSwitchOn;
        TimeOut = value.TimeOut;
        MaxFileSize = value.MaxFileByte / 1024 / 1024;
        NotifyOnDownloaded = value.NotifyOnDownloaded;
        NotifyOnManualUpload = value.NotifyOnManualUpload;
        DoNotUploadWhenCut = value.DoNotUploadWhenCut;
        IgnoreExcludeForSyncSuggestion = value.IgnoreExcludeForSyncSuggestion;
        NotifyFileSyncProgress = value.NotifyFileSyncProgress;
        UploadEnable = value.PushSwitchOn;
        DownloadEnable = value.PullSwitchOn;
        TextEnable = value.EnableUploadText;
        ImageEnable = value.EnableUploadImage;
        SingleFileEnable = value.EnableUploadSingleFile;
        MultiFileEnable = value.EnableUploadMultiFile;
        _configManager.SetConfig(value);
    }

    [RelayCommand]
    private void SetTextSyncFilter() => _mainVM.NavigateToNextLevel(PageDefinition.TextSyncFilterSetting);

    [RelayCommand]
    private void SetFileSyncFilter()
    {
        _mainVM.NavigateToNextLevel(PageDefinition.FileSyncFilterSetting);
    }

    [RelayCommand]
    private void SetClipboardOwnerFilter()
    {
        _mainVM.NavigateToNextLevel(PageDefinition.ClipboardOwnerFilterSetting, ClipboardOwnerFilterConfig.ConfigKey);
    }

    [RelayCommand]
    private void OpenSyncContentControlPage()
    {
        _mainVM.NavigateToNextLevel(PageDefinition.SyncContentControl);
    }

    [RelayCommand]
    private void OpenClipboardAcquisitionRulesPage()
    {
        _mainVM.NavigateToNextLevel(PageDefinition.ClipboardAcquisitionRules);
    }

    #endregion

    private readonly ConfigManager _configManager;
    private readonly MainViewModel _mainVM;
    private readonly AccountManager _accountManager;
    private readonly IMainWindowDialog _dialog;
    private readonly IThreadDispatcher _threadDispatcher;
    private readonly NetworkAccountSwitchService _networkAccountSwitchService;
    private bool _networkAccountSwitchStatusActive;

    public void ActivateNetworkAccountSwitchStatus()
    {
        if (_networkAccountSwitchStatusActive)
            return;
        _networkAccountSwitchStatusActive = true;
        _networkAccountSwitchService.StatusChanged += OnNetworkAccountSwitchStatusChanged;
        AccountAutoSwitchDescription = NetworkAccountSwitchStatusFormatter.Format(_networkAccountSwitchService.Status);
    }

    public void DeactivateNetworkAccountSwitchStatus()
    {
        if (!_networkAccountSwitchStatusActive)
            return;
        _networkAccountSwitchStatusActive = false;
        _networkAccountSwitchService.StatusChanged -= OnNetworkAccountSwitchStatusChanged;
    }

    public SyncSettingViewModel(
        ConfigManager configManager,
        MainViewModel mainViewModel,
        AccountManager accountManager,
        IMainWindowDialog dialog,
        IThreadDispatcher threadDispatcher,
        NetworkAccountSwitchService networkAccountSwitchService,
        EncryptionManager encryptionManager,
        RemoteClipboardServerFactory serverFactory)
        : this(configManager, mainViewModel, accountManager, dialog, threadDispatcher, networkAccountSwitchService,
            encryptionManager, () => serverFactory.Current.Encryption)
    { }

    internal SyncSettingViewModel(ConfigManager configManager, MainViewModel mainViewModel, AccountManager accountManager,
        IMainWindowDialog dialog, IThreadDispatcher threadDispatcher, NetworkAccountSwitchService networkAccountSwitchService,
        EncryptionManager encryptionManager, Func<ServerEncryption?> currentEncryption)
    {
        _configManager = configManager;
        _mainVM = mainViewModel;
        _accountManager = accountManager;
        _dialog = dialog;
        _threadDispatcher = threadDispatcher;
        _networkAccountSwitchService = networkAccountSwitchService;
        _encryptionManager = encryptionManager;
        _currentEncryption = currentEncryption;

        _configManager.ListenConfig<SyncConfig>(config => ClientConfig = config);
        _configManager.ListenConfig<NetworkAccountSwitchConfig>(OnNetworkAccountSwitchConfigChanged);
        _accountManager.SavedAccountsChanged += OnSavedAccountsChanged;
        _accountManager.CurrentAccountChanged += OnCurrentAccountChanged;
        accountAutoSwitchEnabled = _configManager.GetConfig<NetworkAccountSwitchConfig>().Enabled;
        accountAutoSwitchDescription = NetworkAccountSwitchStatusFormatter.Format(_networkAccountSwitchService.Status);

        clientConfig = _configManager.GetConfig<SyncConfig>();
        intervalTime = clientConfig.IntervalTime;
        retryTimes = clientConfig.RetryTimes;
        syncEnable = clientConfig.SyncSwitchOn;
        timeOut = clientConfig.TimeOut;
        maxFileSize = clientConfig.MaxFileByte / 1024 / 1024;
        notifyOnDownloaded = clientConfig.NotifyOnDownloaded;
        notifyOnManualUpload = clientConfig.NotifyOnManualUpload;
        doNotUploadWhenCut = clientConfig.DoNotUploadWhenCut;
        ignoreExcludeForSyncSuggestion = clientConfig.IgnoreExcludeForSyncSuggestion;
        notifyFileSyncProgress = clientConfig.NotifyFileSyncProgress;
        uploadEnable = clientConfig.PushSwitchOn;
        downloadEnable = clientConfig.PullSwitchOn;
        textEnable = clientConfig.EnableUploadText;
        imageEnable = clientConfig.EnableUploadImage;
        singleFileEnable = clientConfig.EnableUploadSingleFile;
        multiFileEnable = clientConfig.EnableUploadMultiFile;

        _encryptionManager.Changed += OnEncryptionChanged;
        LoadSavedAccounts();
    }
}
