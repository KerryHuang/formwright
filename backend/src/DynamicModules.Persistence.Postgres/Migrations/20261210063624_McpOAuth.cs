using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class McpOAuth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClientId",
                table: "Dynamic_McpToken",
                type: "text",
                maxLength: 500,
                nullable: true,
                collation: "C");

            migrationBuilder.AddColumn<string>(
                name: "ClientName",
                table: "Dynamic_McpToken",
                type: "text",
                maxLength: 100,
                nullable: true,
                collation: "C");

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "Dynamic_McpToken",
                type: "text",
                maxLength: 20,
                nullable: false,
                defaultValueSql: "'personal'",
                collation: "C");

            migrationBuilder.AddColumn<string>(
                name: "RedirectHost",
                table: "Dynamic_McpToken",
                type: "text",
                maxLength: 255,
                nullable: true,
                collation: "C");

            migrationBuilder.AddColumn<string>(
                name: "Resource",
                table: "Dynamic_McpToken",
                type: "text",
                maxLength: 500,
                nullable: true,
                collation: "C");

            migrationBuilder.CreateTable(
                name: "Dynamic_McpOAuthCode",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    CodeHash = table.Column<string>(type: "text", maxLength: 64, nullable: false, collation: "C"),
                    RequestNonce = table.Column<string>(type: "text", maxLength: 32, nullable: false, collation: "C"),
                    UserId = table.Column<string>(type: "text", maxLength: 50, nullable: false, collation: "C"),
                    ClientId = table.Column<string>(type: "text", maxLength: 500, nullable: false, collation: "C"),
                    ClientName = table.Column<string>(type: "text", maxLength: 100, nullable: false, collation: "C"),
                    RedirectUri = table.Column<string>(type: "text", maxLength: 2000, nullable: false, collation: "C"),
                    RedirectHost = table.Column<string>(type: "text", maxLength: 255, nullable: false, collation: "C"),
                    CodeChallenge = table.Column<string>(type: "text", maxLength: 43, nullable: false, collation: "C"),
                    Scopes = table.Column<string>(type: "text", maxLength: 200, nullable: false, collation: "C"),
                    Resource = table.Column<string>(type: "text", maxLength: 500, nullable: false, collation: "C"),
                    GrantExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RevokeExisting = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UsedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    IssuedTokenId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_McpOAuthCode", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Dynamic_McpOAuthToken",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TokenId = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "text", maxLength: 20, nullable: false, collation: "C"),
                    TokenHash = table.Column<string>(type: "text", maxLength: 64, nullable: false, collation: "C"),
                    CreatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RotatedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Scopes = table.Column<string>(type: "text", maxLength: 200, nullable: true, collation: "C")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_McpOAuthToken", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_McpToken_UserId_ClientId",
                table: "Dynamic_McpToken",
                columns: new[] { "UserId", "ClientId" });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_McpOAuthCode_CodeHash",
                table: "Dynamic_McpOAuthCode",
                column: "CodeHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_McpOAuthCode_ExpiresUtc",
                table: "Dynamic_McpOAuthCode",
                column: "ExpiresUtc");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_McpOAuthCode_RequestNonce",
                table: "Dynamic_McpOAuthCode",
                column: "RequestNonce",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_McpOAuthToken_TokenHash",
                table: "Dynamic_McpOAuthToken",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_McpOAuthToken_TokenId",
                table: "Dynamic_McpOAuthToken",
                column: "TokenId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Dynamic_McpOAuthCode");

            migrationBuilder.DropTable(
                name: "Dynamic_McpOAuthToken");

            migrationBuilder.DropIndex(
                name: "IX_Dynamic_McpToken_UserId_ClientId",
                table: "Dynamic_McpToken");

            migrationBuilder.DropColumn(
                name: "ClientId",
                table: "Dynamic_McpToken");

            migrationBuilder.DropColumn(
                name: "ClientName",
                table: "Dynamic_McpToken");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "Dynamic_McpToken");

            migrationBuilder.DropColumn(
                name: "RedirectHost",
                table: "Dynamic_McpToken");

            migrationBuilder.DropColumn(
                name: "Resource",
                table: "Dynamic_McpToken");
        }
    }
}
