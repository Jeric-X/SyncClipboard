using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Services;

public static class ServerProfileEnvProviderExtension
{
    public static string GetUserHistoryDir(this IProfileEnv env, string userId)
    {
        if (!ServerUserId.IsValid(userId))
            throw new InvalidDataException("Invalid history user ID.");

        return Path.Combine(env.GetPersistentDir(), userId, "history");
    }

    public static IServiceCollection AddServerProfileEnvProvider(this IServiceCollection services)
    {
        services.AddSingleton<ServerEnvProvider>();
        services.AddSingleton<IProfileEnv>(sp => sp.GetRequiredService<ServerEnvProvider>());
        return services;
    }
}