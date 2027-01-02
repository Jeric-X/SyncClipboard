using AppKit;
using Avalonia;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Utilities.Instances;
using System;
using System.IO;

namespace SyncClipboard.Desktop.MacOS;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        if (AppInstance.EnsureSingleInstance(args) is int exitCode)
        {
            return exitCode;
        }
        NSApplication.Init();

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception e)
        {
            try
            {
                var path = Path.Combine(Core.Commons.Env.LogFolder, $"{DateTime.Now:yyyy-MM-dd HH-mm-ss}.dmp");
                File.WriteAllText(path + ".txt", $"UnhandledException {e.GetType()} {e.Message} \n{e.StackTrace}");
                App.Current?.Logger?.Write($"UnhandledException {e.GetType()} {e.Message} \n {e.StackTrace}");
                App.Current?.Logger?.Flush();
            }
            finally
            {
                // The UI loop has exited; graceful shutdown can no longer dispatch work to it.
                Environment.Exit((int)ReturnCode.UnhandledException);
            }
        }
        return (int)ReturnCode.Success;
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure(() => new App(AppServices.ConfigureServices()))
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace()
            .With(new MacOSPlatformOptions { ShowInDock = false });
    }
}
