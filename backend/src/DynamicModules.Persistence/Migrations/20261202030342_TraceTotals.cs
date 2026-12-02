using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Migrations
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
                    RecordId = table.Column<long>(type: "INTEGER", nullable: false),
                    FieldId = table.Column<long>(type: "INTEGER", nullable: false),
                    Qty = table.Column<decimal>(type: "TEXT", precision: 28, scale: 8, nullable: false),
                    UpdatedTimeUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_TraceTotalBaseline", x => new { x.RecordId, x.FieldId });
                });

            migrationBuilder.CreateTable(
                name: "Dynamic_TraceTotalSource",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TargetFieldId = table.Column<long>(type: "INTEGER", nullable: false),
                    TargetModuleId = table.Column<long>(type: "INTEGER", nullable: false),
                    AppId = table.Column<long>(type: "INTEGER", nullable: false),
                    IntegrationCode = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    SourceModuleId = table.Column<long>(type: "INTEGER", nullable: false),
                    TraceFieldId = table.Column<long>(type: "INTEGER", nullable: false),
                    SumFieldId = table.Column<long>(type: "INTEGER", nullable: false),
                    StatesMode = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    StatesJson = table.Column<string>(type: "TEXT", nullable: false),
                    StateModuleId = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedUserId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    CreatedTime = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedUserId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    ModifiedTime = table.Column<DateTime>(type: "TEXT", nullable: true)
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
