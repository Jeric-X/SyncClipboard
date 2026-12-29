using Microsoft.Extensions.DependencyInjection;
using Moq;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.Keyboard;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.Test.Client.History;

[TestClass]
public class HistoryShortcutSettingTests
{
    private string directory = null!;
    private ConfigManager config = null!;
    private ConfigurationTestServices configurationServices = null!;
    private ServiceProvider services = null!;
    private RemoteClipboardServerFactory factory = null!;
    private HistorySettingViewModel mainSettings = null!;
    private HistoryShortcutSettingsViewModel viewModel = null!;
    private Mock<IMainWindowDialog> dialog = null!;

    [TestInitialize]
    public void Initialize()
    {
        directory = Path.Combine(Path.GetTempPath(), $"HistoryShortcutSettings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        configurationServices = new ConfigurationTestServices();
        config = new ConfigManager(Path.Combine(directory, "SyncClipboard.json"), configurationServices.Upgrader);
        services = new ServiceCollection()
            .AddSingleton(config)
            .AddSingleton(Mock.Of<ILogger>())
            .AddSingleton<AccountManager>()
            .BuildServiceProvider();
        factory = new RemoteClipboardServerFactory(services);
        dialog = new Mock<IMainWindowDialog>();
        viewModel = new HistoryShortcutSettingsViewModel(config, dialog.Object);
        // Clearing history is outside these settings tests, so no history database is required.
        mainSettings = new HistorySettingViewModel(config, null!, Mock.Of<IMainWindowDialog>(), factory,
            Mock.Of<IHistoryExportDialog>(), Mock.Of<IHistoryImportDialog>());
    }

    [TestCleanup]
    public void Cleanup()
    {
        viewModel.Dispose();
        factory.Dispose();
        services.Dispose();
        configurationServices.Dispose();
        Directory.Delete(directory, true);
    }

    [TestMethod]
    public async Task ClosingHistoryWindowStopsUpdatesAndCancelsPendingReset()
    {
        config.SetConfig(new HistoryShortcutConfig { Shortcuts = { [HistoryShortcutAction.Search] = new Hotkey(Key.F3) } });
        var oldRow = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Search);
        var confirmation = new TaskCompletionSource<bool>();
        dialog.Setup(owner => owner.ShowConfirmationAsync(Strings.ResetAllHistoryKeyboardShortcuts,
            Strings.ResetAllHistoryKeyboardShortcutsConfirmMessage)).Returns(confirmation.Task);

        var reset = viewModel.ResetHistoryShortcutsCommand.ExecuteAsync(null);
        viewModel.Dispose();
        viewModel = new HistoryShortcutSettingsViewModel(config, Mock.Of<IMainWindowDialog>());
        var newRow = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Search);
        Assert.AreEqual(new Hotkey(Key.F3), newRow.Hotkey);
        viewModel.BeginEditShortcut(newRow);
        viewModel.EditingShortcut = new Hotkey(Key.F4);
        viewModel.SaveShortcutCommand.Execute(null);
        confirmation.SetResult(true);
        await reset;

