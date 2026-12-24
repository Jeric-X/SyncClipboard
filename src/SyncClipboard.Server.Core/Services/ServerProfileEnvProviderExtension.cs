namespace SyncClipboard.Server.Core.Services;

public static class ServerProfileEnvProviderExtension
{
    public static string GetUserHistoryDir(this IProfileEnv env, string userId)
    {
        // The internal ID must be a single directory name. Preserve its original casing.
        if (userId is not { Length: > 0 and <= 255 }
            || userId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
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