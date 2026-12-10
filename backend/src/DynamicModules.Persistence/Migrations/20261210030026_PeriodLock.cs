using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DynamicModules.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PeriodLock : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Dynamic_PeriodLockGroup",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Code = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    NameI18n = table.Column<string>(type: "TEXT", nullable: false),
                    LockedThrough = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    AllowOpenRecords = table.Column<bool>(type: "INTEGER", nullable: false),
                    AppId = table.Column<long>(type: "INTEGER", nullable: true),
                    RowVersion = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    CreatedUserId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    CreatedTime = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedUserId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                    ModifiedTime = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_PeriodLockGroup", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Dynamic_PeriodLockGroup_Dynamic_App_AppId",
                        column: x => x.AppId,
                        principalTable: "Dynamic_App",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Dynamic_PeriodLockGrant",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GroupId = table.Column<long>(type: "INTEGER", nullable: false),
                    UserGroupId = table.Column<long>(type: "INTEGER", nullable: false),
                    CanLock = table.Column<bool>(type: "INTEGER", nullable: false),
                    CanUnlock = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_PeriodLockGrant", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Dynamic_PeriodLockGrant_Dynamic_PeriodLockGroup_GroupId",
                        column: x => x.GroupId,
                        principalTable: "Dynamic_PeriodLockGroup",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Dynamic_PeriodLockHistory",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GroupId = table.Column<long>(type: "INTEGER", nullable: false),
                    Action = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    FromDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    ToDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    CreatedTime = table.Column<DateTime>(type: "TEXT", nullable: false),
                    OperationId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_PeriodLockHistory", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Dynamic_PeriodLockHistory_Dynamic_PeriodLockGroup_GroupId",
                        column: x => x.GroupId,
                        principalTable: "Dynamic_PeriodLockGroup",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Dynamic_PeriodLockMember",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GroupId = table.Column<long>(type: "INTEGER", nullable: false),
                    ModuleId = table.Column<long>(type: "INTEGER", nullable: false),
                    DateFieldId = table.Column<long>(type: "INTEGER", nullable: false),
                    OpenStateOptionIds = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Dynamic_PeriodLockMember", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Dynamic_PeriodLockMember_Dynamic_Field_DateFieldId",
                        column: x => x.DateFieldId,
                        principalTable: "Dynamic_Field",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Dynamic_PeriodLockMember_Dynamic_Module_ModuleId",
                        column: x => x.ModuleId,
                        principalTable: "Dynamic_Module",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Dynamic_PeriodLockMember_Dynamic_PeriodLockGroup_GroupId",
                        column: x => x.GroupId,
                        principalTable: "Dynamic_PeriodLockGroup",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PeriodLockGrant_GroupId_UserGroupId",
                table: "Dynamic_PeriodLockGrant",
                columns: new[] { "GroupId", "UserGroupId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PeriodLockGrant_UserGroupId",
                table: "Dynamic_PeriodLockGrant",
                column: "UserGroupId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PeriodLockGroup_AppId",
                table: "Dynamic_PeriodLockGroup",
                column: "AppId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PeriodLockGroup_Code",
                table: "Dynamic_PeriodLockGroup",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PeriodLockHistory_GroupId_Id",
                table: "Dynamic_PeriodLockHistory",
                columns: new[] { "GroupId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PeriodLockMember_DateFieldId",
                table: "Dynamic_PeriodLockMember",
                column: "DateFieldId");

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PeriodLockMember_GroupId_ModuleId",
                table: "Dynamic_PeriodLockMember",
                columns: new[] { "GroupId", "ModuleId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Dynamic_PeriodLockMember_ModuleId",
                table: "Dynamic_PeriodLockMember",
                column: "ModuleId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Dynamic_PeriodLockGrant");

            migrationBuilder.DropTable(
                name: "Dynamic_PeriodLockHistory");

            migrationBuilder.DropTable(
                name: "Dynamic_PeriodLockMember");

            migrationBuilder.DropTable(
                name: "Dynamic_PeriodLockGroup");
        }
    }
}
