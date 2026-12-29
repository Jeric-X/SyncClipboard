using Microsoft.Extensions.DependencyInjection;
using Moq;
using NativeNotification.Interface;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Models.UserConfigs;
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

        var log = meta.ToLogString(includeContent);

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

        var log = meta.ToLogString(includeContent: true);

        Assert.Contains("first second", log);
        Assert.Contains("<p>", log);
        Assert.Contains("first.txt", log);
        Assert.DoesNotContain("second.txt", log);
        Assert.DoesNotContain("tail", log);
        Assert.DoesNotContain("\n", log);
        Assert.AreEqual(text, meta.Text);
    }
}
