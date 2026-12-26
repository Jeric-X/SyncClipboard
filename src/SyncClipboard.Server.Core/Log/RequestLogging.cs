namespace SyncClipboard.Server.Core.Log;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class SkipRequestLoggingAttribute : Attribute;

internal static class RequestLogging
{
    internal static void UseRequestLogging(this IApplicationBuilder app)
    {
        app.UseWhen(http => http.GetEndpoint()?.Metadata.GetMetadata<SkipRequestLoggingAttribute>() is null,
            branch => ServerLogging.ConfigureRequestLogging(branch,
                values => values["id"] as string ?? values["userId"] as string));
    }
}
