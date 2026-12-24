using Moq;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Shared.Profiles;

namespace SyncClipboard.Test.Server.History;

[TestClass]
public class ServerUserHistoryDirectoryTests
{
    [TestMethod]
    [DataRow("")]
    [DataRow(".")]
    [DataRow("..")]
    [DataRow("../user")]
    [DataRow(@"..\user")]
    [DataRow("/user")]
    [DataRow("user.")]
    [DataRow("user ")]
    public void HistoryDirectory_RejectsInvalidUserIds(string userId)
    {
        var env = Mock.Of<IProfileEnv>();
        Assert.ThrowsExactly<InvalidDataException>(() => env.GetUserHistoryDir(userId));
    }

    [TestMethod]
    public void HistoryDirectory_RejectsOversizedDirectoryName()
    {
        var env = Mock.Of<IProfileEnv>();
        Assert.ThrowsExactly<InvalidDataException>(() => env.GetUserHistoryDir(new string('a', 256)));
    }

    [TestMethod]
    public void HistoryDirectory_UsesInternalIdUnderPersistentRoot()
    {
        var env = Mock.Of<IProfileEnv>(e => e.GetPersistentDir() == "users");
        Assert.AreEqual(Path.Combine("users", "User-2_OK", "history"), env.GetUserHistoryDir("User-2_OK"));
    }
}
