using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class Hr1bModuleSubject : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_Dynamic_ModuleActionScope",
                table: "Dynamic_ModuleActionScope");

            migrationBuilder.DropIndex(
                name: "IX_Dynamic_AppGrant_ModuleId_GroupId_Action",
                table: "Dynamic_AppGrant");

            migrationBuilder.AddColumn<long>(
                name: "SubjectDepartmentFieldId",
                table: "Dynamic_Module",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SubjectPersonFieldId",
                table: "Dynamic_Module",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MineOnly",
                table: "Dynamic_ListView",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddPrimaryKey(
                name: "PK_Dynamic_ModuleActionScope",
                table: "Dynamic_ModuleActionScope",
                columns: new[] { "ModuleId", "GroupId", "Action", "Scope" });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_AppGrant_ModuleId_GroupId_Action_Scope",
                table: "Dynamic_AppGrant",
                columns: new[] { "ModuleId", "GroupId", "Action", "Scope" },
                unique: true,
                filter: "\"AppId\" IS NULL");
        }

        /// <inheritdoc />
        // 降版限制（HRM 設計 §8.6 第 18 點）：存入同一群組、同一動作的多個範圍後，恢復三欄主鍵與唯一索引會因重複而失敗；
        // 回退請用升級前的備份還原，不要靠 Down，也不要任意挑一列壓縮授權。
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "PK_Dynamic_ModuleActionScope",
                table: "Dynamic_ModuleActionScope");

            migrationBuilder.DropIndex(
                name: "IX_Dynamic_AppGrant_ModuleId_GroupId_Action_Scope",
                table: "Dynamic_AppGrant");

            migrationBuilder.DropColumn(
                name: "SubjectDepartmentFieldId",
                table: "Dynamic_Module");

            migrationBuilder.DropColumn(
                name: "SubjectPersonFieldId",
                table: "Dynamic_Module");

            migrationBuilder.DropColumn(
                name: "MineOnly",
                table: "Dynamic_ListView");

            migrationBuilder.AddPrimaryKey(
                name: "PK_Dynamic_ModuleActionScope",
                table: "Dynamic_ModuleActionScope",
                columns: new[] { "ModuleId", "GroupId", "Action" });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_AppGrant_ModuleId_GroupId_Action",
                table: "Dynamic_AppGrant",
                columns: new[] { "ModuleId", "GroupId", "Action" },
                unique: true,
                filter: "\"AppId\" IS NULL");
        }
    }
}
