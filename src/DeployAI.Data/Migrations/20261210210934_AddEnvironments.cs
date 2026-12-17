using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAI.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEnvironments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CoolifyEnvironmentName",
                table: "environments",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CoolifyEnvironmentUuid",
                table: "environments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ExpiresAt",
                table: "environments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HeadBranch",
                table: "environments",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HeadSha",
                table: "environments",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PullRequestNumber",
                table: "environments",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RemovedAt",
                table: "environments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UpdatedAt",
                table: "environments",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<Guid>(
                name: "EnvironmentId",
                table: "deployments",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_deployments_EnvironmentId",
                table: "deployments",
                column: "EnvironmentId");

            migrationBuilder.AddForeignKey(
                name: "FK_deployments_environments_EnvironmentId",
                table: "deployments",
                column: "EnvironmentId",
                principalTable: "environments",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            // Plan item 5.1, data step. Every project gets a production environment now, not only the ones
            // deployed again: the app model's every-deploy ensure reaches a project only when it deploys,
            // and one that never does would otherwise have no environment at all. The ensure still runs
            // every deploy and fills anything this step could not (a Coolify uuid recorded later).
            // Values mirror AppModelService: name/kind "production", state "active".
            migrationBuilder.Sql("""
                UPDATE environments SET "UpdatedAt" = "CreatedAt";

                INSERT INTO environments ("Id", "ProjectId", "Name", "Kind", "State", "CreatedAt", "UpdatedAt")
                SELECT gen_random_uuid(), p."Id", 'production', 'production', 'active', now(), now()
                FROM projects p
                WHERE NOT EXISTS (
                    SELECT 1 FROM environments e WHERE e."ProjectId" = p."Id" AND e."Name" = 'production');

                UPDATE environments e SET "CoolifyEnvironmentName" = 'production'
                WHERE e."Name" = 'production' AND e."CoolifyEnvironmentName" IS NULL
                  AND EXISTS (
                    SELECT 1 FROM deploy_targets t
                    WHERE t."ProjectId" = e."ProjectId" AND t."ProviderName" = 'coolify' AND t."RemovedAt" IS NULL);

                UPDATE environments e SET "CoolifyEnvironmentUuid" = s.uuid
                FROM (
                    SELECT t."ProjectId", MIN(t."CoolifyEnvironmentUuid") AS uuid
                    FROM deploy_targets t
                    WHERE t."ProviderName" = 'coolify' AND t."RemovedAt" IS NULL
                      AND COALESCE(t."CoolifyEnvironmentUuid", '') <> ''
                    GROUP BY t."ProjectId"
                    HAVING COUNT(DISTINCT t."CoolifyEnvironmentUuid") = 1) s
                WHERE e."ProjectId" = s."ProjectId" AND e."Name" = 'production' AND e."CoolifyEnvironmentUuid" IS NULL;

                UPDATE deploy_targets t SET "EnvironmentId" = e."Id"
                FROM environments e
                WHERE t."EnvironmentId" IS NULL AND e."ProjectId" = t."ProjectId" AND e."Name" = 'production';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_deployments_environments_EnvironmentId",
                table: "deployments");

            migrationBuilder.DropIndex(
                name: "IX_deployments_EnvironmentId",
                table: "deployments");

            migrationBuilder.DropColumn(
                name: "CoolifyEnvironmentName",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "CoolifyEnvironmentUuid",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "ExpiresAt",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "HeadBranch",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "HeadSha",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "PullRequestNumber",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "RemovedAt",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "UpdatedAt",
                table: "environments");

            migrationBuilder.DropColumn(
                name: "EnvironmentId",
                table: "deployments");
        }
    }
}
