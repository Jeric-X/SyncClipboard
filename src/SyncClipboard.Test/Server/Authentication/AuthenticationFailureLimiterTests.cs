using SyncClipboard.Server.Core.CredentialChecker;
using System.Net;

namespace SyncClipboard.Test.Server.Authentication;

[TestClass]
public class AuthenticationFailureLimiterTests
{
    private const string Owner = "default_user";
    private const string Other = "other";
    private static readonly IPAddress Source = IPAddress.Loopback;
    private static readonly IPAddress Second = IPAddress.IPv6Loopback;
    private readonly Clock _clock = new();
    private readonly AuthenticationFailureLimiter _limiter;

    public TestContext TestContext { get; set; } = null!;

    public AuthenticationFailureLimiterTests()
    {
        _limiter = new(_clock);
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(int seconds) => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(seconds).Ticks);
    }

    private void Fail(IPAddress? source, int count, string? userId = Owner)
    {
        for (var i = 0; i < count; i++)
        {
            var (verified, retryAfter) = _limiter.Verify(source, userId,
                () => userId is null ? throw new AssertFailedException() : false);
            Assert.IsFalse(verified);
            Assert.AreEqual(TimeSpan.Zero, retryAfter);
        }
    }

    private void FailAcrossSources(int count, string userId = Owner)
    {
        for (var i = 0; i < count; i++)
            Fail(IPAddress.Parse($"192.0.2.{i + 1}"), 1, userId);
    }

    private void AssertBlocked(IPAddress? source, string userId, int seconds)
    {
        var (verified, retryAfter) = _limiter.Verify(source, userId,
            () => throw new AssertFailedException("Password was checked"));
        Assert.IsNull(verified);
        Assert.AreEqual(TimeSpan.FromSeconds(seconds), retryAfter);
    }

    [TestMethod]
    public void UnknownLogin_CountsOnlyAgainstSource_AndShortWindowSlides()
    {
        Fail(Source, 1, null);
        _clock.Advance(1);
        Fail(Source, 118, null);
        _clock.Advance(59);
        Fail(Source, 1, null);
        Assert.AreEqual(TimeSpan.Zero, _limiter.GetRetryAfter(Source));
        Fail(Source, 1, null);
        AssertBlocked(Source, Owner, 60);
        _clock.Advance(59);
        AssertBlocked(Source, Other, 1);
        _clock.Advance(1);
        FailAcrossSources(99);
        Assert.IsTrue(_limiter.Verify(Source, Owner, () => true).Verified);
    }

    [TestMethod]
    public void RepeatedBursts_ReachLongIpThreshold_AndReblockOnNextFailure()
    {
        for (var i = 0; i < 2; i++)
        {
            Fail(Source, 120, null);
            AssertBlocked(Source, Owner, 60);
            _clock.Advance(61);
        }

        Fail(Source, 59, null);
        Assert.IsTrue(_limiter.Verify(Source, Other, () => true).Verified);
        Fail(Source, 1);
        AssertBlocked(Source, Other, 60);
        _clock.Advance(59);
        AssertBlocked(Source, Owner, 1);
        _clock.Advance(1);
        Fail(Source, 1);
        AssertBlocked(Source, Other, 60);
    }

    [TestMethod]
    public void LongIpWindow_DropsOnlyFailuresAtOrBeforeCutoff()
    {
        Fail(Source, 1, null);
        _clock.Advance(1);
        Fail(Source, 119, null);
        _clock.Advance(61);
        Fail(Source, 120, null);
        _clock.Advance(538);
        Fail(Source, 60, null);
        Assert.AreEqual(TimeSpan.Zero, _limiter.GetRetryAfter(Source));
        Fail(Source, 1, null);
        AssertBlocked(Source, Owner, 60);
    }

    [TestMethod]
    public void Account_ExpiryAllowsRetry_AndNextFailureReblocksUntilOldFailuresSlideOut()
    {
        FailAcrossSources(99);
        _clock.Advance(30);
        Fail(Source, 1);
        AssertBlocked(Second, Owner, 60);
        _clock.Advance(59);
        AssertBlocked(Second, Owner, 1);
        Assert.IsTrue(_limiter.Verify(Second, Other, () => true).Verified);
        _clock.Advance(1);
        Assert.IsTrue(_limiter.Verify(Second, Owner, () => true).Verified);
        Fail(Second, 1);
        AssertBlocked(Source, Owner, 60);
        _clock.Advance(509);
        Fail(Second, 1);
        AssertBlocked(Second, Owner, 60);
    }

    [TestMethod]
    public void AccountWindow_AtTenMinutes_DropsOldFailuresAndIgnoresRejectedAttempts()
    {
        FailAcrossSources(2);
        _clock.Advance(1);
        FailAcrossSources(98);
        _clock.Advance(30);
        AssertBlocked(Second, Owner, 30);
        _clock.Advance(569);
        Fail(Second, 1);
        Assert.AreEqual(TimeSpan.Zero, _limiter.GetRetryAfter(Second, Owner));
        Fail(Second, 1);
        AssertBlocked(Second, Owner, 60);
    }

    [TestMethod]
    public void ValidLogin_CannotClearSourceFailuresAgainstAnotherAccount()
    {
        Fail(Source, 99, Owner);
        Assert.IsTrue(_limiter.Verify(Source, Other, () => true).Verified);
        Fail(Source, 1, Owner);
        AssertBlocked(Second, Owner, 60);
        Fail(Source, 19, null);
        Assert.IsTrue(_limiter.Verify(Source, Other, () => true).Verified);
        Fail(Source, 1, null);
        AssertBlocked(Source, Other, 60);
        Assert.IsTrue(_limiter.Verify(Second, Other, () => true).Verified);
    }

    [TestMethod]
    public void OverlappingBans_UseLongestKnownDelay_AndExpireIndependently()
    {
        Fail(Source, 25, Owner);
        Fail(Source, 95, Other);
        _clock.Advance(30);
        FailAcrossSources(75);
        Assert.AreEqual(TimeSpan.FromSeconds(30), _limiter.GetRetryAfter(Source));
        AssertBlocked(Source, Owner, 60);
        _clock.Advance(30);
        AssertBlocked(Source, Owner, 30);
        Assert.IsTrue(_limiter.Verify(Source, Other, () => true).Verified);
    }

    [TestMethod]
    public void AllTrackedSourcesBanned_NewSourcesShareLimitUntilCapacityReturns()
    {
        for (var i = 0; i < 16_384; i++)
        {
            var ip = new IPAddress([10, 0, (byte)(i >> 8), (byte)i]);
            for (var attempt = 0; attempt < 120; attempt++)
                _limiter.Verify(ip, null, () => throw new AssertFailedException());
        }

        _clock.Advance(10);
        Fail(Source, 119, null);
        Fail(Second, 1, null);
        AssertBlocked(Source, Owner, 60);
        AssertBlocked(IPAddress.Parse("10.0.0.1"), Owner, 50);
        _clock.Advance(50);
        AssertBlocked(Second, Owner, 10);
        Assert.IsTrue(_limiter.Verify(IPAddress.Parse("10.0.0.1"), Owner, () => true).Verified);
        _clock.Advance(10);
        Fail(Source, 119, null);
        Fail(Second, 1, null);
        Assert.AreEqual(TimeSpan.Zero, _limiter.GetRetryAfter(Source));
        Fail(Source, 1, null);
        AssertBlocked(Source, Owner, 60);
        Assert.AreEqual(TimeSpan.Zero, _limiter.GetRetryAfter(Second));
    }

    [TestMethod]
    public void NoAddress_SharesOneBucketWithinInstance_AndRestartStartsEmpty()
    {
        Fail(null, 120, null);
        FailAcrossSources(100);
        AssertBlocked(null, Other, 60);
        AssertBlocked(Source, Owner, 60);
        Assert.IsTrue(_limiter.Verify(Source, Other, () => true).Verified);
        var restarted = new AuthenticationFailureLimiter(_clock);
        Assert.IsTrue(restarted.Verify(null, Owner, () => true).Verified);
    }

    [TestMethod]
    public void PasswordChangeOrReset_ClearsOnlyTargetAccount_PreservingIpBansAndCounts()
    {
        Fail(Source, 120, null);
        Fail(Second, 119, null);
        FailAcrossSources(100);
        FailAcrossSources(100, Other);
        _limiter.ClearAfterPasswordChange(Owner);
        AssertBlocked(Source, Owner, 60);
        Assert.IsTrue(_limiter.Verify(Second, Owner, () => true).Verified);
        AssertBlocked(Second, Other, 60);
        Fail(Second, 1);
        AssertBlocked(Second, Owner, 60);
        Assert.AreEqual(TimeSpan.Zero, _limiter.GetRetryAfter(null, Owner));
    }

    [TestMethod]
    public void CommittedPasswordChange_DiscardsInFlightResultsFromOldPassword()
    {
        FailAcrossSources(99);
        var (verified, retryAfter) = _limiter.Verify(Source, Owner, () =>
        {
            _limiter.ClearAfterPasswordChange(Owner);
            return false;
        });
        Assert.IsNull(verified);
        Assert.AreEqual(TimeSpan.Zero, retryAfter);
        FailAcrossSources(99);
        Assert.AreEqual(TimeSpan.Zero, _limiter.GetRetryAfter(Source, Owner));
    }

    [TestMethod]
    public void InvalidatedVerification_DoesNotCountAsFailure()
    {
        Fail(Source, 99);
        Assert.IsNull(_limiter.Verify(Source, Owner, () => null).Verified);
        Fail(Source, 1);
        AssertBlocked(Second, Owner, 60);
    }

    [TestMethod]
    public void ConcurrentFailures_ReachBothThresholdsExactlyOnce()
    {
        Fail(Source, 20, null);
        Fail(Source, 90);
        var calls = 0;
        Parallel.For(0, 10, _ => _limiter.Verify(Source, Owner, () =>
        {
            Interlocked.Increment(ref calls);
            return false;
        }));
        Assert.AreEqual(10, calls);
        AssertBlocked(Source, Other, 60);
        AssertBlocked(Second, Owner, 60);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InFlightResult_DoesNotCancelOrExtendAnExistingBan(bool success)
    {
        var token = TestContext.CancellationTokenSource.Token;
        using var finish = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Task.Run(() => _limiter.Verify(Source, Owner, () =>
        {
            started.SetResult();
            Assert.IsTrue(finish.Wait(TimeSpan.FromSeconds(10), token));
            return success;
        }), token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        Fail(Source, 120, null);
        _clock.Advance(30);
        finish.Set();
        Assert.AreEqual(success, (await pending).Verified);
        AssertBlocked(Source, Owner, 30);
        _clock.Advance(30);
        Fail(Source, 119, null);
        if (success)
            Fail(Source, 1, null);
        AssertBlocked(Source, Other, 60);
    }
}
