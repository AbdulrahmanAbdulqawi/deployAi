using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAI.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddReleaseModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_deployment_targets_DeployTargetId",
                table: "deployment_targets");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AutoDeployPausedAt",
                table: "projects",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AutoDeployPausedByRollback",
                table: "projects",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "EnvHash",
                table: "deployment_targets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "EnvSnapshotEncrypted",
                table: "deployment_targets",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailureReason",
                table: "deployment_targets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ImageTag",
                table: "deployment_targets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProvenanceJson",
                table: "deployment_targets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SettingsHash",
                table: "deployment_targets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SkipReason",
                table: "deployment_targets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Stage",
                table: "deployment_targets",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CurrentReleaseId",
                table: "deploy_targets",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_deployment_targets_DeployTargetId_Stage",
                table: "deployment_targets",
                columns: new[] { "DeployTargetId", "Stage" });

            migrationBuilder.CreateIndex(
                name: "IX_deploy_targets_CurrentReleaseId",
                table: "deploy_targets",
                column: "CurrentReleaseId");

            migrationBuilder.AddForeignKey(
                name: "FK_deploy_targets_deployment_targets_CurrentReleaseId",
                table: "deploy_targets",
                column: "CurrentReleaseId",
                principalTable: "deployment_targets",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_deploy_targets_deployment_targets_CurrentReleaseId",
                table: "deploy_targets");

            migrationBuilder.DropIndex(
                name: "IX_deployment_targets_DeployTargetId_Stage",
                table: "deployment_targets");

            migrationBuilder.DropIndex(
                name: "IX_deploy_targets_CurrentReleaseId",
                table: "deploy_targets");

            migrationBuilder.DropColumn(
                name: "AutoDeployPausedAt",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "AutoDeployPausedByRollback",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "EnvHash",
                table: "deployment_targets");

            migrationBuilder.DropColumn(
                name: "EnvSnapshotEncrypted",
                table: "deployment_targets");

            migrationBuilder.DropColumn(
                name: "FailureReason",
                table: "deployment_targets");

            migrationBuilder.DropColumn(
                name: "ImageTag",
                table: "deployment_targets");

            migrationBuilder.DropColumn(
                name: "ProvenanceJson",
                table: "deployment_targets");

            migrationBuilder.DropColumn(
                name: "SettingsHash",
                table: "deployment_targets");

            migrationBuilder.DropColumn(
                name: "SkipReason",
                table: "deployment_targets");

            migrationBuilder.DropColumn(
                name: "Stage",
                table: "deployment_targets");

            migrationBuilder.DropColumn(
                name: "CurrentReleaseId",
                table: "deploy_targets");

            migrationBuilder.CreateIndex(
                name: "IX_deployment_targets_DeployTargetId",
                table: "deployment_targets",
                column: "DeployTargetId");
        }
    }
}
