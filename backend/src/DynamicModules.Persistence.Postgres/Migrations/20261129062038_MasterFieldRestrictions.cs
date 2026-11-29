using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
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
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SourceKind = table.Column<string>(type: "text", maxLength: 10, nullable: false, collation: "C"),
                    AppId = table.Column<long>(type: "bigint", nullable: true),
                    FieldId = table.Column<long>(type: "bigint", nullable: false),
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    Access = table.Column<string>(type: "text", maxLength: 20, nullable: false, collation: "C")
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
                        name: "FK_Dynamic_MasterFieldRestriction_Dynamic_PermissionGroup_Grou~",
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
