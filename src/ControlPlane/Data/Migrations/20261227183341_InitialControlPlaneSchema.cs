using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ControlPlane.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialControlPlaneSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HarnessAccountProfiles",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    HarnessType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CooldownUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    SessionStateEncrypted = table.Column<string>(type: "text", nullable: true),
                    StatusReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HarnessAccountProfiles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProxyProfiles",
                columns: table => new
                {
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ProxyPort = table.Column<int>(type: "integer", nullable: false),
                    ExpectedExitIp = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ExpectedExitCidr = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    IsEnabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProxyProfiles", x => x.Name);
                });

            migrationBuilder.CreateTable(
                name: "AgentTasks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Prompt = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RepositoryUrl = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    BranchName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PvcName = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: true),
                    ProxyProfile = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    HarnessType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    HarnessProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTasks", x => x.Id);
                    table.CheckConstraint("CK_AgentTasks_PvcName_NotBlank", "\"PvcName\" IS NULL OR btrim(\"PvcName\") <> ''");
                    table.ForeignKey(
                        name: "FK_AgentTasks_HarnessAccountProfiles_HarnessProfileId",
                        column: x => x.HarnessProfileId,
                        principalTable: "HarnessAccountProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AgentTasks_ProxyProfiles_ProxyProfile",
                        column: x => x.ProxyProfile,
                        principalTable: "ProxyProfiles",
                        principalColumn: "Name",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TaskRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    PodName = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: true),
                    PvcName = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: true),
                    ProxyProfile = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    HarnessType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    HarnessProfileId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    LastSequence = table.Column<long>(type: "bigint", nullable: false),
                    Summary = table.Column<string>(type: "text", nullable: true),
                    ErrorCode = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ErrorMessage = table.Column<string>(type: "text", nullable: true),
                    ClaimedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastHeartbeatAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskRuns", x => x.Id);
                    table.CheckConstraint("CK_TaskRuns_PvcName_NotBlank", "\"PvcName\" IS NULL OR btrim(\"PvcName\") <> ''");
                    table.ForeignKey(
                        name: "FK_TaskRuns_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TaskRuns_HarnessAccountProfiles_HarnessProfileId",
                        column: x => x.HarnessProfileId,
                        principalTable: "HarnessAccountProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_TaskRuns_ProxyProfiles_ProxyProfile",
                        column: x => x.ProxyProfile,
                        principalTable: "ProxyProfiles",
                        principalColumn: "Name",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TaskMessages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    TaskId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Sequence = table.Column<long>(type: "bigint", nullable: true),
                    EventId = table.Column<Guid>(type: "uuid", nullable: true),
                    Content = table.Column<string>(type: "text", nullable: false),
                    MetadataJson = table.Column<string>(type: "jsonb", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskMessages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskMessages_AgentTasks_TaskId",
                        column: x => x.TaskId,
                        principalTable: "AgentTasks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TaskMessages_TaskRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "TaskRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_CreatedAt",
                table: "AgentTasks",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_HarnessProfileId",
                table: "AgentTasks",
                column: "HarnessProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_PendingQueue",
                table: "AgentTasks",
                columns: new[] { "CreatedAt", "Id" },
                filter: "\"Status\" = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_ProxyProfile",
                table: "AgentTasks",
                column: "ProxyProfile");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_PvcName",
                table: "AgentTasks",
                column: "PvcName");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTasks_Status",
                table: "AgentTasks",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_HarnessAccountProfiles_HarnessType_Status",
                table: "HarnessAccountProfiles",
                columns: new[] { "HarnessType", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_HarnessAccountProfiles_Name",
                table: "HarnessAccountProfiles",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProxyProfiles_ProxyPort",
                table: "ProxyProfiles",
                column: "ProxyPort",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskMessages_EventId",
                table: "TaskMessages",
                column: "EventId",
                unique: true,
                filter: "\"EventId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TaskMessages_RunId_Sequence",
                table: "TaskMessages",
                columns: new[] { "RunId", "Sequence" },
                unique: true,
                filter: "\"RunId\" IS NOT NULL AND \"Sequence\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TaskMessages_TaskId_CreatedAt",
                table: "TaskMessages",
                columns: new[] { "TaskId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_ActivePvcName",
                table: "TaskRuns",
                column: "PvcName",
                unique: true,
                filter: "\"PvcName\" IS NOT NULL AND \"Status\" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_ActiveTaskId",
                table: "TaskRuns",
                column: "TaskId",
                unique: true,
                filter: "\"Status\" NOT IN ('Completed', 'Failed', 'Cancelled', 'TimedOut')");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_HarnessProfileId",
                table: "TaskRuns",
                column: "HarnessProfileId");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_PodName",
                table: "TaskRuns",
                column: "PodName");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_ProxyProfile",
                table: "TaskRuns",
                column: "ProxyProfile");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_Status",
                table: "TaskRuns",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_TaskRuns_TaskId_StartedAt",
                table: "TaskRuns",
                columns: new[] { "TaskId", "StartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TaskMessages");

            migrationBuilder.DropTable(
                name: "TaskRuns");

            migrationBuilder.DropTable(
                name: "AgentTasks");

            migrationBuilder.DropTable(
                name: "HarnessAccountProfiles");

            migrationBuilder.DropTable(
                name: "ProxyProfiles");
        }
    }
}
