using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class TraceTotals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Dynamic_TraceTotalBaseline",
                columns: table => new
                {
                    RecordId = table.Column<long>(type: "bigint", nullable: false),
                    FieldId = table.Column<long>(type: "bigint", nullable: false),
                    Qty = table.Column<decimal>(type: "numeric(28,8)", precision: 28, scale: 8, nullable: false),
                    UpdatedTimeUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "text", maxLength: 50, nullable: false, collation: "C")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_TraceTotalBaseline", x => new { x.RecordId, x.FieldId });
                });

            migrationBuilder.CreateTable(
                name: "Dynamic_TraceTotalSource",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TargetFieldId = table.Column<long>(type: "bigint", nullable: false),
                    TargetModuleId = table.Column<long>(type: "bigint", nullable: false),
                    AppId = table.Column<long>(type: "bigint", nullable: false),
                    IntegrationCode = table.Column<string>(type: "text", maxLength: 40, nullable: false, collation: "C"),
                    SourceModuleId = table.Column<long>(type: "bigint", nullable: false),
                    TraceFieldId = table.Column<long>(type: "bigint", nullable: false),
                    SumFieldId = table.Column<long>(type: "bigint", nullable: false),
                    StatesMode = table.Column<string>(type: "text", maxLength: 20, nullable: false, collation: "C"),
                    StatesJson = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    StateModuleId = table.Column<long>(type: "bigint", nullable: false),
                    CreatedUserId = table.Column<string>(type: "text", maxLength: 50, nullable: false, collation: "C"),
                    CreatedTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    ModifiedUserId = table.Column<string>(type: "text", maxLength: 50, nullable: true, collation: "C"),
                    ModifiedTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_TraceTotalSource", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_TraceTotalBaseline_FieldId",
                table: "Dynamic_TraceTotalBaseline",
                column: "FieldId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_TraceTotalSource_SourceModuleId",
                table: "Dynamic_TraceTotalSource",
                column: "SourceModuleId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_TraceTotalSource_StateModuleId",
                table: "Dynamic_TraceTotalSource",
                column: "StateModuleId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_TraceTotalSource_SumFieldId",
                table: "Dynamic_TraceTotalSource",
                column: "SumFieldId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_TraceTotalSource_TargetFieldId",
                table: "Dynamic_TraceTotalSource",
                column: "TargetFieldId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_TraceTotalSource_TargetModuleId",
                table: "Dynamic_TraceTotalSource",
                column: "TargetModuleId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_TraceTotalSource_TraceFieldId",
                table: "Dynamic_TraceTotalSource",
                column: "TraceFieldId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Dynamic_TraceTotalBaseline");

            migrationBuilder.DropTable(
                name: "Dynamic_TraceTotalSource");
        }
    }
}
