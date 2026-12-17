using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAI.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddServicesAndEnvironments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CoolifyDestinationUuid",
                table: "deploy_targets",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolifyEnvironmentUuid",
                table: "deploy_targets",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolifyProjectUuid",
                table: "deploy_targets",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolifyServerUuid",
                table: "deploy_targets",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "EnvironmentId",
                table: "deploy_targets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ServiceId",
                table: "deploy_targets",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "environments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_environments", x => x.Id);
                    table.ForeignKey(
                        name: "FK_environments_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "services",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UnitPath = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Origin = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProcessName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    StartCommand = table.Column<string>(type: "text", nullable: true),
                    CronSchedule = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    EnvBindingsJson = table.Column<string>(type: "text", nullable: false, defaultValue: "[]"),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_services", x => x.Id);
                    table.ForeignKey(
                        name: "FK_services_projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_deploy_targets_EnvironmentId",
                table: "deploy_targets",
                column: "EnvironmentId");

            migrationBuilder.CreateIndex(
                name: "IX_deploy_targets_ServiceId",
                table: "deploy_targets",
                column: "ServiceId");

            migrationBuilder.CreateIndex(
                name: "IX_environments_ProjectId_Name",
                table: "environments",
                columns: new[] { "ProjectId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_services_ProjectId_Name",
                table: "services",
                columns: new[] { "ProjectId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_services_ProjectId_UnitPath_ProcessName",
                table: "services",
                columns: new[] { "ProjectId", "UnitPath", "ProcessName" });

            migrationBuilder.AddForeignKey(
                name: "FK_deploy_targets_environments_EnvironmentId",
                table: "deploy_targets",
                column: "EnvironmentId",
                principalTable: "environments",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_deploy_targets_services_ServiceId",
                table: "deploy_targets",
                column: "ServiceId",
                principalTable: "services",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_deploy_targets_environments_EnvironmentId",
                table: "deploy_targets");

            migrationBuilder.DropForeignKey(
                name: "FK_deploy_targets_services_ServiceId",
                table: "deploy_targets");

            migrationBuilder.DropTable(
                name: "environments");

            migrationBuilder.DropTable(
                name: "services");

            migrationBuilder.DropIndex(
                name: "IX_deploy_targets_EnvironmentId",
                table: "deploy_targets");

            migrationBuilder.DropIndex(
                name: "IX_deploy_targets_ServiceId",
                table: "deploy_targets");

            migrationBuilder.DropColumn(
                name: "CoolifyDestinationUuid",
                table: "deploy_targets");

            migrationBuilder.DropColumn(
                name: "CoolifyEnvironmentUuid",
                table: "deploy_targets");

            migrationBuilder.DropColumn(
                name: "CoolifyProjectUuid",
                table: "deploy_targets");

            migrationBuilder.DropColumn(
                name: "CoolifyServerUuid",
                table: "deploy_targets");

            migrationBuilder.DropColumn(
                name: "EnvironmentId",
                table: "deploy_targets");

            migrationBuilder.DropColumn(
                name: "ServiceId",
                table: "deploy_targets");
        }
    }
}
