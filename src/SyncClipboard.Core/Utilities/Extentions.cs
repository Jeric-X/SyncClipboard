using Microsoft.Extensions.DependencyInjection;
using NativeNotification.Interface;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.RemoteServer.Adapter;
using SyncClipboard.Core.RemoteServer.LogInHelper;

namespace SyncClipboard.Core.Utilities;

public static class Extentions
{
    // Clipboard and transfer errors can include file paths, input data or response bodies in Message.
    internal static string ToLogSummary(this Exception error) =>
        error is HttpRequestException { StatusCode: { } status }
            ? $"{error.GetType().Name} (HTTP {(int)status})"
            : $"{error.GetType().Name} (0x{error.HResult:X8})";

    public static LocaleString<T> Match<T>(this IEnumerable<LocaleString<T>> localeStrings, T obj)
    {
        if (!localeStrings.Any())
        {
            throw new ArgumentNullException(nameof(localeStrings));
        }
        return localeStrings.FirstOrDefault(x => EqualityComparer<T>.Default.Equals(x.Key, obj)) ?? localeStrings.First();
    }

    public static INotification ShowText(this INotificationManager notificationManager, string title, string message, IEnumerable<ActionButton>? buttons = null)
    {
        return notificationManager.Show(title, message, buttons);
    }

    public static void SharedQuickMessage(this INotificationManager notificationManager, string title, string message, IEnumerable<ActionButton>? buttons = null)
    {
        notificationManager.Shared.Remove();
        notificationManager.Shared.Title = title;
        notificationManager.Shared.Message = message;
        notificationManager.Shared.Buttons = buttons?.ToList() ?? [];
        notificationManager.Shared.Show(new NotificationDeliverOption { Duration = TimeSpan.FromSeconds(2) });
    }

    public static void AddServerAdapter<TConfig, TAdapter>(this IServiceCollection services)
        where TConfig : IAdapterConfig<TConfig>
        where TAdapter : class, IServerAdapter<TConfig>
    {
        var key = AccountConfigRegistry.GetRegistration(typeof(TConfig)).TypeName;
        services.AddKeyedSingleton<ServerAdapterFactory>(
            key,
            (_, _) => serviceProvider => ActivatorUtilities.CreateInstance<TAdapter>(serviceProvider));
    }

    public static void AddLogInHelper<TConfig, THelper>(this IServiceCollection services)
        where TConfig : IAdapterConfig<TConfig>
        where THelper : class, ILoginHelper<TConfig>
    {
        services.AddTransient<ILoginHelper, THelper>();
    }
}
