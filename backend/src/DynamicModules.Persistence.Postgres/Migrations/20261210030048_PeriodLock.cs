using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DynamicModules.Persistence.Postgres.Migrations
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
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Code = table.Column<string>(type: "text", maxLength: 40, nullable: false, collation: "C"),
                    NameI18n = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    LockedThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    AllowOpenRecords = table.Column<bool>(type: "boolean", nullable: false),
                    AppId = table.Column<long>(type: "bigint", nullable: true),
                    RowVersion = table.Column<string>(type: "text", maxLength: 36, nullable: false, collation: "C"),
                    CreatedUserId = table.Column<string>(type: "text", maxLength: 50, nullable: false, collation: "C"),
                    CreatedTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    ModifiedUserId = table.Column<string>(type: "text", maxLength: 50, nullable: true, collation: "C"),
                    ModifiedTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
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
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    UserGroupId = table.Column<long>(type: "bigint", nullable: false),
                    CanLock = table.Column<bool>(type: "boolean", nullable: false),
                    CanUnlock = table.Column<bool>(type: "boolean", nullable: false)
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
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    Action = table.Column<string>(type: "text", maxLength: 10, nullable: false, collation: "C"),
                    FromDate = table.Column<DateOnly>(type: "date", nullable: true),
                    ToDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Reason = table.Column<string>(type: "text", maxLength: 500, nullable: true, collation: "C"),
                    UserId = table.Column<string>(type: "text", maxLength: 50, nullable: false, collation: "C"),
                    CreatedTime = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    OperationId = table.Column<string>(type: "text", maxLength: 64, nullable: true, collation: "C")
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
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    ModuleId = table.Column<long>(type: "bigint", nullable: false),
                    DateFieldId = table.Column<long>(type: "bigint", nullable: false),
                    OpenStateOptionIds = table.Column<string>(type: "text", nullable: false, collation: "C")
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
