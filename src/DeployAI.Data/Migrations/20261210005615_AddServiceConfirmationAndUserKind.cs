using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAI.Data.Migrations
{
    /// <summary>
    /// Plan item 3.12. Deliberately no backfill: <c>AppModelService</c> confirms every target-made
    /// service on every sync, so existing projects are confirmed on their next deploy — a one-shot
    /// UPDATE here would reach only the rows that existed when it ran.
    /// </summary>
    public partial class AddServiceConfirmationAndUserKind : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ConfirmedAt",
                table: "services",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UserKind",
                table: "services",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ConfirmedAt",
                table: "services");

            migrationBuilder.DropColumn(
                name: "UserKind",
                table: "services");
        }
    }
}
