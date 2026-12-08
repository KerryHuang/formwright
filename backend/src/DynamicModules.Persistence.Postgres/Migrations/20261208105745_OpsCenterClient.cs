using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class OpsCenterClient : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Frames",
                table: "Dynamic_OpsIncident",
                type: "text",
                maxLength: 700,
                nullable: true,
                collation: "C");

            migrationBuilder.CreateTable(
                name: "Dynamic_OpsCenterSentLog",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SentUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Kind = table.Column<string>(type: "text", maxLength: 20, nullable: false, collation: "C"),
                    Endpoint = table.Column<string>(type: "text", maxLength: 100, nullable: false, collation: "C"),
                    PayloadJson = table.Column<string>(type: "text", nullable: true, collation: "C"),
                    ItemCount = table.Column<int>(type: "integer", nullable: false),
                    HttpStatus = table.Column<int>(type: "integer", nullable: true),
                    ResultCode = table.Column<string>(type: "text", maxLength: 50, nullable: false, collation: "C"),
                    ResponseSummary = table.Column<string>(type: "text", maxLength: 1000, nullable: true, collation: "C"),
                    DurationMs = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_OpsCenterSentLog", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_OpsCenterSentLog_SentUtc",
                table: "Dynamic_OpsCenterSentLog",
                column: "SentUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Dynamic_OpsCenterSentLog");

            migrationBuilder.DropColumn(
                name: "Frames",
                table: "Dynamic_OpsIncident");
        }
    }
}
