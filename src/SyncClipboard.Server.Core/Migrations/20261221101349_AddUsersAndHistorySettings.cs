using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SyncClipboard.Server.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddUsersAndHistorySettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Users",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    UserName = table.Column<string>(type: "TEXT", nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: false, defaultValue: "User"),
                    State = table.Column<string>(type: "TEXT", nullable: false, defaultValue: "Enabled"),
                    DeletionFailed = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    Revision = table.Column<string>(type: "TEXT", nullable: false, defaultValueSql: "lower(hex(randomblob(16)))"),
                    Group = table.Column<string>(type: "TEXT", nullable: true),
                    PasswordChangeRequired = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Users", x => x.UserId);
                    table.CheckConstraint("CK_Users_Role", "Role IN ('User', 'Owner')");
                });

            migrationBuilder.CreateTable(
                name: "UserHistorySettings",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    MaxSavedHistoryCount = table.Column<uint>(type: "INTEGER", nullable: false),
                    HistoryRetentionMinutes = table.Column<uint>(type: "INTEGER", nullable: false),
                    ProtectTaggedRecords = table.Column<bool>(type: "INTEGER", nullable: false),
                    ProtectTitledRecords = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserHistorySettings", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_UserHistorySettings_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "UserId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "UserStorageQuotas",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    UsedBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    MaxStorageBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    MaxHistoryCount = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserStorageQuotas", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_UserStorageQuotas_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "UserId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Users_Role",
                table: "Users",
                column: "Role",
                unique: true,
                filter: "Role = 'Owner'");

            migrationBuilder.CreateIndex(
                name: "IX_Users_UserName",
                table: "Users",
                column: "UserName",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UserHistorySettings");

            migrationBuilder.DropTable(
                name: "UserStorageQuotas");

            migrationBuilder.DropTable(
                name: "Users");
        }
    }
}
