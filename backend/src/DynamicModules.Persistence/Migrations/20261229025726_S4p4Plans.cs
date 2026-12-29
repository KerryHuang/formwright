using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Migrations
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
                type: "TEXT",
                maxLength: 81,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlansJson",
                table: "Dynamic_App",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Dynamic_PlanOutput",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PlanKey = table.Column<string>(type: "TEXT", maxLength: 81, nullable: false),
                    RunRecordId = table.Column<long>(type: "INTEGER", nullable: false),
                    OutputModuleId = table.Column<long>(type: "INTEGER", nullable: false),
                    OutputRecordId = table.Column<long>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    RunLineIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    DetailIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    MaxHistoryId = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_PlanOutput", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Dynamic_PlanSetting",
                columns: table => new
                {
                    PlanKey = table.Column<string>(type: "TEXT", maxLength: 81, nullable: false),
                    AppId = table.Column<long>(type: "INTEGER", nullable: false),
                    Active = table.Column<bool>(type: "INTEGER", nullable: false),
                    Time = table.Column<string>(type: "TEXT", maxLength: 5, nullable: true),
                    RunAsUserId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    Fingerprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ClosedByChange = table.Column<bool>(type: "INTEGER", nullable: false),
                    LastRunDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    LastResult = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    RowVersion = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false)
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
