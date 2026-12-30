using SyncClipboard.Desktop.ClipboardAva.Fingerprint;
using System.Runtime.InteropServices;

namespace SyncClipboard.Test.Desktop.Clipboard;

[TestClass]
public class MacOSClipboardFingerprintProviderTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("PlatformMacOS")]
    public async Task RepeatedFingerprintReadsReturnChangeCount()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("Requires macOS.");
            return;
        }

        _ = NativeLibrary.TryLoad("/System/Library/Frameworks/AppKit.framework/AppKit", out _);
        var provider = new MacOSClipboardFingerprintProvider();
        int? previous = null;
        for (var i = 0; i < 10; i++)
        {
            var current = await provider.GetClipboardFingerprint(TestContext.CancellationTokenSource.Token);
            Assert.IsNotNull(current);
            if (previous is not null)
            {
                Assert.IsGreaterThanOrEqualTo(previous.Value, current.Value);
            }
            previous = current;
        }
    }
}
