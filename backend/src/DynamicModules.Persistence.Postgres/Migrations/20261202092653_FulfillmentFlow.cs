using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class FulfillmentFlow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WhereJson",
                table: "Dynamic_TraceTotalSource",
                type: "text",
                nullable: true,
                collation: "C");

            migrationBuilder.AddColumn<string>(
                name: "Cause",
                table: "Dynamic_RecordHistory",
                type: "text",
                maxLength: 32,
                nullable: true,
                collation: "C");

            migrationBuilder.AddColumn<string>(
                name: "OperationId",
                table: "Dynamic_RecordHistory",
                type: "text",
                maxLength: 64,
                nullable: true,
                collation: "C");

            migrationBuilder.AddColumn<long>(
                name: "TriggerRecordId",
                table: "Dynamic_RecordHistory",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WhereJson",
                table: "Dynamic_TraceTotalSource");

            migrationBuilder.DropColumn(
                name: "Cause",
                table: "Dynamic_RecordHistory");

            migrationBuilder.DropColumn(
                name: "OperationId",
                table: "Dynamic_RecordHistory");

            migrationBuilder.DropColumn(
                name: "TriggerRecordId",
                table: "Dynamic_RecordHistory");
        }
    }
}
