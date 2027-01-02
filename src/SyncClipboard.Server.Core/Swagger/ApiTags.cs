using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace SyncClipboard.Server.Core.Swagger;

internal sealed class ApiTags : IDocumentFilter
{
    public const string Server = nameof(Server);
    public const string Clipboard = nameof(Clipboard);
    public const string History = nameof(History);
    public const string Session = nameof(Session);
    public const string Credentials = nameof(Credentials);
    public const string Users = nameof(Users);
    public const string Storage = nameof(Storage);

    public void Apply(OpenApiDocument document, DocumentFilterContext context)
    {
        // List the sync protocol first, independently of controller discovery order.
        document.Tags =
        [
            new() { Name = Server },
            new() { Name = Clipboard },
            new() { Name = History },
            new() { Name = Session },
            new() { Name = Credentials },
            new() { Name = Users },
            new() { Name = Storage }
        ];
    }
}
