using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SyncClipboard.Server.Core.Utilities;

namespace SyncClipboard.Server.Core.Migrations;

[DbContext(typeof(ServerDbContext))]
[Migration("20261224031000_ProtectInternalUserIds")]
public sealed class ProtectInternalUserIds : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // A unique NOCASE index would prevent startup on a legacy database containing aliases.
        migrationBuilder.Sql("""
            CREATE TRIGGER Users_ValidateNewId BEFORE INSERT ON Users
            WHEN NEW.UserId <> lower(NEW.UserId)
                OR EXISTS (SELECT 1 FROM Users WHERE UserId = NEW.UserId COLLATE NOCASE)
            BEGIN
                SELECT RAISE(ABORT, 'Noncanonical or duplicate internal user ID');
            END;
            """);
        migrationBuilder.Sql("""
            CREATE TRIGGER Users_KeepId BEFORE UPDATE OF UserId ON Users
            WHEN NEW.UserId <> OLD.UserId
            BEGIN
                SELECT RAISE(ABORT, 'Internal user IDs cannot change');
            END;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TRIGGER Users_KeepId;");
        migrationBuilder.Sql("DROP TRIGGER Users_ValidateNewId;");
    }
}
