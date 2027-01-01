using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAgentTaskHarnessSessionId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "HarnessSessionId",
                table: "AgentTasks",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_AgentTasks_HarnessSessionId_NotBlank",
                table: "AgentTasks",
                sql: "\"HarnessSessionId\" IS NULL OR btrim(\"HarnessSessionId\") <> ''");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_AgentTasks_HarnessSessionId_NotBlank",
                table: "AgentTasks");

            migrationBuilder.DropColumn(
                name: "HarnessSessionId",
                table: "AgentTasks");
        }
    }
}
