using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Data.Migrations
{
    /// <inheritdoc />
    public partial class RemoveProxyProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AgentTasks_ProxyProfiles_ProxyProfile",
                table: "AgentTasks");

            migrationBuilder.DropForeignKey(
                name: "FK_TaskRuns_ProxyProfiles_ProxyProfile",
                table: "TaskRuns");

            migrationBuilder.DropTable(
                name: "ProxyProfiles");

            migrationBuilder.DropIndex(
                name: "IX_TaskRuns_ProxyProfile",
                table: "TaskRuns");

            migrationBuilder.DropIndex(
                name: "IX_AgentTasks_ProxyProfile",
                table: "AgentTasks");

            migrationBuilder.DropColumn(
                name: "ProxyProfile",
                table: "TaskRuns");

            migrationBuilder.DropColumn(
                name: "ProxyProfile",
                table: "AgentTasks");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProxyProfile",
                table: "TaskRuns",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "default");

            migrationBuilder.AddColumn<string>(
                name: "ProxyProfile",
                table: "AgentTasks",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "default");

            migrationBuilder.CreateTable(
                name: "ProxyProfiles",
                columns: table => new
                {
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    ExpectedExitCidr = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ExpectedExitIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    ProxyPort = table.Column<int>(type: "integer", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProxyProfiles", x => x.Name);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_ProxyProfile",
                table: "TaskRuns",
                column: "ProxyProfile");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_ProxyProfile",
                table: "AgentTasks",
                column: "ProxyProfile");

            migrationBuilder.CreateIndex(
                name: "IX_ProxyProfiles_ProxyPort",
                table: "ProxyProfiles",
                column: "ProxyPort",
                unique: true);

            migrationBuilder.Sql("""
                INSERT INTO "ProxyProfiles" ("Name", "ProxyPort", "IsEnabled", "Description")
                VALUES ('default', 10801, TRUE, 'Default sing-box proxy profile (port 10801).')
                ON CONFLICT ("Name") DO NOTHING;
                """);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTasks_ProxyProfiles_ProxyProfile",
                table: "AgentTasks",
                column: "ProxyProfile",
                principalTable: "ProxyProfiles",
                principalColumn: "Name",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_TaskRuns_ProxyProfiles_ProxyProfile",
                table: "TaskRuns",
                column: "ProxyProfile",
                principalTable: "ProxyProfiles",
                principalColumn: "Name",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
