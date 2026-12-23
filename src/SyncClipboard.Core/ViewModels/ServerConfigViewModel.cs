using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.UserServices.ServerService;
using SyncClipboard.Core.Utilities;

namespace SyncClipboard.Core.ViewModels;

public partial class ServerConfigViewModel : ObservableObject
{
    public static readonly IEnumerable<string> CertificatePemFileTypes = [".pem"];
    public static readonly IEnumerable<string> CertificatePemKeyFileTypes = [".pem"];
    public static readonly IEnumerable<string> CustomConfigurationFileTypes = [".json"];

    private readonly ConfigManager _config;
    private readonly ServerService _service;
    private readonly IMainWindowDialog _dialog;
    private Func<string, Task>? _copy;
    private int _pageRevision;
    private ServerConfig Host => _config.GetConfig<ServerConfig>();

    public ServerConfigViewModel(ConfigManager config, ServerService service, IMainWindowDialog dialog)
    {
        _config = config;
        _service = service;
        _dialog = dialog;
        var savedPort = Host.Port;
        Port = savedPort.ToString();
        _config.ListenConfig<ServerConfig>(value =>
        {
            if (value.Port != savedPort)
            {
                savedPort = value.Port;
                Port = savedPort.ToString();
                PortError = string.Empty;
            }
            OnPropertyChanged(string.Empty);
        });
        _service.Changed += Refresh;
    }

    public bool ServerEnable
    {
        get => Host.SwitchOn;
        set => _config.SetConfig(Host with { SwitchOn = value });
    }

    public bool EnableHttps
    {
        get => Host.EnableHttps;
        set => _config.SetConfig(Host with { EnableHttps = value });
    }

    public string CertificatePemPath
    {
        get => Host.CertificatePemPath;
        set => _config.SetConfig(Host with { CertificatePemPath = value });
    }

    public string CertificatePemKeyPath
    {
        get => Host.CertificatePemKeyPath;
        set => _config.SetConfig(Host with { CertificatePemKeyPath = value });
    }

    public bool EnableCustomConfigurationFile
    {
        get => Host.EnableCustomConfigurationFile;
        set => _config.SetConfig(Host with { EnableCustomConfigurationFile = value });
    }

    public string CustomConfigurationFilePath
    {
        get => Host.CustomConfigurationFilePath;
        set => _config.SetConfig(Host with { CustomConfigurationFilePath = value });
    }

    public bool ShowHttpsConfig => !EnableCustomConfigurationFile;
    public bool ShowHttpsCertConfig => EnableHttps && !EnableCustomConfigurationFile;

    [ObservableProperty]
    private string port;

    [ObservableProperty]
    private string portError = string.Empty;

    public void SavePort()
    {
        if (!ushort.TryParse(Port, out var value) || value == 0)
        {
            PortError = Strings.PortRangeIs;
            return;
        }

        var host = Host;
        if (value != host.Port)
            _config.SetConfig(host with { Port = value });

        Port = Host.Port.ToString();
        PortError = string.Empty;
    }

    public string StatusText => _service.StatusText;
    public bool CanRetry => _service.HasError;
    public bool CanOpenWebUI => _service.WebAddress is not null;
    public string WebDescription => _service.WebAddress?.AbsoluteUri ??
        (_service.Running ? Strings.ServerWebUnavailable : Strings.ServerWebRequiresRunning);

    [RelayCommand]
    private Task Retry() => _service.RestartAsync();

    [RelayCommand]
    private void OpenWebUI()
    {
        if (_service.WebAddress is { } address)
            Sys.OpenWithDefaultApp(address.AbsoluteUri);
    }

    [RelayCommand]
    private static void OpenCustomConfigDescLink() => Sys.OpenWithDefaultApp(Strings.CustomConfigFileLink);

    public string ResetMessage
    {
        get => _service.Running ? field : Strings.ServerWebRequiresRunning;
        private set => SetProperty(ref field, value);
    } = string.Empty;

    private bool CanResetCredentials() => _service.Running;

    [RelayCommand(CanExecute = nameof(CanResetCredentials))]
    private async Task ResetCredentials()
    {
        if (_copy is null || _service.ResetVersion is not { } version)
            return;

        var page = _pageRevision;
        var confirmed = await _dialog.ShowConfirmationAsync(Strings.ServerResetCredentials, Strings.ServerResetConfirm);
        if (!confirmed || page != _pageRevision)
            return;

        CopyMessage = string.Empty;
        var message = await _service.ResetCredentialsAsync(version);
        if (page == _pageRevision && _service.Running)
            ResetMessage = message;
    }

    public bool ShowCredentials => _copy is not null && _service.Credentials.HasValue;
    public string InitialUserName => ShowCredentials ? _service.Credentials!.Value.UserName : string.Empty;
    public string InitialPassword => ShowCredentials ? _service.Credentials!.Value.Password : string.Empty;

    [ObservableProperty]
    private string copyMessage = string.Empty;

    public void PageOpened(Func<string, Task> copy)
    {
        _copy = copy;
        Refresh();
    }

    public void PageClosed()
    {
        if (_copy is null)
            return;

        _pageRevision++;
        _copy = null;
        ResetMessage = string.Empty;
        Dismiss();
    }

    [RelayCommand]
    private void Dismiss() => _service.DismissCredentials();

    [RelayCommand]
    private Task CopyUserName() => CopyAsync(InitialUserName, Strings.ServerUserNameCopied);

    [RelayCommand]
    private Task CopyPassword() => CopyAsync(InitialPassword, Strings.ServerPasswordCopied);

    private async Task CopyAsync(string value, string success)
    {
        if (_copy is not { } copy || value.Length == 0)
            return;

        var userName = InitialUserName;
        try
        {
            await copy(value);
            if (InitialUserName == userName)
                CopyMessage = success;
        }
        catch
        {
            if (InitialUserName == userName)
                CopyMessage = Strings.ServerCopyFailed;
        }
    }

    private void Refresh()
    {
        if (!_service.Running)
            ResetMessage = string.Empty;
        OnPropertyChanged(nameof(ResetMessage));
        ResetCredentialsCommand.NotifyCanExecuteChanged();
        if (!ShowCredentials)
            CopyMessage = string.Empty;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(CanOpenWebUI));
        OnPropertyChanged(nameof(WebDescription));
        OnPropertyChanged(nameof(InitialUserName));
        OnPropertyChanged(nameof(InitialPassword));
        OnPropertyChanged(nameof(ShowCredentials));
    }
}
