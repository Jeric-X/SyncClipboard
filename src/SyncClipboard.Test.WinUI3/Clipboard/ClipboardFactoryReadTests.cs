using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Clipboard;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Commons.ConfigMigration;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.WinUI3.ClipboardWinUI;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace SyncClipboard.Test.WinUI3.Clipboard;

[TestClass]
public class ClipboardFactoryReadTests
{
    private DirectoryInfo? _directory;
    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => _directory?.Delete(recursive: true);

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task DownloadSnapshot_AcceptsEmptyClipboardWithoutWaitingForAnotherCopy()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinRT clipboard formats require Windows.");

        using var services = CreateServices();
        var factory = new ClipboardFactory(services, DelayedText());
        var token = TestContext.CancellationTokenSource.Token;

        var snapshot = await factory.CreateProfileFromLocal(token, waitForFormats: false);
        var next = await factory.CreateProfileFromLocal(token, waitForFormats: false);

        Assert.IsInstanceOfType<TextProfile>(snapshot);
        Assert.AreEqual(string.Empty, snapshot.DisplayText);
        Assert.AreEqual("next copy", next.DisplayText);
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CopyRead_WaitsForDelayedText(bool fromNotification)
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinRT clipboard formats require Windows.");

        using var services = CreateServices();
        var factory = new ClipboardFactory(services, DelayedText());
        var token = TestContext.CancellationTokenSource.Token;

        var meta = fromNotification
            ? await factory.GetMetaInfomation(new ClipboardChangeTokenSource().NotifyChange(), token)
            : await factory.GetMetaInfomation(token);

        Assert.AreEqual("next copy", meta?.Text);
    }

    private static Func<DataPackageView> DelayedText()
    {
        var empty = new DataPackage().GetView();
        var text = new DataPackage();
        text.SetText("next copy");
        var views = new Queue<DataPackageView>([empty, text.GetView()]);
        return views.Dequeue;
    }

    [TestMethod]
    [TestCategory("PlatformWindows")]
    [DataRow(false, false, false, false)]
    [DataRow(true, false, false, false)]
    [DataRow(false, true, false, true)]
    [DataRow(true, true, false, true)]
    [DataRow(false, true, true, false)]
    public async Task CopyRead_LogsTextOnlyWhenEnabledAndNotExcluded(
        bool diagnoseMode, bool logContent, bool excluded, bool expectLogged)
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinRT clipboard formats require Windows.");

        using var services = CreateServices();
        var config = new ProgramConfig { DiagnoseMode = diagnoseMode, LogClipboardContent = logContent };
        services.GetRequiredService<ConfigManager>().SetConfig(config);

        const string text = "clipboard-privacy-test";
        using var marker = new InMemoryRandomAccessStream();
        var package = new DataPackage();
        package.SetText(text);
        if (excluded)
            package.SetData("ExcludeClipboardContentFromMonitorProcessing", marker);
        var factory = new ClipboardFactory(services, package.GetView);

        var meta = await factory.GetMetaInfomation(TestContext.CancellationTokenSource.Token);

        Assert.AreEqual(text, meta.Text);
        Assert.AreEqual(excluded, meta.ExcludeForSync == true);
        var logger = Mock.Get(services.GetRequiredService<ILogger>());
        var messages = logger.Invocations.SelectMany(call => call.Arguments).OfType<string>();
        Assert.AreEqual(expectLogged, messages.Any(message => message.Contains(text)));
    }

    private ServiceProvider CreateServices()
    {
        _directory = Directory.CreateTempSubdirectory("winui-clipboard-");
        var config = new ConfigManager(Path.Combine(_directory.FullName, "config.json"), new SyncClipboardConfigUpgrader([]));
        var dispatcher = new Mock<IThreadDispatcher>();
        dispatcher.Setup(d => d.RunOnMainThreadAsync(It.IsAny<Func<Task<ClipboardMetaInfomation?>>>()))
            .Returns<Func<Task<ClipboardMetaInfomation?>>>(action => action());
        return new ServiceCollection()
            .AddSingleton(config)
            .AddSingleton(Mock.Of<ILogger>())
            .AddSingleton(dispatcher.Object)
            .BuildServiceProvider();
    }

    [TestMethod]
    public async Task RpcFailureWithNewNotification_SkipsOldRead()
    {
        var logger = new Mock<ILogger>(MockBehavior.Strict);
        using var services = new ServiceCollection()
            .AddSingleton(logger.Object)
            .AddSingleton(Mock.Of<IThreadDispatcher>())
            .BuildServiceProvider();
        var factory = new ClipboardFactory(services);
        var changes = new ClipboardChangeTokenSource();
        var changeToken = changes.NotifyChange();
        int attempts = 0;
        var shouldContinue = await factory.ReadFormatWithRetryAsync((_, _, _) =>
        {
            attempts++;
            changes.NotifyChange();
            throw new COMException("Source unavailable", unchecked((int)0x800706BA));
        }, null!, new ClipboardMetaInfomation(), changeToken, TestContext.CancellationTokenSource.Token);

        Assert.IsFalse(shouldContinue);
        Assert.AreEqual(1, attempts);
        logger.VerifyNoOtherCalls();
    }
}
