using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalonBooking.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AlignAppointmentScheduleProposalOptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AppointmentScheduleProposalLines_AppointmentScheduleProposals_AppointmentScheduleProposalId",
                table: "AppointmentScheduleProposalLines");

            migrationBuilder.DropIndex(
                name: "IX_AppointmentScheduleProposalLines_AppointmentScheduleProposalId",
                table: "AppointmentScheduleProposalLines");

            migrationBuilder.RenameColumn(
                name: "AppointmentScheduleProposalId",
                table: "AppointmentScheduleProposalLines",
                newName: "AppointmentScheduleProposalOptionId");

            migrationBuilder.AlterColumn<long>(
                name: "ProposedByUserId",
                table: "AppointmentScheduleProposals",
                type: "bigint",
                nullable: true,
                oldClrType: typeof(long),
                oldType: "bigint");

            migrationBuilder.CreateTable(
                name: "AppointmentScheduleProposalOptions",
                columns: table => new
                {
                    AppointmentScheduleProposalOptionId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    BranchId = table.Column<long>(type: "bigint", nullable: false),
                    AppointmentScheduleProposalId = table.Column<long>(type: "bigint", nullable: false),
                    OptionNumber = table.Column<int>(type: "int", nullable: false),
                    UsesPreferredStylist = table.Column<bool>(type: "bit", nullable: false),
                    DayDifference = table.Column<int>(type: "int", nullable: false),
                    MinuteDifference = table.Column<int>(type: "int", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    CreatedDate = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CreatedBy = table.Column<long>(type: "bigint", nullable: true),
                    ModifiedDate = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ModifiedBy = table.Column<long>(type: "bigint", nullable: true),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    TenantId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppointmentScheduleProposalOptions", x => x.AppointmentScheduleProposalOptionId);
                    table.ForeignKey(
                        name: "FK_AppointmentScheduleProposalOptions_AppointmentScheduleProposals_AppointmentScheduleProposalId",
                        column: x => x.AppointmentScheduleProposalId,
                        principalTable: "AppointmentScheduleProposals",
                        principalColumn: "AppointmentScheduleProposalId");
                });

            migrationBuilder.CreateIndex(
                name: "IX_AppointmentScheduleProposalLines_AppointmentScheduleProposalOptionId_AppointmentServiceId",
                table: "AppointmentScheduleProposalLines",
                columns: new[] { "AppointmentScheduleProposalOptionId", "AppointmentServiceId" });

            migrationBuilder.CreateIndex(
                name: "IX_AppointmentScheduleProposalOptions_AppointmentScheduleProposalId_OptionNumber",
                table: "AppointmentScheduleProposalOptions",
                columns: new[] { "AppointmentScheduleProposalId", "OptionNumber" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_AppointmentScheduleProposalLines_AppointmentScheduleProposalOptions_AppointmentScheduleProposalOptionId",
                table: "AppointmentScheduleProposalLines",
                column: "AppointmentScheduleProposalOptionId",
                principalTable: "AppointmentScheduleProposalOptions",
                principalColumn: "AppointmentScheduleProposalOptionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AppointmentScheduleProposalLines_AppointmentScheduleProposalOptions_AppointmentScheduleProposalOptionId",
                table: "AppointmentScheduleProposalLines");

            migrationBuilder.DropTable(
                name: "AppointmentScheduleProposalOptions");

            migrationBuilder.DropIndex(
                name: "IX_AppointmentScheduleProposalLines_AppointmentScheduleProposalOptionId_AppointmentServiceId",
                table: "AppointmentScheduleProposalLines");

            migrationBuilder.RenameColumn(
                name: "AppointmentScheduleProposalOptionId",
                table: "AppointmentScheduleProposalLines",
                newName: "AppointmentScheduleProposalId");

            migrationBuilder.AlterColumn<long>(
                name: "ProposedByUserId",
                table: "AppointmentScheduleProposals",
                type: "bigint",
                nullable: false,
                defaultValue: 0L,
                oldClrType: typeof(long),
                oldType: "bigint",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AppointmentScheduleProposalLines_AppointmentScheduleProposalId",
                table: "AppointmentScheduleProposalLines",
                column: "AppointmentScheduleProposalId");

            migrationBuilder.AddForeignKey(
                name: "FK_AppointmentScheduleProposalLines_AppointmentScheduleProposals_AppointmentScheduleProposalId",
                table: "AppointmentScheduleProposalLines",
                column: "AppointmentScheduleProposalId",
                principalTable: "AppointmentScheduleProposals",
                principalColumn: "AppointmentScheduleProposalId");
        }
    }
}
