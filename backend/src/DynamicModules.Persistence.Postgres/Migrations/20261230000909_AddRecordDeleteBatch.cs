using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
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
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Dynamic_RecordDeleteBatch",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    RootRecordId = table.Column<long>(type: "bigint", nullable: false),
                    ModuleId = table.Column<long>(type: "bigint", nullable: false),
                    DeletedUserId = table.Column<string>(type: "text", maxLength: 50, nullable: false, collation: "C"),
                    DeletedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Channel = table.Column<string>(type: "text", maxLength: 20, nullable: false, collation: "C"),
                    Origin = table.Column<string>(type: "text", maxLength: 10, nullable: false, collation: "C"),
                    ReversedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MemberCount = table.Column<int>(type: "integer", nullable: false),
                    PurgeDueUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RowVersion = table.Column<string>(type: "text", maxLength: 36, nullable: false, collation: "C"),
                    ClearedRefsJson = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    RestoredUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RestoredUserId = table.Column<string>(type: "text", maxLength: 50, nullable: true, collation: "C")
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
