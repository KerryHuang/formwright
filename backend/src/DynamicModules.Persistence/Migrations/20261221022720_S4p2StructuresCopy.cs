using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class S4p2StructuresCopy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Copy",
                table: "Dynamic_Module",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StructuresJson",
                table: "Dynamic_App",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Copy",
                table: "Dynamic_Module");

            migrationBuilder.DropColumn(
                name: "StructuresJson",
                table: "Dynamic_App");
        }
    }
}
