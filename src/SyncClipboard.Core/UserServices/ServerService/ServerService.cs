using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Utilities;
using System.Net;
using ILogger = SyncClipboard.Core.Interfaces.ILogger;

namespace SyncClipboard.Core.UserServices.ServerService;

public class ServerService : Service
{
    public static readonly string SERVICE_NAME = Strings.Server;
    public const string LOG_TAG = "INNERSERVER";

    private readonly ConfigManager _config;
    private readonly IContextMenu _contextMenu;
    private readonly ToggleMenuItem _toggle;
    private readonly ITrayIcon _tray;
    private readonly IThreadDispatcher _dispatcher;
    private readonly ILogger _logger;
    private readonly string _directory;
    private readonly string _webRoot;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private ServerConfig _host = new();
    private bool _diagnose;
    private int _revision;
    internal WebApplication? Application { get; private set; }
    private CancellationTokenRegistration _credentialRegistration;

    internal event Action? Changed;
    internal string StatusText { get; private set; } = Strings.ServerStopped;
    internal bool IsTransitioning { get; private set; }
    internal bool HasError { get; private set; }
    internal bool Running => Application is not null && !Application.Lifetime.ApplicationStopping.IsCancellationRequested;
    internal Uri? WebAddress => Running && File.Exists(Path.Combine(_webRoot, "index.html")) ? LocalAddress(Application!.Urls) : null;
    internal (string UserName, string Password)? Credentials { get; private set; }

    public ServerService(IServiceProvider services)
        : this(services, Env.AppDataDirectory, Path.Combine(AppContext.BaseDirectory, "wwwroot")) { }

    internal ServerService(IServiceProvider services, string directory, string webRoot)
    {
        _directory = directory;
        _webRoot = webRoot;
        _config = services.GetRequiredService<ConfigManager>();
        _contextMenu = services.GetRequiredService<IContextMenu>();
        _tray = services.GetRequiredService<ITrayIcon>();
        _logger = services.GetRequiredService<ILogger>();
        _dispatcher = services.GetRequiredService<IThreadDispatcher>();
        _toggle = new ToggleMenuItem(SERVICE_NAME, false, enabled =>
            _config.SetConfig(_config.GetConfig<ServerConfig>() with { SwitchOn = enabled }));
    }

    protected override void StartService()
    {
        _contextMenu.AddMenuItem(_toggle, SyncService.ContextMenuGroupName);
        _config.ListenConfig<ServerConfig>(_ => Reload());
        _config.ListenConfig<ProgramConfig>(_ => Reload());
        Reload(force: true);
    }

    private void Reload(bool force = false)
    {
        if (!Enabled)
            return;

        var config = _config.GetConfig<ServerConfig>() with { Legacy = null };
        var diagnose = _config.GetConfig<ProgramConfig>().DiagnoseMode;
        if (!force && _host == config && _diagnose == diagnose)
            return;

        _host = config;
        _diagnose = diagnose;
        _toggle.Checked = config.SwitchOn;
        DelegateExtention.SafeFireAndForget(RestartAsync, LOG_TAG);
    }

    internal Task RestartAsync() => _dispatcher.RunOnMainThreadAsync(() => ApplyAsync(++_revision));

    protected override Task StopSerivceAsync() => RestartAsync();

    // Serialize stop/dispose/start and discard queued requests superseded by a newer configuration.
    private async Task ApplyAsync(int revision)
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (revision != _revision)
                return;

            if (Application is { } previous)
            {
                Application = null;
                Report(Strings.ServerStopping, transitioning: true);
                await StopHostAsync(previous);
            }

            if (revision != _revision)
                return;

