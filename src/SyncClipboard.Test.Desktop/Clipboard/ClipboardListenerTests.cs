using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Desktop.ClipboardAva;
using SyncClipboard.Desktop.ClipboardAva.ClipboardReader;
using System.Reflection;

namespace SyncClipboard.Test.Desktop.Clipboard;

[TestClass]
[TestCategory("PlatformMacOS")]
public class ClipboardListenerTests
{
    private const string ClipboardText = "same content";
    private readonly Mock<IClipboardReader> _reader = new();
    private readonly List<string> _logs = [];
    private DirectoryInfo _directory = null!;
    private ConfigurationTestServices _migration = null!;
    private ConfigManager _config = null!;
    private ServiceProvider _services = null!;
    private ClipboardListener _listener = null!;
    private int? _currentFingerprint = 1;
    private string? _marker;

    [TestInitialize]
    public void Initialize()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("These tests exercise the macOS clipboard reader.");
            return;
        }

        _migration = new ConfigurationTestServices();
        _directory = Directory.CreateTempSubdirectory("SyncClipboard-listener-");
        _config = (ConfigManager)Activator.CreateInstance(typeof(ConfigManager),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [Path.Combine(_directory.FullName, "config.json"), _migration.Upgrader], null)!;
        _reader.SetupGet(value => value.SourceName).Returns("Avalonia");
        var textFormat = Format.MacText;
        _reader.Setup(value => value.GetFormatsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _marker is null ? [textFormat] : [textFormat, _marker]);
        _reader.Setup(value => value.GetTextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(ClipboardText);
        var logger = new Mock<ILogger>();
        logger.Setup(value => value.WriteAsync(It.IsAny<string>())).Callback<string>(_logs.Add).Returns(Task.CompletedTask);
        _services = new ServiceCollection()
            .AddSingleton(logger.Object)
            .AddSingleton(new ClipboardReaderSelector([_reader.Object], _config))
            .BuildServiceProvider();
        var fingerprint = new Mock<IClipboardFingerprintProvider>();
        fingerprint.Setup(value => value.GetClipboardFingerprint(It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(_currentFingerprint));
        _listener = new ClipboardListener(new ClipboardFactory(_services), fingerprint.Object, logger.Object, _config);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _listener?.Dispose();
        _services?.Dispose();
        _migration?.Dispose();
        _directory?.Delete(true);
    }

    [TestMethod]
    public void RepeatedContentWithNewFingerprintIsReadOnlyOnce()
    {
        VerifyReadCount(useFingerprint: true, expectedReads: 2);
    }

    [TestMethod]
    public void UnavailableFingerprintContinuesReadingClipboard()
    {
        VerifyReadCount(useFingerprint: false, expectedReads: 5);
    }

    private void VerifyReadCount(bool useFingerprint, int expectedReads)
    {
        // 模拟读取均同步完成，确保本次触发结束后才开始下一次。
        _currentFingerprint = useFingerprint ? 1 : null;
        _listener.TriggerClipboardChangedEvent();
        _currentFingerprint = useFingerprint ? 2 : null;
        for (int i = 0; i < 4; i++)
            _listener.TriggerClipboardChangedEvent();

        _reader.Verify(value => value.GetFormatsAsync(It.IsAny<CancellationToken>()), Times.Exactly(expectedReads));
    }

    [TestMethod]
    [DataRow(false, null, false)]
    [DataRow(true, null, true)]
    [DataRow(true, "org.nspasteboard.ConcealedType", false)]
    [DataRow(true, "org.nspasteboard.TransientType", false)]
    public void LogsTextOnlyForNonExcludedItemsInDiagnoseMode(bool diagnoseMode, string? marker, bool expectedText)
    {
        _config.SetConfig(new ProgramConfig { DiagnoseMode = diagnoseMode });
        _marker = marker;

        _listener.TriggerClipboardChangedEvent();

        Assert.AreEqual(expectedText, _logs.Single().Contains(ClipboardText));
    }

    [TestMethod]
    public void DiagnoseModeOmitsTextWhenClipboardChangesBetweenFormatAndContentReads()
    {
        _config.SetConfig(new ProgramConfig { DiagnoseMode = true });
        _reader.Setup(value => value.GetTextAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _currentFingerprint = 2).ReturnsAsync(ClipboardText);

        _listener.TriggerClipboardChangedEvent();

        Assert.DoesNotContain(ClipboardText, _logs.Single());
    }
}
