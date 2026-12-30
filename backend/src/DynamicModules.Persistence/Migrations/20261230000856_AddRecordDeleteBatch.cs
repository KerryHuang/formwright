using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRecordDeleteBatch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "DeleteBatchId",
                table: "Dynamic_Record",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Dynamic_RecordDeleteBatch",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    RootRecordId = table.Column<long>(type: "INTEGER", nullable: false),
                    ModuleId = table.Column<long>(type: "INTEGER", nullable: false),
                    DeletedUserId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    DeletedUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Channel = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Origin = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    ReversedUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    MemberCount = table.Column<int>(type: "INTEGER", nullable: false),
                    PurgeDueUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    ClearedRefsJson = table.Column<string>(type: "TEXT", nullable: false),
                    RestoredUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RestoredUserId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_RecordDeleteBatch", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_Record_DeleteBatchId",
                table: "Dynamic_Record",
                column: "DeleteBatchId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_RecordDeleteBatch_DeletedUtc",
                table: "Dynamic_RecordDeleteBatch",
                column: "DeletedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_RecordDeleteBatch_ModuleId_DeletedUtc",
                table: "Dynamic_RecordDeleteBatch",
                columns: new[] { "ModuleId", "DeletedUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Dynamic_RecordDeleteBatch");

            migrationBuilder.DropIndex(
                name: "IX_Dynamic_Record_DeleteBatchId",
                table: "Dynamic_Record");

            migrationBuilder.DropColumn(
                name: "DeleteBatchId",
                table: "Dynamic_Record");
        }
    }
}
