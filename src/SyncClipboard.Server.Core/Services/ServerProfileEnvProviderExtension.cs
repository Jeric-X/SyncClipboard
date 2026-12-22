namespace SyncClipboard.Server.Core.Services;

public static class ServerProfileEnvProviderExtension
{
    public static string GetUserHistoryDir(this IProfileEnv env, string userId)
    {
        // User IDs are stable internal keys. Never interpret them as paths or case aliases.
        if (string.IsNullOrEmpty(userId)
            || userId.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-' && c != '_'))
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