using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Utilities;

namespace SyncClipboard.Test.Client.Startup;

[TestClass]
public class LinuxDesktopEntryTests
{
    private static readonly string[] AppImageVariables = ["APPIMAGE", "APPDIR", "ARGV0", "OWD"];

    private string directory = null!;

    [TestInitialize]
    public void Initialize() => directory = Directory.CreateTempSubdirectory("syncclipboard-desktop-entry-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(directory, recursive: true);

    [TestMethod]
    [DoNotParallelize]
    public void RemoveLinuxDesktopEntry_PackagedInstall_RemovesAutostartFile()
    {
        var desktopFile = Path.Combine(directory, $"{Env.LinuxPackageAppId}.desktop");
        var otherFile = Path.Combine(directory, "other.desktop");
        File.WriteAllText(desktopFile, "[Desktop Entry]\nTryExec=/opt/xyz.jericx.desktop.syncclipboard/SyncClipboard.Desktop.Default\n");
        File.WriteAllText(otherFile, "[Desktop Entry]\nName=Other\n");
        var originalValues = AppImageVariables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in AppImageVariables)
                Environment.SetEnvironmentVariable(name, null);

            Assert.IsNull(Env.GetAppImageExecPath());
            DesktopEntryHelper.RemvoeLinuxDesktopEntry(directory);

            Assert.IsFalse(File.Exists(desktopFile));
            Assert.IsTrue(File.Exists(otherFile));
        }
        finally
        {
            foreach (var (name, value) in originalValues)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    [TestMethod]
    public void RemoveLinuxDesktopEntry_MissingFile_DoesNotThrow()
    {
        DesktopEntryHelper.RemvoeLinuxDesktopEntry(directory);

        Assert.IsEmpty(Directory.GetFileSystemEntries(directory));
    }
}
