using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Data.Migrations
{
    /// <inheritdoc />
    public partial class RenamePvcAndPodToVolumeAndSandbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TaskRuns_ActivePvcName",
                table: "TaskRuns");

            migrationBuilder.DropCheckConstraint(
                name: "CK_TaskRuns_PvcName_NotBlank",
                table: "TaskRuns");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AgentTasks_PvcName_NotBlank",
                table: "AgentTasks");

            migrationBuilder.RenameColumn(
                name: "PvcName",
                table: "TaskRuns",
                newName: "VolumeId");

            migrationBuilder.RenameColumn(
                name: "PodName",
                table: "TaskRuns",
                newName: "SandboxId");

            migrationBuilder.RenameIndex(
                name: "IX_TaskRuns_PodName",
                table: "TaskRuns",
                newName: "IX_TaskRuns_SandboxId");

            migrationBuilder.RenameColumn(
                name: "PvcName",
                table: "AgentTasks",
                newName: "VolumeId");

            migrationBuilder.RenameIndex(
                name: "IX_AgentTasks_PvcName",
                table: "AgentTasks",
                newName: "IX_AgentTasks_VolumeId");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_ActiveVolumeId",
                table: "TaskRuns",
                column: "VolumeId",
                unique: true,
                filter: "\"VolumeId\" IS NOT NULL AND \"Status\" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_TaskRuns_VolumeId_NotBlank",
                table: "TaskRuns",
                sql: "\"VolumeId\" IS NULL OR btrim(\"VolumeId\") <> ''");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AgentTasks_VolumeId_NotBlank",
                table: "AgentTasks",
                sql: "\"VolumeId\" IS NULL OR btrim(\"VolumeId\") <> ''");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TaskRuns_ActiveVolumeId",
                table: "TaskRuns");

            migrationBuilder.DropCheckConstraint(
                name: "CK_TaskRuns_VolumeId_NotBlank",
                table: "TaskRuns");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AgentTasks_VolumeId_NotBlank",
                table: "AgentTasks");

            migrationBuilder.RenameColumn(
                name: "VolumeId",
                table: "TaskRuns",
                newName: "PvcName");

            migrationBuilder.RenameColumn(
                name: "SandboxId",
                table: "TaskRuns",
                newName: "PodName");

            migrationBuilder.RenameIndex(
                name: "IX_TaskRuns_SandboxId",
                table: "TaskRuns",
                newName: "IX_TaskRuns_PodName");

            migrationBuilder.RenameColumn(
                name: "VolumeId",
                table: "AgentTasks",
                newName: "PvcName");

            migrationBuilder.RenameIndex(
                name: "IX_AgentTasks_VolumeId",
                table: "AgentTasks",
                newName: "IX_AgentTasks_PvcName");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_ActivePvcName",
                table: "TaskRuns",
                column: "PvcName",
                unique: true,
                filter: "\"PvcName\" IS NOT NULL AND \"Status\" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_TaskRuns_PvcName_NotBlank",
                table: "TaskRuns",
                sql: "\"PvcName\" IS NULL OR btrim(\"PvcName\") <> ''");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AgentTasks_PvcName_NotBlank",
                table: "AgentTasks",
                sql: "\"PvcName\" IS NULL OR btrim(\"PvcName\") <> ''");
        }
    }
}
