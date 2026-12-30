using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.RemoteServer.Adapter.OfficialServer;
using SyncClipboard.Desktop.Utilities;
using SyncClipboard.Desktop.Views;
using SyncClipboard.Test.Client.Encryption;

namespace SyncClipboard.Test.Desktop.Encryption;

[TestClass]
[DoNotParallelize]
public class EncryptionInputTests
{
    public TestContext TestContext { get; set; } = null!;

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Application>().UseHeadless(new AvaloniaHeadlessPlatformOptions());

    [TestMethod]
    public async Task SyncAccountEntryNavigatesToEncryptionStatusAndKeyManagement()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(EncryptionInputTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            using var fixture = new EncryptionSettingsTests.Fixture(new ThreadDispatcher());
            var settings = fixture.Settings;
            await settings.RefreshEncryptionCommand.ExecuteAsync(null);
            var page = new SyncSettingPage(settings);
            var owner = new Window { Width = 800, Height = 750, Content = page };
            try
            {
                owner.Show();
                Dispatcher.UIThread.RunJobs();
                var entry = page.FindControl<FASettingsExpanderItem>("EncryptionEntry")!;
                var status = page.FindControl<TextBlock>("EncryptionEntryStatus")!;
                Assert.IsTrue(entry.IsEffectivelyVisible);
                Assert.AreEqual(Strings.EndToEndEncryption, entry.Content);
                Assert.AreEqual(Strings.EncryptionNeedsSetup, status.Text);
                await settings.SubmitEncryptionPasswordAsync("first password", "first password", false);
                Assert.IsTrue(entry.IsEffectivelyVisible);
                Assert.AreEqual(Strings.EncryptionActive, status.Text);
                owner.UpdateLayout();
                var point = status.TranslatePoint(new Point(status.Bounds.Width / 2, status.Bounds.Height / 2), owner)!.Value;
                owner.MouseMove(point);
                owner.MouseDown(point, MouseButton.Left);
                owner.MouseUp(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                var destination = fixture.Main.BreadcrumbList.Single();
                Assert.AreEqual(nameof(EncryptionSettingsPage), destination.Name + "Page");
                var detail = new EncryptionSettingsPage(settings);
                owner.Content = detail;
                Dispatcher.UIThread.RunJobs();
                Assert.AreEqual(settings.SelectedAccount!.DisplayName, detail.FindControl<TextBlock>("EncryptionAccount")!.Text);
                Assert.AreEqual(Strings.EncryptionStatusUnlocked, detail.FindControl<TextBlock>("EncryptionHeading")!.Text);
                Assert.AreEqual(Strings.EncryptionUnlocked, detail.FindControl<FASettingsExpander>("EncryptionKey")!.Description);
                Assert.IsTrue(detail.FindControl<FASettingsExpander>("EncryptionServer")!.IsEffectivelyVisible);
                var remove = detail.FindControl<Button>("LockEncryption")!;
                Assert.IsTrue(remove.IsEffectivelyVisible);
                Assert.AreEqual(Strings.EncryptionLock, remove.Content);
                owner.Content = page;
                settings.SelectedAccount = settings.SavedAccounts.Single(a => a.AccountId == "2");
                Assert.IsFalse(entry.IsEffectivelyVisible);
            }
            finally
            {
                owner.Close();
            }
            return true;
        }, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    public async Task PasswordFormShowsLocalErrorsThenOnlyRequestsConfirmationDuringSetup()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(EncryptionInputTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            using var fixture = new EncryptionSettingsTests.Fixture(new ThreadDispatcher());
            var settings = fixture.Settings;
            await settings.RefreshEncryptionCommand.ExecuteAsync(null);
            var page = new EncryptionSettingsPage(settings);
            var owner = new Window { Width = 650, Height = 800, Content = new ScrollViewer { Content = page } };
            try
            {
                owner.Show();
                Dispatcher.UIThread.RunJobs();
                var password = page.FindControl<TextBox>("EncryptionPassword")!;
                var confirm = page.FindControl<TextBox>("EncryptionConfirmation")!;
                var paused = page.FindControl<StackPanel>("EncryptionPaused")!;
                var error = page.FindControl<TextBlock>("EncryptionError")!;
                var submit = page.FindControl<Button>("SubmitEncryption")!;
                Assert.IsTrue(paused.IsEffectivelyVisible);
                Assert.AreEqual(Strings.EncryptionSetPassword, submit.Content);
                password.Text = "correct password";
                confirm.Text = "incorrect";
                submit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Assert.IsTrue(error.IsEffectivelyVisible);
                Assert.AreEqual(Strings.EncryptionPasswordMismatch, error.Text);
                Assert.AreEqual("correct password", password.Text);

                confirm.Text = password.Text;
                submit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                while (settings.IsEncryptionBusy)
                    await Task.Delay(10, TestContext.CancellationTokenSource.Token);
                Assert.IsFalse(paused.IsEffectivelyVisible);
                Assert.IsFalse(error.IsEffectivelyVisible);
                Assert.IsFalse(password.IsEffectivelyVisible);
                Assert.IsTrue(string.IsNullOrEmpty(password.Text) && string.IsNullOrEmpty(confirm.Text));

                await settings.ForgetEncryptionKeyCommand.ExecuteAsync(null);
                Assert.AreEqual(Strings.EncryptionNeedsPassword, settings.EncryptionSettings.EntryStatus);
                Assert.IsTrue(paused.IsEffectivelyVisible);
                Assert.IsTrue(password.IsEffectivelyVisible);
                Assert.IsFalse(confirm.IsEffectivelyVisible);
                Assert.AreEqual(Strings.EncryptionUnlock, submit.Content);
            }
            finally
            {
                owner.Close();
            }
            return true;
        }, TestContext.CancellationTokenSource.Token);
    }

    [TestMethod]
    public async Task SwitchingAccountOrLeavingSettingsClearsBothPasswordsAndRememberChoice()
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(EncryptionInputTests));
        await session.Dispatch(async () =>
        {
            Application.Current!.Styles.Add(new FluentAvaloniaTheme());
            using var fixture = new EncryptionSettingsTests.Fixture(new ThreadDispatcher());
            var settings = fixture.Settings;
            await settings.RefreshEncryptionCommand.ExecuteAsync(null);
            var page = new EncryptionSettingsPage(settings);
            var owner = new Window { Width = 650, Height = 800, Content = new ScrollViewer { Content = page } };
            try
            {
                owner.Show();
                Dispatcher.UIThread.RunJobs();
                var password = page.FindControl<TextBox>("EncryptionPassword")!;
                var confirm = page.FindControl<TextBox>("EncryptionConfirmation")!;
                var remember = page.FindControl<CheckBox>("RememberEncryptionKey")!;
                Assert.IsFalse(remember.IsChecked);
                Assert.IsTrue(password.IsEffectivelyVisible && confirm.IsEffectivelyVisible);
                Assert.AreNotEqual('\0', password.PasswordChar);
                Assert.AreNotEqual('\0', confirm.PasswordChar);
                password.Text = confirm.Text = "first password";
                remember.IsChecked = true;
                settings.SelectedAccount = settings.SavedAccounts.Single(a => a.AccountId == "2");
                Assert.IsTrue(string.IsNullOrEmpty(password.Text));
                Assert.IsTrue(string.IsNullOrEmpty(confirm.Text));
                Assert.IsFalse(remember.IsChecked);
                password.Text = confirm.Text = "second password";
                remember.IsChecked = true;
                var edit = (OfficialConfig)fixture.Accounts.GetConfig(OfficialConfig.ConfigTypeName, "2")!;
                edit.RemoteURL = "https://edited.example.org";
                fixture.Accounts.SetConfig("2", OfficialConfig.ConfigTypeName, edit);
                Assert.IsTrue(string.IsNullOrEmpty(password.Text));
                Assert.IsTrue(string.IsNullOrEmpty(confirm.Text));
                Assert.IsFalse(remember.IsChecked);
                password.Text = confirm.Text = "edited password";
                remember.IsChecked = true;
                owner.Content = null;
                Dispatcher.UIThread.RunJobs();
                Assert.IsTrue(string.IsNullOrEmpty(password.Text));
                Assert.IsTrue(string.IsNullOrEmpty(confirm.Text));
                Assert.IsFalse(remember.IsChecked);
            }
            finally
            {
                owner.Close();
            }
            return true;
        }, TestContext.CancellationTokenSource.Token);
    }
}
