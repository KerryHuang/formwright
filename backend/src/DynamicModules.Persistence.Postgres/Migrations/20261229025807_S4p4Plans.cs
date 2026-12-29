using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class S4p4Plans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PlanKey",
                table: "Dynamic_Module",
                type: "text",
                maxLength: 81,
                nullable: true,
                collation: "C");

            migrationBuilder.AddColumn<string>(
                name: "PlansJson",
                table: "Dynamic_App",
                type: "text",
                nullable: true,
                collation: "C");

            migrationBuilder.CreateTable(
                name: "Dynamic_PlanOutput",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PlanKey = table.Column<string>(type: "text", maxLength: 81, nullable: false, collation: "C"),
                    RunRecordId = table.Column<long>(type: "bigint", nullable: false),
                    OutputModuleId = table.Column<long>(type: "bigint", nullable: false),
                    OutputRecordId = table.Column<long>(type: "bigint", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    RunLineIdsJson = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    DetailIdsJson = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    MaxHistoryId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_PlanOutput", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Dynamic_PlanSetting",
                columns: table => new
                {
                    PlanKey = table.Column<string>(type: "text", maxLength: 81, nullable: false, collation: "C"),
                    AppId = table.Column<long>(type: "bigint", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    Time = table.Column<string>(type: "text", maxLength: 5, nullable: true, collation: "C"),
                    RunAsUserId = table.Column<string>(type: "text", maxLength: 100, nullable: true, collation: "C"),
                    Fingerprint = table.Column<string>(type: "text", maxLength: 64, nullable: true, collation: "C"),
                    ClosedByChange = table.Column<bool>(type: "boolean", nullable: false),
                    LastRunDate = table.Column<DateOnly>(type: "date", nullable: true),
                    LastResult = table.Column<string>(type: "text", maxLength: 20, nullable: true, collation: "C"),
                    RowVersion = table.Column<string>(type: "text", maxLength: 36, nullable: false, collation: "C")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_PlanSetting", x => x.PlanKey);
                    table.ForeignKey(
                        name: "FK_Dynamic_PlanSetting_Dynamic_App_AppId",
                        column: x => x.AppId,
                        principalTable: "Dynamic_App",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PlanOutput_OutputRecordId",
                table: "Dynamic_PlanOutput",
                column: "OutputRecordId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PlanOutput_RunRecordId",
                table: "Dynamic_PlanOutput",
                column: "RunRecordId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PlanSetting_AppId",
                table: "Dynamic_PlanSetting",
                column: "AppId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Dynamic_PlanOutput");

            migrationBuilder.DropTable(
                name: "Dynamic_PlanSetting");

            migrationBuilder.DropColumn(
                name: "PlanKey",
                table: "Dynamic_Module");

            migrationBuilder.DropColumn(
                name: "PlansJson",
                table: "Dynamic_App");
        }
    }
}
