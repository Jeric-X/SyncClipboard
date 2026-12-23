using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Server.Core;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Models;
using SyncClipboard.Server.Core.Utilities;
using System.Net;

namespace SyncClipboard.Test.Server.Authentication;

internal sealed class AuthenticationTestHost : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    public string Root => _root.FullName;
    public string LegacyPath => Path.Combine(Root, "appsettings.json");
    private string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(Root, "server", "data", "server.db")
    }.ToString();

    public WebApplication Configure(string? name = null, string? password = null, TextWriter? output = null,
        string? webRoot = null, IPAddress? peer = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Root });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddJsonFile(LegacyPath, optional: true, reloadOnChange: false);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        if (peer is not null)
        {
            builder.WebHost.ConfigureKestrel(server => server.ConfigureEndpointDefaults(endpoint =>
                endpoint.Use(next => connection =>
                {
                    connection.RemoteEndPoint = new IPEndPoint(peer, 12345);
                    return next(connection);
                })));
        }
        return Web.ConfigureStandalone(builder, key => key switch
        {
            "SYNCCLIPBOARD_USERNAME" => name,
            "SYNCCLIPBOARD_PASSWORD" => password,
            _ => null
        }, output ?? TextWriter.Null, webRoot);
    }

    public static DatabaseCredentialChecker Credentials(WebApplication app) =>
        (DatabaseCredentialChecker)app.Services.GetRequiredService<ICredentialChecker>();

    public DatabaseCredentialChecker Open(string? name = null, string? password = null, TextWriter? output = null)
    {
        var app = Configure(name, password, output);
        using var host = (IDisposable)app;
        return Credentials(app);
    }

    public ServerDbContext OpenDatabase()
    {
        var db = new ServerDbContext();
        db.Database.SetConnectionString(ConnectionString);
        return db;
    }

    public UserEntity Owner()
    {
        using var db = OpenDatabase();
        return db.Users.Single(user => user.UserId == "default_user");
    }

    public void Dispose()
    {
        using var connection = new SqliteConnection(ConnectionString);
        const int sharingViolation = unchecked((int)0x80070020);
        for (var attempt = 0; ; attempt++)
        {
            SqliteConnection.ClearPool(connection);
            try
            {
                _root.Delete(true);
                return;
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && ex.HResult == sharingViolation && attempt < 10)
            {
                // A background operation can still be releasing its SQLite handle as the host shuts down.
                Thread.Sleep(50);
            }
        }
    }
}
