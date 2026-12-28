using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Moq;
using SyncClipboard.Core;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.ViewModels;
using SyncClipboard.Core.ViewModels.Sub;
using SyncClipboard.Shared.Profiles;
using SyncClipboard.Test.WinUI3.App;
using SyncClipboard.WinUI3.Views;
using Windows.Graphics;

namespace SyncClipboard.Test.WinUI3.History;

[TestClass]
[DoNotParallelize]
public class HistoryGalleryTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [TestCategory("PlatformWindows")]
    public async Task GalleryBindsTransferActionsAndDisplaysCurrentMetadata()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("WinUI history controls require Windows.");

        await UITestProcess.RunAsync(RunGalleryAsync, TestContext.CancellationTokenSource.Token);
    }

    private static async Task RunGalleryAsync()
    {
        using var fixture = new HistoryControlsFixture();
        var model = fixture.ViewModel;
        // Attach before constructing the window to keep the browser on in-memory rows.
        model.Filters.SelectedFilter = HistoryFilterType.Image;
        model.Attach(Mock.Of<IHistoryWindow>());
        model.Transfers.EnableSyncHistory = true;
        var record = new HistoryRecordVM(new HistoryRecord
        {
            Type = ProfileType.Image,
            Hash = new string('A', 64),
            Title = "Image",
            Size = 1024,
            Timestamp = DateTime.UtcNow
        });
        var services = AppCore.Current.Services;
        var resources = Application.Current.Resources;
        resources["IconToggleButtonStyle"] = new Style(typeof(ToggleButton));
        foreach (var theme in new[] { "Light", "Dark" })
            resources.ThemeDictionaries[theme] = new ResourceDictionary
            {
                ["TitleBarButtonForegroundColor"] = Microsoft.UI.Colors.Black
            };

        var window = (HistoryWindow)services.GetRequiredService<IHistoryWindow>();
        window.AppWindow.Move(new PointInt32(-32000, -32000));
        // Window-level x:Bind subscriptions start on Activated, even when testing offscreen.
        window.Activate();
        var root = (FrameworkElement)window.Content;
        var list = (ListView)root.FindName("_ListView");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!list.IsLoaded || model.Browser.IsReloading)
            await Task.Delay(10, timeout.Token);
        Assert.IsTrue(model.ShowImageGallery);
        services.GetRequiredService<HistoryRows>().Mutable.Add(record);
        root.UpdateLayout();
        Assert.AreEqual(1, list.Items.Count);
        while (list.ContainerFromIndex(0) is not ListViewItem { IsLoaded: true })
            await Task.Delay(10, timeout.Token);
        var tile = (ListViewItem)list.ContainerFromIndex(0);
        list.SelectedIndex = 0;
        list.UpdateLayout();
        var labels = Descendants<TextBlock>(tile).ToArray();
        var size = labels.Single(label => label.Text == "1 KB");
        var time = labels.Single(label => label.Text == record.RelativeTime);
        Assert.IsTrue(size.TransformToVisual(tile).TransformPoint(default).X
            < time.TransformToVisual(tile).TransformPoint(default).X);
        record.Size = 2048;
        Assert.AreEqual("2 KB", size.Text);
        var upload = Descendants<Button>(tile).Single(button => button.Command == model.Transfers.UploadLocalHistoryCommand);
        Assert.AreSame(record, upload.CommandParameter);
        record.IsUploading = true;
        record.UploadProgress = 42;
        list.UpdateLayout();
        var cancel = Descendants<Button>(tile).Single(button => button.Command == model.Transfers.CancelUploadCommand);
        Assert.AreSame(record, cancel.CommandParameter);
        var ring = (ProgressRing)cancel.Content;
        Assert.IsTrue(ring.IsActive);
        Assert.AreEqual(42d, ring.Value);

        model.Transfers.ActiveCount = 12;
        root.UpdateLayout();
        var badge = Descendants<InfoBadge>(root).Single();
        Assert.AreEqual(12, badge.Value);
        Assert.IsTrue(IsVisible(badge));
        Assert.IsGreaterThan(0, badge.ActualWidth);
        model.Transfers.ActiveCount = 0;
        root.UpdateLayout();
        Assert.IsFalse(IsVisible(badge));
    }

    private static bool IsVisible(UIElement element)
    {
        for (DependencyObject? node = element; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: Visibility.Collapsed })
                return false;
        }
        return true;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var nested in Descendants<T>(child))
                yield return nested;
        }
    }
}
