using Moq;
using NativeNotification.Interface;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.WinUI3.Views;

namespace SyncClipboard.Test.WinUI3.TrayIcon;

[TestClass]
public class TrayIconStartupTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task TemporaryFailure_StopsRetryingOnSuccessWithoutNotification()
    {
        int attempts = 0;
        void Create()
        {
            if (++attempts < 3)
                throw new InvalidOperationException("TryCreate failed.");
        }

        await TrayIconImpl.CreateWithRetryAsync(Create, Mock.Of<INotificationManager>(MockBehavior.Strict),
            Mock.Of<ILogger>(), (_, _) => Task.CompletedTask, TestContext.CancellationTokenSource.Token);

        Assert.AreEqual(3, attempts);
    }

    [TestMethod]
    public async Task PersistentFailure_NotifiesOnceAfterOneMinute()
    {
        var notifications = new Mock<INotificationManager>();
        var elapsed = TimeSpan.Zero;
        int attempts = 0;
        void Create()
        {
            attempts++;
            throw new InvalidOperationException("TryCreate failed.");
        }

        Task Delay(TimeSpan interval, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            elapsed += interval;
            return Task.CompletedTask;
        }

        await TrayIconImpl.CreateWithRetryAsync(Create, notifications.Object,
            Mock.Of<ILogger>(), Delay, TestContext.CancellationTokenSource.Token);

        Assert.AreEqual(61, attempts);
        Assert.AreEqual(TimeSpan.FromMinutes(1), elapsed);
        notifications.Verify(n => n.Show(Env.SoftName, Strings.TrayIconCreationFailed, null), Times.Once);
        notifications.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task ShutdownDuringDelay_StopsRetriesWithoutNotification()
    {
        using var lifetime = new CancellationTokenSource();
        int attempts = 0;
        void Create()
        {
            attempts++;
            throw new InvalidOperationException("TryCreate failed.");
        }

        var startup = TrayIconImpl.CreateWithRetryAsync(Create, Mock.Of<INotificationManager>(MockBehavior.Strict),
            Mock.Of<ILogger>(), Task.Delay, lifetime.Token);
        lifetime.Cancel();
        await startup.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);

        Assert.AreEqual(1, attempts);
    }
}
