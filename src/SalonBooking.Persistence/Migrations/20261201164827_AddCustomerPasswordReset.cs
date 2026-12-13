using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalonBooking.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerPasswordReset : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ResetCodeHash",
                table: "CustomerOnboardings",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ResetConsumedAt",
                table: "CustomerOnboardings",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ResetExpiresAt",
                table: "CustomerOnboardings",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ResetFailedAttempts",
                table: "CustomerOnboardings",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ResetRequestCount",
                table: "CustomerOnboardings",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "ResetRequestedAt",
                table: "CustomerOnboardings",
                type: "datetime2",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ResetCodeHash",
                table: "CustomerOnboardings");

            migrationBuilder.DropColumn(
                name: "ResetConsumedAt",
                table: "CustomerOnboardings");

            migrationBuilder.DropColumn(
                name: "ResetExpiresAt",
                table: "CustomerOnboardings");

            migrationBuilder.DropColumn(
                name: "ResetFailedAttempts",
                table: "CustomerOnboardings");

            migrationBuilder.DropColumn(
                name: "ResetRequestCount",
                table: "CustomerOnboardings");

            migrationBuilder.DropColumn(
                name: "ResetRequestedAt",
                table: "CustomerOnboardings");
        }
    }
}
