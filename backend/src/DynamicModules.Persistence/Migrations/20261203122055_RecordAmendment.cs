using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RecordAmendment : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "AmendmentId",
                table: "Dynamic_RecordHistory",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Dynamic_RecordAmendment",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    RecordId = table.Column<long>(type: "INTEGER", nullable: false),
                    ModuleId = table.Column<long>(type: "INTEGER", nullable: false),
                    Seq = table.Column<int>(type: "INTEGER", nullable: false),
                    StateOptionId = table.Column<long>(type: "INTEGER", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    OpenedUserId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    OpenedTime = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ClosedUserId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    ClosedTime = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ClosedToOptionId = table.Column<long>(type: "INTEGER", nullable: true),
                    ClosedByCancel = table.Column<bool>(type: "INTEGER", nullable: false),
                    SnapshotJson = table.Column<string>(type: "TEXT", nullable: false),
                    DiffJson = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_RecordAmendment", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Dynamic_RecordAmendment_Dynamic_Record_RecordId",
                        column: x => x.RecordId,
                        principalTable: "Dynamic_Record",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_RecordHistory_AmendmentId",
                table: "Dynamic_RecordHistory",
                column: "AmendmentId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_RecordAmendment_RecordId_Open",
                table: "Dynamic_RecordAmendment",
                column: "RecordId",
                unique: true,
                filter: "\"ClosedTime\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_RecordAmendment_RecordId_Seq",
                table: "Dynamic_RecordAmendment",
                columns: new[] { "RecordId", "Seq" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Dynamic_RecordAmendment");

            migrationBuilder.DropIndex(
                name: "IX_Dynamic_RecordHistory_AmendmentId",
                table: "Dynamic_RecordHistory");

            migrationBuilder.DropColumn(
                name: "AmendmentId",
                table: "Dynamic_RecordHistory");
        }
    }
}
