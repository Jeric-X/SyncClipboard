using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Serilog.Extensions.Hosting;
using SyncClipboard.Server.Core.Services.User;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace SyncClipboard.Server.Core.Log;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Parameter)]
internal sealed class SkipRequestLoggingAttribute : Attribute;

internal static class RequestLogging
{
    internal static bool ShouldLogRequest(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<SkipRequestLoggingAttribute>() is null;

    internal static void UseRequestLogging(this IApplicationBuilder app)
    {
        app.UseWhen(ShouldLogRequest, branch => ServerLogging.ConfigureRequestLogging(branch,
            http => TrackTargetUserAttribute.GetTargetId(http) ?? http.Request.RouteValues["id"] as string));
    }
}

internal sealed class RequestParameterFilter(DiagnosticContext diagnosticContext) : ActionFilterAttribute
{
    private static readonly JsonSerializerOptions ParameterOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(type =>
        {
            foreach (var property in type.Properties)
            {
                if (property.AttributeProvider?.IsDefined(typeof(SkipRequestLoggingAttribute), true) == true)
                    property.ShouldSerialize = static (_, _) => false;
            }
        })
    };

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!RequestLogging.ShouldLogRequest(context.HttpContext))
            return;

        // Use bound values only. Raw JSON may contain arbitrary fields, including credentials.
        var parameters = new Dictionary<string, object?>();
        foreach (var parameter in context.ActionDescriptor.Parameters.OfType<ControllerParameterDescriptor>())
        {
            var source = parameter.BindingInfo?.BindingSource;
            if (source != BindingSource.Body && source != BindingSource.Query)
                continue;

            if (!parameter.ParameterInfo.IsDefined(typeof(SkipRequestLoggingAttribute), true) &&
                context.ActionArguments.TryGetValue(parameter.Name, out var value) && value is not JsonElement)
                parameters.Add(parameter.Name, value);
        }

        if (parameters.Count > 0)
        {
            var json = JsonSerializer.Serialize(parameters, ParameterOptions);
            diagnosticContext.Set("RequestParameters", " params=" + json);
        }
    }
}
