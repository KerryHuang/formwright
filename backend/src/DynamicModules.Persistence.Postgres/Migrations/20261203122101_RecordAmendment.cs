using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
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
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Dynamic_RecordAmendment",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RecordId = table.Column<long>(type: "bigint", nullable: false),
                    ModuleId = table.Column<long>(type: "bigint", nullable: false),
                    Seq = table.Column<int>(type: "integer", nullable: false),
                    StateOptionId = table.Column<long>(type: "bigint", nullable: false),
                    Reason = table.Column<string>(type: "text", maxLength: 500, nullable: true, collation: "C"),
                    OpenedUserId = table.Column<string>(type: "text", maxLength: 50, nullable: false, collation: "C"),
                    OpenedTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    ClosedUserId = table.Column<string>(type: "text", maxLength: 50, nullable: true, collation: "C"),
                    ClosedTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    ClosedToOptionId = table.Column<long>(type: "bigint", nullable: true),
                    ClosedByCancel = table.Column<bool>(type: "boolean", nullable: false),
                    SnapshotJson = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    DiffJson = table.Column<string>(type: "text", nullable: true, collation: "C")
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