        Assert.AreEqual(new Hotkey(Key.F3), oldRow.Hotkey);
        Assert.AreEqual(new Hotkey(Key.F4), newRow.Hotkey);
        Assert.AreEqual(HistoryShortcutAction.Search, config.GetConfig<HistoryShortcutConfig>().Match(new Hotkey(Key.F4)));
    }

    [TestMethod]
    public async Task EditingPrefixRefreshesMainSettingsHintAndPreservesQuickAction()
    {
        mainSettings.QuickAction = mainSettings.QuickActions.Single(action => action.Key == HistoryQuickAction.Copy);
        var originalHint = mainSettings.QuickActionDescription;
        var prefix = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.QuickActionPrefix);
        viewModel.BeginEditShortcut(prefix);
        viewModel.EditingShortcut = Hotkey.Nothing;
        viewModel.SaveShortcutCommand.Execute(null);

        Assert.AreEqual(Strings.HistoryQuickActionWithoutPrefixDescription, mainSettings.QuickActionDescription);
        await viewModel.ResetShortcutCommand.ExecuteAsync(prefix);
        Assert.AreEqual(originalHint, mainSettings.QuickActionDescription);
        Assert.AreEqual(HistoryQuickAction.Copy, config.GetConfig<HistoryShortcutConfig>().QuickAction);
    }

    [TestMethod]
    [DataRow(HistoryShortcutAction.Search)]
    [DataRow(HistoryShortcutAction.EditTitle)]
    public void SaveShortcut_UpdatesDisplayedBindingAndRuntimeConfiguration(HistoryShortcutAction action)
    {
        var setting = viewModel.ShortcutSettings.Single(row => row.Action == action);
        viewModel.BeginEditShortcut(setting);
        viewModel.EditingShortcut = new Hotkey(Key.F3);
        Assert.IsTrue(viewModel.SaveShortcutCommand.CanExecute(null));
        viewModel.SaveShortcutCommand.Execute(null);
        Assert.AreEqual(new Hotkey(Key.F3), setting.Hotkey);
        Assert.AreEqual(action, config.GetConfig<HistoryShortcutConfig>().Match(new Hotkey(Key.F3)));
        Assert.IsNull(config.GetConfig<HistoryShortcutConfig>().Match(HistoryShortcutConfig.GetDefault(action)));
    }

    [TestMethod]
    public async Task ZoomPrefixCanShareModifiersWithQuickActionsAndBeClearedAndReset()
    {
        var modifiers = new Hotkey(Key.Alt, Key.Shift);
        config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts = { [HistoryShortcutAction.QuickActionPrefix] = modifiers }
        });
        var row = viewModel.ShortcutSettings.Single(item => item.Action == HistoryShortcutAction.ZoomPrefix);
        viewModel.BeginEditShortcut(row);
        Assert.AreEqual(new Hotkey(Key.Ctrl), viewModel.EditingShortcut);
        viewModel.EditingShortcut = new Hotkey(Key.Alt, Key.F4);
        Assert.IsFalse(viewModel.SaveShortcutCommand.CanExecute(null));
        Assert.AreEqual(Strings.HistoryShortcutPrefixModifiersOnly, viewModel.ShortcutErrorMessage);

        viewModel.EditingShortcut = modifiers;
        Assert.IsTrue(viewModel.SaveShortcutCommand.CanExecute(null));
        viewModel.SaveShortcutCommand.Execute(null);
        config.Reload();
        var saved = config.GetConfig<HistoryShortcutConfig>();
        Assert.AreEqual(modifiers, row.Hotkey);
        Assert.AreEqual(modifiers, saved.GetShortcut(HistoryShortcutAction.ZoomPrefix));
        Assert.AreEqual(HistoryShortcutAction.ZoomIn, saved.Match(new Hotkey(Key.Alt, Key.Shift, Key.Equal)));
        Assert.AreEqual(HistoryShortcutAction.ZoomOut, saved.Match(new Hotkey(Key.Alt, Key.Shift, Key.Subtract)));
        Assert.IsNull(saved.Match(new Hotkey(Key.Alt, Key.Equal)));

        viewModel.BeginEditShortcut(row);
        viewModel.EditingShortcut = Hotkey.Nothing;
        viewModel.SaveShortcutCommand.Execute(null);
        Assert.AreEqual(Hotkey.Nothing, row.Hotkey);
        Assert.IsNull(config.GetConfig<HistoryShortcutConfig>().Match(new Hotkey(Key.Alt, Key.Shift, Key.Subtract)));

        await viewModel.ResetShortcutCommand.ExecuteAsync(row);
        Assert.AreEqual(new Hotkey(Key.Ctrl), row.Hotkey);
        var reset = config.GetConfig<HistoryShortcutConfig>();
        Assert.AreEqual(HistoryShortcutAction.ZoomIn, reset.Match(new Hotkey(Key.Ctrl, Key.Add)));
        Assert.AreEqual(HistoryShortcutAction.ZoomOut, reset.Match(new Hotkey(Key.Ctrl, Key.Minus)));
        Assert.AreEqual(modifiers, reset.GetShortcut(HistoryShortcutAction.QuickActionPrefix));
    }

    [TestMethod]
    public async Task TitleShortcut_CanBeClearedPersistedAndResetWithoutChangingOtherBindings()
    {
        var title = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.EditTitle);
        Assert.AreEqual(Strings.HistoryEditTitle, title.Name);
        Assert.AreEqual(new Hotkey(Key.F2), title.Hotkey);
        viewModel.BeginEditShortcut(title);
        viewModel.EditingShortcut = new Hotkey(Key.Ctrl, Key.T);
        Assert.IsFalse(viewModel.SaveShortcutCommand.CanExecute(null));
        viewModel.EditingShortcut = Hotkey.Nothing;
        viewModel.SaveShortcutCommand.Execute(null);

        var reloaded = new ConfigManager(Path.Combine(directory, "SyncClipboard.json"), configurationServices.Upgrader)
            .GetConfig<HistoryShortcutConfig>();
        Assert.IsNull(reloaded.Match(new Hotkey(Key.F2)));
        Assert.AreEqual(HistoryShortcutAction.EditTags, reloaded.Match(new Hotkey(Key.Ctrl, Key.T)));

        await viewModel.ResetShortcutCommand.ExecuteAsync(title);
        Assert.AreEqual(HistoryShortcutAction.EditTitle, config.GetConfig<HistoryShortcutConfig>().Match(new Hotkey(Key.F2)));
        Assert.IsFalse(title.IsModified);
    }

    [TestMethod]
    public void SaveShortcut_RejectsReservedAndConflictingBindings()
    {
        var setting = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Search);
        viewModel.BeginEditShortcut(setting);
        foreach (var hotkey in new[] { new Hotkey(Key.Esc), new Hotkey(Key.Ctrl, Key.W), new Hotkey(Key.Enter) })
        {
            viewModel.EditingShortcut = hotkey;
            Assert.IsTrue(viewModel.ShortcutHasError);
            Assert.IsFalse(viewModel.SaveShortcutCommand.CanExecute(null));
            viewModel.SaveShortcutCommand.Execute(null);
            Assert.AreEqual(new Hotkey(Key.Ctrl, Key.F), setting.Hotkey);
        }
    }

    [TestMethod]
    public void SaveShortcut_RejectsSingleInputCharacterAndAcceptsModifiedCharacter()
    {
        var setting = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Search);
        viewModel.BeginEditShortcut(setting);
        foreach (var key in new[] { Key.A, Key._1, Key.Semicolon, Key.NumPad5 })
        {
            viewModel.EditingShortcut = new Hotkey(key);
            Assert.IsTrue(viewModel.ShortcutHasError);
            Assert.IsFalse(viewModel.SaveShortcutCommand.CanExecute(null));
            viewModel.SaveShortcutCommand.Execute(null);
            Assert.AreEqual(new Hotkey(Key.Ctrl, Key.F), setting.Hotkey);
        }

        viewModel.EditingShortcut = new Hotkey(Key.Ctrl, Key.A);
        Assert.IsFalse(viewModel.ShortcutHasError);
        Assert.IsTrue(viewModel.SaveShortcutCommand.CanExecute(null));
        viewModel.SaveShortcutCommand.Execute(null);
        Assert.AreEqual(new Hotkey(Key.Ctrl, Key.A), setting.Hotkey);
    }

    [TestMethod]
    public void ValidationMessage_ShowsOnlyCurrentErrorAndClearsForValidInput()
    {
        var setting = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Search);
        viewModel.BeginEditShortcut(setting);
        var messages = new List<string>();
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.ShortcutErrorMessage))
                messages.Add(viewModel.ShortcutErrorMessage);
        };
        var invalidInputs = new (Hotkey Hotkey, string Message)[]
        {
            (new(Key.Ctrl, Key.W), string.Format(Strings.HistoryShortcutReserved, "Ctrl+W")),
            (new(Key.A), string.Format(Strings.HistoryShortcutInputCharacter, "A")),
            (new(Key.Ctrl), Strings.HistoryShortcutModifierOnly),
            (new(Key.Ctrl, Key.C, Key.V), Strings.HistoryShortcutMultipleMainKeys),
            (new(Key.Enter), string.Format(Strings.HistoryShortcutConflict, "Enter", Strings.HistoryShortcutCopyAndPaste))
        };
        foreach (var (hotkey, message) in invalidInputs)
        {
            viewModel.EditingShortcut = hotkey;
            Assert.AreEqual(message, viewModel.ShortcutErrorMessage);
            Assert.IsTrue(viewModel.ShortcutHasError);
            Assert.IsFalse(viewModel.SaveShortcutCommand.CanExecute(null));
        }
        CollectionAssert.AreEqual(invalidInputs.Select(input => input.Message).ToArray(), messages);

        viewModel.EditingShortcut = new Hotkey(Key.Ctrl, Key.A);
        Assert.AreEqual(string.Empty, viewModel.ShortcutErrorMessage);
        Assert.IsFalse(viewModel.ShortcutHasError);
        Assert.IsTrue(viewModel.SaveShortcutCommand.CanExecute(null));

        viewModel.EditingShortcut = new Hotkey(Key.A);
        viewModel.EditingShortcut = Hotkey.Nothing;
        Assert.AreEqual(string.Empty, viewModel.ShortcutErrorMessage);
        Assert.IsTrue(viewModel.SaveShortcutCommand.CanExecute(null));
    }

    [TestMethod]
    public void ValidationMessage_RefreshesConflictingActionWhenConfigurationChanges()
    {
        viewModel.BeginEditShortcut(viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Search));
        viewModel.EditingShortcut = new Hotkey(Key.Enter);
        Assert.AreEqual(string.Format(Strings.HistoryShortcutConflict, "Enter", Strings.HistoryShortcutCopyAndPaste),
            viewModel.ShortcutErrorMessage);

        config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts =
            {
                [HistoryShortcutAction.CopyAndPaste] = Hotkey.Nothing,
                [HistoryShortcutAction.Copy] = new Hotkey(Key.Enter)
            }
        });

        Assert.AreEqual(string.Format(Strings.HistoryShortcutConflict, "Enter", Strings.HistoryShortcutCopy),
            viewModel.ShortcutErrorMessage);
        Assert.IsTrue(viewModel.ShortcutHasError);
    }

    [TestMethod]
    public async Task RecommendedAction_CanBeAssignedToKeyboardAndBothMouseGestures()
    {
        var setting = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.ExecuteRecommendedAction);
        Assert.AreEqual(Hotkey.Nothing, setting.Hotkey);
        viewModel.BeginEditShortcut(setting);
        viewModel.EditingShortcut = new Hotkey(Key.F3);
        viewModel.SaveShortcutCommand.Execute(null);
        var mouseAction = mainSettings.MouseActions.Single(option => option.Key == HistoryMouseAction.ExecuteRecommendedAction);
        mainSettings.DoubleClickAction = mouseAction;
        mainSettings.MiddleClickAction = mouseAction;

        var saved = config.GetConfig<HistoryShortcutConfig>();
        Assert.AreEqual(HistoryShortcutAction.ExecuteRecommendedAction, saved.Match(new Hotkey(Key.F3)));
        Assert.AreEqual(HistoryMouseAction.ExecuteRecommendedAction, saved.DoubleClickAction);
        Assert.AreEqual(HistoryMouseAction.ExecuteRecommendedAction, saved.MiddleClickAction);
        Assert.AreEqual(HistoryShortcutAction.CopyAndPaste, saved.Match(new Hotkey(Key.Enter)));

        dialog.Setup(service => service.ShowConfirmationAsync(Strings.ResetAllHistoryKeyboardShortcuts,
            Strings.ResetAllHistoryKeyboardShortcutsConfirmMessage)).ReturnsAsync(true);
        await viewModel.ResetHistoryShortcutsCommand.ExecuteAsync(null);
        Assert.AreEqual(Hotkey.Nothing, setting.Hotkey);
        Assert.AreEqual(HistoryMouseAction.ExecuteRecommendedAction, mainSettings.DoubleClickAction.Key);
        Assert.AreEqual(HistoryMouseAction.ExecuteRecommendedAction, mainSettings.MiddleClickAction.Key);
    }

    [TestMethod]
    public async Task ResetAllKeyboardShortcuts_PreservesIndependentMouseActions()
    {
        CollectionAssert.AreEqual(
            new[] { HistoryMouseAction.Copy, HistoryMouseAction.CopyAndPaste, HistoryMouseAction.ExecuteRecommendedAction },
            mainSettings.MouseActions.Select(option => option.Key).ToArray());
        mainSettings.DoubleClickAction = mainSettings.MouseActions.Single(option => option.Key == HistoryMouseAction.CopyAndPaste);
        mainSettings.MiddleClickAction = mainSettings.MouseActions.Single(option => option.Key == HistoryMouseAction.Copy);
        var saved = config.GetConfig<HistoryShortcutConfig>();
        Assert.AreEqual(HistoryMouseAction.CopyAndPaste, saved.DoubleClickAction);
        Assert.AreEqual(HistoryMouseAction.Copy, saved.MiddleClickAction);

        var setting = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Copy);
        viewModel.BeginEditShortcut(setting);
        viewModel.EditingShortcut = Hotkey.Nothing;
        viewModel.SaveShortcutCommand.Execute(null);
        Assert.AreEqual(Hotkey.Nothing, setting.Hotkey);

        dialog.Setup(service => service.ShowConfirmationAsync(Strings.ResetAllHistoryKeyboardShortcuts,
            Strings.ResetAllHistoryKeyboardShortcutsConfirmMessage)).ReturnsAsync(true);
        await viewModel.ResetHistoryShortcutsCommand.ExecuteAsync(null);
        Assert.AreEqual(new Hotkey(Key.Alt, Key.Enter), setting.Hotkey);
        Assert.AreEqual(HistoryMouseAction.CopyAndPaste, mainSettings.DoubleClickAction.Key);
        Assert.AreEqual(HistoryMouseAction.Copy, mainSettings.MiddleClickAction.Key);
        Assert.IsEmpty(config.GetConfig<HistoryShortcutConfig>().Shortcuts);
        Assert.IsTrue(viewModel.ShortcutSettings.All(row => !row.IsModified));
    }

    [TestMethod]
    [DataRow(Key.Equal, "Ctrl+=")]
    [DataRow(Key.Minus, "Ctrl+-")]
    public async Task ZoomPrefix_EditAndResetReportTheFullDefaultKeyBoundToARecord(Key key, string expected)
    {
        config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts = { [HistoryShortcutAction.ZoomPrefix] = new Hotkey(Key.Alt) },
            RecordShortcuts = [new(new(default, "image"), new Hotkey(Key.Ctrl, key))]
        });
        var before = config.GetConfig<HistoryShortcutConfig>();
        var zoom = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.ZoomPrefix);

        viewModel.BeginEditShortcut(zoom);
        viewModel.EditingShortcut = new Hotkey(Key.Ctrl);
        Assert.IsFalse(viewModel.SaveShortcutCommand.CanExecute(null));
        Assert.AreEqual(string.Format(Strings.HistoryShortcutConflict, expected, Strings.HistoryRecordPasteBinding),
            viewModel.ShortcutErrorMessage);

        await viewModel.ResetShortcutCommand.ExecuteAsync(zoom);

        Assert.AreEqual(before, config.GetConfig<HistoryShortcutConfig>());
        dialog.Verify(service => service.ShowMessageAsync(Strings.ResetToDefault,
            string.Format(Strings.HistoryShortcutResetConflict, expected, Strings.HistoryRecordPasteBinding)), Times.Once);
    }

    [TestMethod]
    public async Task ResetZoomPrefix_BlocksAnActionConflictUntilBothBindingsAreResetTogether()
    {
        var keys = new Hotkey(Key.Ctrl, Key.Minus);
        config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts =
            {
                [HistoryShortcutAction.ZoomPrefix] = new Hotkey(Key.Alt),
                [HistoryShortcutAction.Search] = keys
            }
        });
        var zoom = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.ZoomPrefix);

        await viewModel.ResetShortcutCommand.ExecuteAsync(zoom);

        Assert.AreEqual(new Hotkey(Key.Alt), zoom.Hotkey);
        Assert.AreEqual(HistoryShortcutAction.Search, config.GetConfig<HistoryShortcutConfig>().Match(keys));
        dialog.Verify(service => service.ShowMessageAsync(Strings.ResetToDefault,
            string.Format(Strings.HistoryShortcutResetConflict, "Ctrl+-", Strings.HistoryShortcutSearch)), Times.Once);

        dialog.Setup(service => service.ShowConfirmationAsync(Strings.ResetAllHistoryKeyboardShortcuts,
            Strings.ResetAllHistoryKeyboardShortcutsConfirmMessage)).ReturnsAsync(true);
        await viewModel.ResetHistoryShortcutsCommand.ExecuteAsync(null);

        Assert.AreEqual(HistoryShortcutAction.ZoomOut, config.GetConfig<HistoryShortcutConfig>().Match(keys));
    }

    [TestMethod]
    public async Task ResetZoomPrefix_PreservesExplicitBindingsOnAlternativeKeys()
    {
        var plus = new Hotkey(Key.Ctrl, Key.Shift, Key.Equal);
        var subtract = new Hotkey(Key.Ctrl, Key.Subtract);
        config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts =
            {
                [HistoryShortcutAction.ZoomPrefix] = new Hotkey(Key.Alt),
                [HistoryShortcutAction.Search] = plus
            },
            RecordShortcuts = [new(new(default, "image"), subtract)]
        });
        var zoom = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.ZoomPrefix);

        await viewModel.ResetShortcutCommand.ExecuteAsync(zoom);

        var saved = config.GetConfig<HistoryShortcutConfig>();
        Assert.AreEqual(HistoryShortcutAction.ZoomIn, saved.Match(new Hotkey(Key.Ctrl, Key.Equal)));
        Assert.AreEqual(HistoryShortcutAction.ZoomOut, saved.Match(new Hotkey(Key.Ctrl, Key.Minus)));
        Assert.AreEqual(HistoryShortcutAction.Search, saved.Match(plus));
        Assert.AreEqual(subtract, saved.RecordShortcuts.Single().Hotkey);
        Assert.IsNull(saved.Match(subtract));
        dialog.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task ResetAllKeyboardShortcuts_PreservesBindingsWhenARecordUsesTheDefaultZoomKey()
    {
        var keys = HistoryShortcutConfig.GetDefault(HistoryShortcutAction.ZoomIn);
        config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts = { [HistoryShortcutAction.ZoomPrefix] = new Hotkey(Key.Alt) },
            RecordShortcuts = [new(new(default, "image"), keys)]
        });
        var before = config.GetConfig<HistoryShortcutConfig>();
        dialog.Setup(service => service.ShowConfirmationAsync(Strings.ResetAllHistoryKeyboardShortcuts,
            Strings.ResetAllHistoryKeyboardShortcutsConfirmMessage)).ReturnsAsync(true);

        await viewModel.ResetHistoryShortcutsCommand.ExecuteAsync(null);

        Assert.AreEqual(before, config.GetConfig<HistoryShortcutConfig>());
        dialog.Verify(service => service.ShowMessageAsync(Strings.ResetToDefault,
            It.Is<string>(message => message.Contains(Strings.HistoryShortcutZoomIn))), Times.Once);
    }

    [TestMethod]
    public async Task ResetAllKeyboardShortcuts_WaitsForConfirmationAndPreservesSettingsOnCancel()
    {
        config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts = { [HistoryShortcutAction.Search] = new Hotkey(Key.F3) },
            DoubleClickAction = HistoryMouseAction.ExecuteRecommendedAction
        });
        var before = config.GetConfig<HistoryShortcutConfig>();
        var confirmation = new TaskCompletionSource<bool>();
        dialog.Setup(service => service.ShowConfirmationAsync(Strings.ResetAllHistoryKeyboardShortcuts,
            Strings.ResetAllHistoryKeyboardShortcutsConfirmMessage)).Returns(confirmation.Task);

        var reset = viewModel.ResetHistoryShortcutsCommand.ExecuteAsync(null);
        Assert.IsFalse(reset.IsCompleted);
        Assert.AreEqual(before, config.GetConfig<HistoryShortcutConfig>());

        confirmation.SetResult(false);
        await reset;
        Assert.AreEqual(before, config.GetConfig<HistoryShortcutConfig>());
        Assert.AreEqual(new Hotkey(Key.F3),
            viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Search).Hotkey);
        dialog.Verify(service => service.ShowConfirmationAsync(Strings.ResetAllHistoryKeyboardShortcuts,
            Strings.ResetAllHistoryKeyboardShortcutsConfirmMessage), Times.Once);
    }

    [TestMethod]
    public async Task ResetShortcut_RejectsConflictAndSucceedsAfterOtherBindingChanges()
    {
        var search = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Search);
        var copy = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.Copy);
        config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts = new()
            {
                [search.Action] = new Hotkey(Key.F3),
                [copy.Action] = new Hotkey(Key.Ctrl, Key.F)
            }
        });
        var before = config.GetConfig<HistoryShortcutConfig>();
        Assert.IsTrue(search.IsModified);

        await viewModel.ResetShortcutCommand.ExecuteAsync(search);

        Assert.AreEqual(before, config.GetConfig<HistoryShortcutConfig>());
        Assert.AreEqual(new Hotkey(Key.F3), search.Hotkey);
        Assert.IsTrue(search.IsModified);
        dialog.Verify(service => service.ShowMessageAsync(Strings.ResetToDefault,
            string.Format(Strings.HistoryShortcutResetConflict, "Ctrl+F", copy.Name)), Times.Once);

        viewModel.BeginEditShortcut(copy);
        viewModel.EditingShortcut = new Hotkey(Key.F4);
        viewModel.SaveShortcutCommand.Execute(null);
        await viewModel.ResetShortcutCommand.ExecuteAsync(search);

        Assert.AreEqual(new Hotkey(Key.Ctrl, Key.F), search.Hotkey);
        Assert.IsFalse(search.IsModified);
        Assert.AreEqual(new Hotkey(Key.F4), copy.Hotkey);
        Assert.IsTrue(copy.IsModified);
        Assert.IsFalse(config.GetConfig<HistoryShortcutConfig>().Shortcuts.ContainsKey(search.Action));
    }

    [TestMethod]
    public async Task ResetShortcut_UnboundDefaultClearsOnlyThatAction()
    {
        var setting = viewModel.ShortcutSettings.Single(row => row.Action == HistoryShortcutAction.ExecuteRecommendedAction);
        config.SetConfig(new HistoryShortcutConfig
        {
            Shortcuts = new()
            {
                [setting.Action] = new Hotkey(Key.F3),
                [HistoryShortcutAction.Copy] = Hotkey.Nothing
            },
            DoubleClickAction = HistoryMouseAction.ExecuteRecommendedAction
        });
        Assert.IsTrue(setting.IsModified);

        await viewModel.ResetShortcutCommand.ExecuteAsync(setting);

        Assert.AreEqual(Hotkey.Nothing, setting.Hotkey);
        Assert.IsFalse(setting.IsModified);
        Assert.AreEqual(Hotkey.Nothing, config.GetConfig<HistoryShortcutConfig>().GetShortcut(HistoryShortcutAction.Copy));
        Assert.AreEqual(HistoryMouseAction.ExecuteRecommendedAction, mainSettings.DoubleClickAction.Key);
        dialog.VerifyNoOtherCalls();
    }
}
