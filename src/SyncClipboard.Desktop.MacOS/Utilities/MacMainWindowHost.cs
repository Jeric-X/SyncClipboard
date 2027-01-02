using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using SyncClipboard.Desktop.Utilities;
using System;

namespace SyncClipboard.Desktop.MacOS.Utilities;

internal sealed class MacMainWindowHost : MainWindowHost
{
    private readonly IActivatableLifetime _lifetime;

    public MacMainWindowHost() : base(static () => new Views.MainWindow())
    {
        _lifetime = App.Current.TryGetFeature<IActivatableLifetime>()
            ?? throw new NotSupportedException("Mac AppLifetime wrong.");
        _lifetime.Activated += OnLifetimeActivated;
    }

    private void OnLifetimeActivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind == ActivationKind.Reopen && ApplicationActivationHelper.ActiveWindows.Count == 0)
        {
            Show();
        }
    }

    protected override void OnShutdown()
    {
        _lifetime.Activated -= OnLifetimeActivated;
    }
}
