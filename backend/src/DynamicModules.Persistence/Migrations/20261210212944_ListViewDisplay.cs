using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ListViewDisplay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConfigJson",
                table: "Dynamic_ListView",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Display",
                table: "Dynamic_ListView",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "list");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ConfigJson",
                table: "Dynamic_ListView");

            migrationBuilder.DropColumn(
                name: "Display",
                table: "Dynamic_ListView");
        }
    }
}
