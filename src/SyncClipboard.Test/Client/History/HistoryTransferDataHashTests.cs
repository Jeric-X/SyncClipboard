using System.Text;
using SyncClipboard.Core.Exceptions;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Shared;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Test.Client.History;

[TestClass]
public class HistoryTransferDataHashTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => _root.Delete(recursive: true);

    [TestMethod]
    public void RemoteHistoryMetadata_DoesNotCreateLocalTransferDataHashBinding()
    {
        var record = new HistoryRecordDto
        {
            Hash = new string('E', 64),
            Type = ProfileType.Group,
            Text = "group",
            Size = 1,
            HasData = true,
        }.ToHistoryRecord();

        Assert.IsNull(record.TransferDataFile);
        Assert.IsNull(record.TransferDataHash);
        Assert.IsFalse(record.IsLocalFileReady);
    }

    [TestMethod]
    public async Task SaveHistoryDataResponse_MatchingHeaderPublishesFileAndReturnsHash()
    {
        var token = TestContext.CancellationTokenSource.Token;
        var bytes = Encoding.UTF8.GetBytes("downloaded history data");
        var transferDataHash = await Utility.CalculateSHA256(bytes, token);
        using var response = CreateTransferDataResponse(bytes, transferDataHash);
        var localPath = Path.Combine(_root.FullName, "download", "data.bin");

        var actualHash = await OfficialAdapter.SaveHistoryDataResponseAsync(response, localPath, progress: null, token);

        Assert.AreEqual(transferDataHash, actualHash);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(localPath, token));
    }

    [TestMethod]
    public async Task SaveHistoryDataResponse_MismatchedHeaderDoesNotReplaceExistingFile()
    {
        var token = TestContext.CancellationTokenSource.Token;
        var localPath = Path.Combine(_root.FullName, "data.bin");
        await File.WriteAllTextAsync(localPath, "existing", token);
        using var response = CreateTransferDataResponse(Encoding.UTF8.GetBytes("rejected"), new string('A', 64));

        await Assert.ThrowsExactlyAsync<RemoteHistoryDataRejectedException>(
            () => OfficialAdapter.SaveHistoryDataResponseAsync(response, localPath, progress: null, token));

        Assert.AreEqual("existing", await File.ReadAllTextAsync(localPath, token));
        Assert.AreEqual(0, Directory.GetFiles(_root.FullName, "*.download").Length);
    }

    private static HttpResponseMessage CreateTransferDataResponse(byte[] bytes, string transferDataHash)
    {
        var response = new HttpResponseMessage
        {
            Content = new ByteArrayContent(bytes),
        };
        response.Headers.Add(HistoryTransferDataHeaders.TransferDataHash, transferDataHash);
        return response;
    }
}
