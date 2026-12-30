using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Desktop.ClipboardAva.ClipboardReader;
using SyncClipboard.Desktop.ViewModels;
using System.Collections.Specialized;
using System.Reflection;

namespace SyncClipboard.Test.Desktop.Diagnose;

[TestClass]
public class DiagnoseResourceLifetimeTests
{
    private ConfigurationTestServices _migrationServices = null!;
    private DirectoryInfo _directory = null!;
    private ConfigManager _config = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _migrationServices = new ConfigurationTestServices();
        _directory = Directory.CreateTempSubdirectory("SyncClipboard-diagnose-lifetime-");
        _config = (ConfigManager)Activator.CreateInstance(typeof(ConfigManager),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [Path.Combine(_directory.FullName, "config.json"), _migrationServices.Upgrader], null)!;
    }

    [TestCleanup]
    public void Cleanup()
    {
        _migrationServices.Dispose();
        _directory.Delete(true);
    }

    [TestMethod]
    public async Task DiagnoseViewModelRefreshDisposesReturnedBitmapAndPreservesBorrowedDisposable()
    {
        using var bitmap = new ClipboardBitmapLifetimeTests.TestBitmap();
        var borrowedResource = new Mock<IDisposable>();
        var reader = new Mock<IClipboardReader>();
        reader.SetupGet(value => value.SourceName).Returns("Avalonia");
        reader.Setup(value => value.GetFormatsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(["image/png", "custom/borrowed"]);
        reader.Setup(value => value.GetDataAsync("image/png", It.IsAny<CancellationToken>()))
            .ReturnsAsync(bitmap);
        reader.Setup(value => value.GetDataAsync("custom/borrowed", It.IsAny<CancellationToken>()))
            .ReturnsAsync(borrowedResource.Object);

        var selector = new ClipboardReaderSelector([reader.Object], _config, isLinux: false);
        var listener = new Mock<IClipboardChangingListener>();
        var viewModel = new DiagnoseViewModel(listener.Object, _config, selector);

        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (viewModel.ClipboardTypes.Count == 2)
            {
                completed.TrySetResult();
            }
        }

        viewModel.ClipboardTypes.CollectionChanged += OnCollectionChanged;
        try
        {
            viewModel.Refresh();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);
        }
        finally
        {
            viewModel.ClipboardTypes.CollectionChanged -= OnCollectionChanged;
        }

        Assert.HasCount(2, viewModel.ClipboardTypes);
        Assert.Contains(typeof(ClipboardBitmapLifetimeTests.TestBitmap).FullName!, viewModel.ClipboardTypes[0]);
        Assert.AreEqual(1, bitmap.DisposeCount);
        borrowedResource.Verify(value => value.Dispose(), Times.Never);
    }

    [TestMethod]
    public async Task DiagnoseDetailViewModelDisposesPreviousBitmapOnReinitAndDispose()
    {
        using var firstBitmap = new ClipboardBitmapLifetimeTests.TestBitmap();
        using var secondBitmap = new ClipboardBitmapLifetimeTests.TestBitmap();
        using var thirdBitmap = new ClipboardBitmapLifetimeTests.TestBitmap();
        var reader = new Mock<IClipboardReader>();
        reader.SetupGet(value => value.SourceName).Returns("Avalonia");
        reader.SetupSequence(value => value.GetDataAsync("image/png", It.IsAny<CancellationToken>()))
            .ReturnsAsync(firstBitmap)
            .ReturnsAsync(secondBitmap)
            .ReturnsAsync(thirdBitmap);
        reader.Setup(value => value.GetDataAsync("text/plain", It.IsAny<CancellationToken>()))
            .ReturnsAsync("hello");

        var selector = new ClipboardReaderSelector([reader.Object], _config, isLinux: false);
        using var viewModel = new DiagnoseDetailViewModel(selector);

        await viewModel.Init("image/png");
        Assert.AreSame(firstBitmap, viewModel.Bitmap);
        Assert.AreEqual(0, firstBitmap.DisposeCount);

        await viewModel.Init("image/png");
        Assert.AreSame(secondBitmap, viewModel.Bitmap);
        Assert.AreEqual(1, firstBitmap.DisposeCount);
        Assert.AreEqual(0, secondBitmap.DisposeCount);

        await viewModel.Init("text/plain");
        Assert.IsNull(viewModel.Bitmap);
        Assert.AreEqual(1, secondBitmap.DisposeCount);

        await viewModel.Init("image/png");
        Assert.AreSame(thirdBitmap, viewModel.Bitmap);
        Assert.AreEqual(0, thirdBitmap.DisposeCount);

        viewModel.Dispose();
        Assert.IsNull(viewModel.Bitmap);
        Assert.AreEqual(1, thirdBitmap.DisposeCount);
    }

    [TestMethod]
    public async Task DiagnoseDetailViewModelDisposesLateBitmapWhenDisposedBeforeLoadCompletes()
    {
        using var lateBitmap = new ClipboardBitmapLifetimeTests.TestBitmap();
        var pending = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new Mock<IClipboardReader>();
        reader.SetupGet(value => value.SourceName).Returns("Avalonia");
        reader.Setup(value => value.GetDataAsync("image/png", It.IsAny<CancellationToken>()))
            .Returns(pending.Task);

        var selector = new ClipboardReaderSelector([reader.Object], _config, isLinux: false);
        var viewModel = new DiagnoseDetailViewModel(selector);

        var initTask = viewModel.Init("image/png");
        viewModel.Dispose();
        pending.SetResult(lateBitmap);
        await initTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationTokenSource.Token);

        Assert.IsNull(viewModel.Bitmap);
        Assert.AreEqual(1, lateBitmap.DisposeCount);
    }
}
