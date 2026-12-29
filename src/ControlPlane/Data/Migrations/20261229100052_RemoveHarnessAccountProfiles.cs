using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Data.Migrations
{
    /// <inheritdoc />
    public partial class RemoveHarnessAccountProfiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AgentTasks_HarnessAccountProfiles_HarnessProfileId",
                table: "AgentTasks");

            migrationBuilder.DropForeignKey(
                name: "FK_TaskRuns_HarnessAccountProfiles_HarnessProfileId",
                table: "TaskRuns");

            migrationBuilder.DropTable(
                name: "HarnessAccountProfiles");

            migrationBuilder.DropIndex(
                name: "IX_TaskRuns_HarnessProfileId",
                table: "TaskRuns");

            migrationBuilder.DropIndex(
                name: "IX_AgentTasks_HarnessProfileId",
                table: "AgentTasks");

            migrationBuilder.DropColumn(
                name: "HarnessProfileId",
                table: "TaskRuns");

            migrationBuilder.DropColumn(
                name: "HarnessProfileId",
                table: "AgentTasks");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "HarnessProfileId",
                table: "TaskRuns",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "HarnessProfileId",
                table: "AgentTasks",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "HarnessAccountProfiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CooldownUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    HarnessType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    SessionStateEncrypted = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StatusReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HarnessAccountProfiles", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_HarnessProfileId",
                table: "TaskRuns",
                column: "HarnessProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_HarnessProfileId",
                table: "AgentTasks",
                column: "HarnessProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_HarnessAccountProfiles_HarnessType_Status",
                table: "HarnessAccountProfiles",
                columns: new[] { "HarnessType", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_HarnessAccountProfiles_Name",
                table: "HarnessAccountProfiles",
                column: "Name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_AgentTasks_HarnessAccountProfiles_HarnessProfileId",
                table: "AgentTasks",
                column: "HarnessProfileId",
                principalTable: "HarnessAccountProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_TaskRuns_HarnessAccountProfiles_HarnessProfileId",
                table: "TaskRuns",
                column: "HarnessProfileId",
                principalTable: "HarnessAccountProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }
    }
}
