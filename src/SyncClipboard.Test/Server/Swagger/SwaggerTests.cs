using Microsoft.Extensions.DependencyInjection;
using Swashbuckle.AspNetCore.Swagger;
using SyncClipboard.Test.Server.Authentication;

namespace SyncClipboard.Test.Server.Swagger;

[TestClass]
public class SwaggerTests
{
    [TestMethod]
    public async Task Document_GroupsOperationsByResourceWithSyncProtocolFirst()
    {
        using var host = new AuthenticationTestHost();
        await using var app = host.Configure("owner", "initial");
        var document = app.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        string[] groups = ["Server", "Clipboard", "History", "Session", "Credentials", "Users", "Storage"];
        CollectionAssert.AreEqual(groups, document.Tags.Select(tag => tag.Name).ToArray());

        AssertGroup("Server", "/api/time", "/api/version", "/api/capabilities");
        AssertGroup("Clipboard", "/SyncClipboard.json", "/file", "/file/{fileName}");
        AssertGroup("History", "/api/history", "/api/history/settings", "/api/history/{profileId}");
        AssertGroup("Session", "/api/session");
        AssertGroup("Credentials", "/api/credentials/initial", "/api/credentials/password", "/api/credentials/username");
        AssertGroup("Users", "/api/users", "/api/users/{id}", "/api/users/{id}/reset-password");
        AssertGroup("Storage", "/api/storage", "/api/server/storage", "/api/users/{id}/storage");

        void AssertGroup(string group, params string[] paths)
        {
            foreach (var path in paths)
            {
                foreach (var (method, operation) in document.Paths[path].Operations)
                    Assert.AreEqual(group, operation.Tags.Single().Name, $"{method} {path}");
            }
        }
    }
}
