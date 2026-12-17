using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DeployAI.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformDnsRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "platform_dns_records",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DeployTargetId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Label = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                    Hostname = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    ZoneId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    RecordId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Address = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_platform_dns_records", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_platform_dns_records_DeployTargetId",
                table: "platform_dns_records",
                column: "DeployTargetId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_platform_dns_records_Hostname",
                table: "platform_dns_records",
                column: "Hostname",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_platform_dns_records_Label",
                table: "platform_dns_records",
                column: "Label",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "platform_dns_records");
        }
    }
}