            if (Enabled && _host.SwitchOn)
                await StartHostAsync(revision);
            else
            {
                if (!Enabled)
                    Credentials = null;
                Report(Strings.ServerStopped);
            }
        }
        catch (Exception ex)
        {
            // Host exceptions can contain custom configuration values. Do not surface raw messages.
            _logger.Write(LOG_TAG, ex.GetType().Name);
            if (revision == _revision)
            {
                var hint = ex.GetBaseException() switch
                {
                    System.Net.Sockets.SocketException or AddressInUseException => Strings.ServerPortError,
                    Microsoft.Data.Sqlite.SqliteException => Strings.ServerDatabaseError,
                    _ => Strings.ServerStartError
                };
                Report(hint, error: true);
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopHostAsync(WebApplication app)
    {
        try
        {
            await app.StopAsync();
        }
        finally
        {
            _credentialRegistration.Dispose();
            _credentialRegistration = default;
            await app.DisposeAsync();
        }
    }

    private async Task StartHostAsync(int revision)
    {
        Report(Strings.ServerStarting, transitioning: true);
        var config = _config.GetConfig<ServerConfig>();
        var options = new ServerPara(config.Port, _directory, config.EnableHttps, config.CertificatePemPath,
            config.CertificatePemKeyPath, config.EnableCustomConfigurationFile, config.CustomConfigurationFilePath, _diagnose);
        EmbeddedServerAccount? account = null;
        WebApplication? app = null;
        try
        {
            app = await Task.Run(() => Web.ConfigureEmbedded(options,
                db => account = EmbeddedServerAccount.Initialize(db, config), _webRoot));
            EmbeddedServerAccount.ClearLegacySettings(_config);
            if (revision != _revision)
                return;

            await app.StartAsync();
            Application = app;
        }
        finally
        {
            // Committing the account and binding the port can succeed independently.
            if (account?.TakeCredentials() is { } generated)
                Credentials = generated;
            if (app is not null && Application != app)
                await StopHostAsync(app);
        }

        if (Credentials.HasValue)
            WatchCredentials(app.Services.GetRequiredService<DatabaseCredentialChecker>());

        Report(Strings.ServerRunning);
        app.Lifetime.ApplicationStopping.Register(() => _ = _dispatcher.RunOnMainThreadAsync(() =>
        {
            if (Application == app)
                Report(Strings.ServerExited, error: true);
        }));
    }

    private void WatchCredentials(DatabaseCredentialChecker checker)
    {
        _credentialRegistration.Dispose();
        var version = checker.CredentialsChanged;
        _credentialRegistration = version.Register(() => _ = _dispatcher.RunOnMainThreadAsync(() =>
        {
            if (_credentialRegistration.Token == version)
                DismissCredentials();
        }));
        if (Credentials is { } pending && (!checker.PasswordChangeRequired || !checker.Check(pending.UserName, pending.Password)))
            Credentials = null;
    }

    // Each host and each credential version have a distinct revocation token.
    internal CancellationToken? ResetVersion => Running
        ? Application!.Services.GetRequiredService<DatabaseCredentialChecker>().CredentialsChanged
        : null;

    internal async Task<string> ResetCredentialsAsync(CancellationToken expectedVersion)
    {
        await _lifecycle.WaitAsync(CancellationToken.None);
        var committed = false;
        try
        {
            if (Application is not { } app || expectedVersion != ResetVersion)
                return Strings.ServerResetChanged;

            var checker = app.Services.GetRequiredService<DatabaseCredentialChecker>();
            Credentials = await Task.Run(() =>
            {
                using var scope = app.Services.CreateScope();
                return checker.ResetOwner(scope.ServiceProvider.GetRequiredService<ServerDbContext>(), expectedVersion);
            });
            committed = true;
            app.Logger.LogInformation("Local server owner credentials reset successfully.");
            WatchCredentials(checker);
            Changed?.Invoke();
            return string.Empty;
        }
        catch (Exception ex)
        {
            Application?.Logger.LogError("Local server owner reset failed ({ExceptionType}).", ex.GetType().Name);
            return committed ? Strings.ServerResetDisplayFailed : Strings.ServerResetFailed;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    internal void DismissCredentials()
    {
        Credentials = null;
        Changed?.Invoke();
    }

    private void Report(string message, bool error = false, bool transitioning = false)
    {
        StatusText = message;
        IsTransitioning = transitioning;
        HasError = error;
        _tray.SetStatusString(SERVICE_NAME, message, error);
        Changed?.Invoke();
    }

    internal static Uri? LocalAddress(IEnumerable<string> addresses)
    {
        foreach (var url in addresses.OrderByDescending(url => url.StartsWith("https:", StringComparison.OrdinalIgnoreCase)))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
                uri.Port <= 0 || uri.UserInfo.Length != 0)
                continue;

            var host = uri.Host;
            if (IPAddress.TryParse(host, out var ip))
            {
                if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
                    host = "localhost";
            }
            else if (!uri.IsLoopback)
                continue;

            return new UriBuilder(uri.Scheme, host, uri.Port, "/settings").Uri;
        }
        return null;
    }
}
