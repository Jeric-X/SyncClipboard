using Moq;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.WinUI3.Views;

namespace SyncClipboard.Test.WinUI3.TrayIcon;

[TestClass]
public class TrayIconStartupTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task TemporaryFailure_StopsRetryingOnSuccessAndKeepsWindowHidden()
    {
        int attempts = 0;
        void Create()
        {
            if (++attempts < 3)
                throw new InvalidOperationException("TryCreate failed.");
        }

        await TrayIconImpl.CreateWithRetryAsync(Create, () => Assert.Fail("Unexpected window activation."),
            Mock.Of<ILogger>(), TimeSpan.Zero, TestContext.CancellationTokenSource.Token);

        Assert.AreEqual(3, attempts);
    }

    [TestMethod]
    public async Task PersistentFailure_ShowsMainWindowOnceAfterRetries()
    {
        int attempts = 0;
        int windowsShown = 0;
        void Create()
        {
            attempts++;
            throw new InvalidOperationException("TryCreate failed.");
        }

        await TrayIconImpl.CreateWithRetryAsync(Create, () => windowsShown++,
            Mock.Of<ILogger>(), TimeSpan.Zero, TestContext.CancellationTokenSource.Token);

        Assert.AreEqual(31, attempts);
        Assert.AreEqual(1, windowsShown);
    }

    [TestMethod]
    public async Task ShutdownDuringDelay_StopsRetriesWithoutOpeningWindow()
    {
        using var lifetime = new CancellationTokenSource();
        int attempts = 0;
        void Create()
        {
            attempts++;
            throw new InvalidOperationException("TryCreate failed.");
        }

        var startup = TrayIconImpl.CreateWithRetryAsync(Create, () => Assert.Fail("Unexpected window activation."),
            Mock.Of<ILogger>(), Timeout.InfiniteTimeSpan, lifetime.Token);
        lifetime.Cancel();
        await startup.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);

        Assert.AreEqual(1, attempts);
    }
}
