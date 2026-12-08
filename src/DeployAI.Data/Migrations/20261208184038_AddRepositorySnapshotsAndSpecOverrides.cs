using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAI.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRepositorySnapshotsAndSpecOverrides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "repository_snapshots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    RepoFullName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    CommitSha = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    RequestedRef = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    SnapshotJson = table.Column<string>(type: "text", nullable: false),
                    DetectionResultJson = table.Column<string>(type: "text", nullable: true),
                    DetectionPipelineVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Truncated = table.Column<bool>(type: "boolean", nullable: false),
                    RequestsSpent = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastUsedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repository_snapshots", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "spec_overrides",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    UnitPath = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Field = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Value = table.Column<string>(type: "text", nullable: false),
                    EvidenceFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SetBy = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SetAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_spec_overrides", x => x.Id);
                    table.ForeignKey(
                        name: "FK_spec_overrides_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_repository_snapshots_LastUsedAt",
                table: "repository_snapshots",
                column: "LastUsedAt");

            migrationBuilder.CreateIndex(
                name: "IX_repository_snapshots_RepoFullName_CommitSha",
                table: "repository_snapshots",
                columns: new[] { "RepoFullName", "CommitSha" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_spec_overrides_ProjectId_UnitPath_Field",
                table: "spec_overrides",
                columns: new[] { "ProjectId", "UnitPath", "Field" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "repository_snapshots");

            migrationBuilder.DropTable(
                name: "spec_overrides");
        }
    }
}
