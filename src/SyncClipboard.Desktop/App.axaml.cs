using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Desktop.Interfaces;
using SyncClipboard.Desktop.Views;
using System;

namespace SyncClipboard.Desktop;

public partial class App : Application
{
    public IServiceProvider Services { get; private set; }
    public new static App Current => (App)Application.Current!;
    public MainWindow MainWindow
    {
        get
        {
            var service = Services.GetRequiredService<IMainWindow>();
            return service is IWindowProvider provider
                ? (MainWindow)provider.GetOrCreateWindow()
                : (MainWindow)service;
        }
    }
    internal IStorageProvider StorageProvider =>
        Services.GetRequiredService<IMainWindow>() is ITopLevelResourceHost host
            ? host.StorageProvider
            : MainWindow.StorageProvider;
    public ConfigManager ConfigManager => Services.GetRequiredService<ConfigManager>();
    public ILogger Logger;
    public IClipboard Clipboard => Services.GetRequiredService<IClipboard>();

    private IClassicDesktopStyleApplicationLifetime _appLife;
    public AppCore AppCore { get; private set; }

#pragma warning disable CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑声明为可以为 null。
    public App()
#pragma warning restore CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑声明为可以为 null。
    {
        Services = AppServices.ConfigureServices().BuildServiceProvider();
        Logger = Services.GetRequiredService<ILogger>();
    }

#pragma warning disable CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑声明为可以为 null。
    public App(ServiceCollection serviceCollection)
#pragma warning restore CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑声明为可以为 null。
    {
        Services = serviceCollection.BuildServiceProvider();
        Logger = Services.GetRequiredService<ILogger>();
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
#if DEBUG
        this.AttachDeveloperTools();
#endif
    }

    public override async void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _appLife = desktop;
        }
        else
        {
#if !DEBUG
            throw new NotImplementedException("Not support this system.");
#endif
        }
        base.OnFrameworkInitializationCompleted();

        var appCore = await AppCore.CreateAsync(Services);
        if (appCore is null)
        {
            _appLife.Shutdown();
            return;
        }
        AppCore = appCore;

        ConfigManager.GetAndListenConfig<ProgramConfig>(config =>
        {
            SetTheme(config.Theme);
        });
        ThemeSetting();
        ActualThemeVariantChanged += (_, _) => ThemeSetting();

        AppCore.Run();
    }

    private void ThemeSetting()
    {
        var theme = ActualThemeVariant;
        if (theme == ThemeVariant.Light)
        {
            Resources["AppLogoSource"] = Resources["AppLogoSourceLight"]!;
        }
        else if (theme == ThemeVariant.Dark)
        {
            Resources["AppLogoSource"] = Resources["AppLogoSourceDark"]!;
        }
    }

    public static void SetTheme(string theme)
    {
        App.Current.RequestedThemeVariant = theme switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }
}
