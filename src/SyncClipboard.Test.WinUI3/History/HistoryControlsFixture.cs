using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Moq;
using SyncClipboard.Core;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Commons.ConfigMigration;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels;
using System.Runtime.CompilerServices;
using AppServices = SyncClipboard.WinUI3.AppServices;

namespace SyncClipboard.Test.WinUI3.History;

internal sealed class HistoryControlsFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("winui-history-controls-");
    private readonly ServiceProvider services;

    public HistoryControlsFixture()
    {
        // Each UI test runs in its own process. Resolve the real view models without starting the app or opening history.db.
        services = AppServices.ConfigureServices(DispatcherQueue.GetForCurrentThread())
            .AddSingleton(sp => new ConfigManager(Path.Combine(directory.FullName, "config.json"),
                sp.GetRequiredService<SyncClipboardConfigUpgrader>()))
            .AddKeyedSingleton(Env.RuntimeConfigName, new ConfigBase(Path.Combine(directory.FullName, Env.RuntimeConfigName)))
            .AddSingleton((HistoryManager)RuntimeHelpers.GetUninitializedObject(typeof(HistoryManager)))
            .AddSingleton(Mock.Of<ILogger>())
            .AddSingleton(Mock.Of<ITrayIcon>())
            .AddSingleton(Mock.Of<IClipboardChangingListener>())
            .AddSingleton(Mock.Of<IForegroundWindowMonitor>())
            .BuildServiceProvider();
        _ = new AppCore(services);
        ViewModel = services.GetRequiredService<HistoryViewModel>();
    }

    public HistoryViewModel ViewModel { get; }

    public void Dispose()
    {
        services.Dispose();
        directory.Delete(recursive: true);
    }
}
