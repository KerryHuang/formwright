using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MasterFieldRestrictions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Dynamic_MasterFieldRestriction",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SourceKind = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    AppId = table.Column<long>(type: "INTEGER", nullable: true),
                    FieldId = table.Column<long>(type: "INTEGER", nullable: false),
                    GroupId = table.Column<long>(type: "INTEGER", nullable: false),
                    Access = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_MasterFieldRestriction", x => x.Id);
                    table.CheckConstraint("CK_MasterFieldRestriction_Source", "(\"SourceKind\" = 'Manual') = (\"AppId\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_Dynamic_MasterFieldRestriction_Dynamic_App_AppId",
                        column: x => x.AppId,
                        principalTable: "Dynamic_App",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Dynamic_MasterFieldRestriction_Dynamic_Field_FieldId",
                        column: x => x.FieldId,
                        principalTable: "Dynamic_Field",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Dynamic_MasterFieldRestriction_Dynamic_PermissionGroup_GroupId",
                        column: x => x.GroupId,
                        principalTable: "Dynamic_PermissionGroup",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_MasterFieldRestriction_AppId_FieldId_GroupId",
                table: "Dynamic_MasterFieldRestriction",
                columns: new[] { "AppId", "FieldId", "GroupId" },
                unique: true,
                filter: "\"AppId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_MasterFieldRestriction_FieldId_GroupId",
                table: "Dynamic_MasterFieldRestriction",
                columns: new[] { "FieldId", "GroupId" },
                unique: true,
                filter: "\"AppId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_MasterFieldRestriction_GroupId",
                table: "Dynamic_MasterFieldRestriction",
                column: "GroupId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Dynamic_MasterFieldRestriction");
        }
    }
}
