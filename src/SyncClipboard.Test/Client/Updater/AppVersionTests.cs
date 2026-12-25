using SyncClipboard.Core.Utilities.Updater;

namespace SyncClipboard.Test.Client.Updater;

[TestClass]
public class AppVersionTests
{
    [TestMethod]
    [DataRow("99999999999.0.0")]
    [DataRow("1.0.0-beta99999999999")]
    [DataRow("\u0661.\u0662.\u0663")]
    public void TryParse_ReturnsFalseForUnparsableVersionNumbers(string version)
    {
        Assert.IsFalse(AppVersion.TryParse(version, out var appVersion));
        Assert.IsNull(appVersion);
    }

    [TestMethod]
    public void TryParse_ParsesReleaseAndBetaVersions()
    {
        Assert.IsTrue(AppVersion.TryParse("v3.1.0-beta2", out var beta));
        Assert.IsTrue(AppVersion.TryParse("3.1.0", out var release));
        Assert.IsTrue(beta < release);
    }
}
