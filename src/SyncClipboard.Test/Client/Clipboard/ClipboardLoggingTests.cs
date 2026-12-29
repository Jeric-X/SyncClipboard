using Microsoft.Extensions.DependencyInjection;
using Moq;
using NativeNotification.Interface;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.Options;
using SyncClipboard.Core.Utilities;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Shared;

namespace SyncClipboard.Test.Client.Clipboard;

[TestClass]
public class ClipboardLoggingTests
{
    [TestMethod]
    public void SystemSettingsPersistContentLoggingIndependentlyOfDiagnoseMode()
    {
        using var migration = new ConfigurationTestServices();
        using var services = new ServiceCollection().AddSingleton(Mock.Of<ILogger>()).BuildServiceProvider();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "config.json");
            var config = new ConfigManager(path, migration.Upgrader);
            var settings = new SystemSettingViewModel(config, new StaticConfig(Mock.Of<INotificationManager>()), services)
            {
                DiagnoseMode = true
            };
            Assert.IsTrue(settings.HideClipboardContentInLogs);
            Assert.IsFalse(config.GetConfig<ProgramConfig>().LogClipboardContent);

            settings.HideClipboardContentInLogs = false;
            settings.DiagnoseMode = false;
            var saved = new ConfigManager(path, migration.Upgrader).GetConfig<ProgramConfig>();
            Assert.IsTrue(saved.LogClipboardContent);
            Assert.IsFalse(saved.DiagnoseMode);

            settings.HideClipboardContentInLogs = true;
            Assert.IsFalse(config.GetConfig<ProgramConfig>().LogClipboardContent);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, true)]
    public void DefaultAndExcludedLogsContainOnlyMetadata(bool includeContent, bool excludeSync, bool excludeHistory)
    {
        var meta = new ClipboardMetaInfomation
        {
            Text = "private-text",
            Html = "<b>private-html</b>",
            Files = ["private-file"],
            Image = Mock.Of<IClipboardImage>(),
            Owner = new WindowInfo { WindowTitle = "private-title", ProcessName = "private-process", ExecutableName = "private-app" },
            OriginalType = "private-type",
            ExcludeForSync = excludeSync,
            ExcludeForHistory = excludeHistory
        };

        using var logger = new Logger(new LoggerOption { LogClipboardContent = includeContent });
        var log = logger.Redact(meta);

        Assert.DoesNotContain("private", log);
        Assert.DoesNotContain("private", meta.ToString());
        Assert.Contains($"TextLength={meta.Text.Length}", log);
        Assert.Contains($"HtmlLength={meta.Html.Length}", log);
        Assert.Contains("FileCount=1", log);
        Assert.Contains("HasImage=True", log);
    }

    [TestMethod]
    public void ContentLoggingLimitsPreviewsToOneLineAndPreservesTheClipboard()
    {
        string text = "first\r\nsecond" + new string('x', 100) + "tail";
        var meta = new ClipboardMetaInfomation { Text = text, Html = "<p>" + text + "</p>", Files = ["first.txt", "second.txt"] };

        using var logger = new Logger(new LoggerOption { LogClipboardContent = true });
        var log = logger.Redact(meta);

        Assert.Contains("first second", log);
        Assert.Contains("<p>", log);
        Assert.Contains("first.txt", log);
        Assert.DoesNotContain("second.txt", log);
        Assert.DoesNotContain("tail", log);
        Assert.DoesNotContain("\n", log);
        Assert.AreEqual(text, meta.Text);
    }

    [TestMethod]
    public void RedactionPreservesOnlyTheParentInsideAppData()
    {
        var options = new LoggerOption();
        using var logger = new Logger(options);
        var directory = Path.Combine(Env.AppDataDirectory, "file", "history", "item");
        var path = Path.Combine(directory, "private.txt");
        var meta = new ClipboardMetaInfomation { Text = path, Html = $"<a href='{path}'>", Files = [path] };
        var error = new FileNotFoundException($"Cannot open {path}", path);

        var masked = logger.Redact(path);
        Assert.AreEqual(directory, Path.GetDirectoryName(masked));
        Assert.DoesNotContain("private.txt", masked);
        Assert.Contains(masked, logger.Redact(meta));
        Assert.DoesNotContain("private.txt", logger.Redact(meta));
        Assert.DoesNotContain("private.txt", logger.Redact(error));

        options.LogClipboardContent = true;
        Assert.AreEqual(path, logger.Redact(path));
    }

    [TestMethod]
    public void TransferErrorsDoNotRevealArchiveEntriesOrRemotePaths()
    {
        using var logger = new Logger(new LoggerOption());
        var invalidData = new InvalidDataException("Transfer data contains a dot path segment: ../private.txt");
        var invalidEntry = new InvalidOperationException("Transfer data is invalid with entry: /private.txt");
        var remoteError = new RemoteServerException("Upload failed: /server/remote/private.txt");

        Assert.DoesNotContain("private.txt", logger.Redact(invalidData));
        Assert.DoesNotContain("private.txt", logger.Redact(invalidEntry));
        Assert.DoesNotContain("private.txt", logger.Redact(remoteError));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ImageConversionErrorsHidePathsInNestedMessages(bool logClipboardContent)
    {
        using var logger = new Logger(new LoggerOption { LogClipboardContent = logClipboardContent });
        var error = new AggregateException(new Exception("Cannot read /user/private.webp"));

        var message = logger.Redact(error);
        Assert.Contains(nameof(AggregateException), message);
        Assert.DoesNotContain("private.webp", message);
    }

    [TestMethod]
    public void RedactionHidesExternalAndInvalidPathsInFull()
    {
        using var logger = new Logger(new LoggerOption());
        var sibling = Path.Combine(Env.AppDataDirectory + "-other", "personal", "private.txt");
        var escaped = Path.Combine(Env.AppDataDirectory, "..", "personal", "private.txt");

        Assert.AreEqual("[redacted]", logger.Redact(sibling));
        Assert.AreEqual("[redacted]", logger.Redact(escaped));
        Assert.AreEqual("[redacted]", logger.Redact(Path.Combine("personal", "private.txt")));
        Assert.AreEqual("[redacted]", logger.Redact(Path.Combine(Env.AppDataDirectory, "invalid\0path")));
    }
}
