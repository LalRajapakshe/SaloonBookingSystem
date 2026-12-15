using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SalonBooking.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAppointmentScheduleProposals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AppointmentScheduleProposals",
                columns: table => new
                {
                    AppointmentScheduleProposalId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    BranchId = table.Column<long>(type: "bigint", nullable: false),
                    AppointmentId = table.Column<long>(type: "bigint", nullable: false),
                    ProposedByUserId = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    ProposedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RespondedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CustomerResponseNote = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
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
                    table.PrimaryKey("PK_AppointmentScheduleProposals", x => x.AppointmentScheduleProposalId);
                    table.ForeignKey(
                        name: "FK_AppointmentScheduleProposals_Appointments_AppointmentId",
                        column: x => x.AppointmentId,
                        principalTable: "Appointments",
                        principalColumn: "AppointmentId");
                });

            migrationBuilder.CreateTable(
                name: "AppointmentScheduleProposalLines",
                columns: table => new
                {
                    AppointmentScheduleProposalLineId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    BranchId = table.Column<long>(type: "bigint", nullable: false),
                    AppointmentScheduleProposalId = table.Column<long>(type: "bigint", nullable: false),
                    AppointmentServiceId = table.Column<long>(type: "bigint", nullable: false),
                    PreviousEmployeeId = table.Column<long>(type: "bigint", nullable: true),
                    PreviousStartTime = table.Column<DateTime>(type: "datetime2", nullable: true),
                    PreviousEndTime = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ProposedEmployeeId = table.Column<long>(type: "bigint", nullable: false),
                    ProposedStartTime = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ProposedEndTime = table.Column<DateTime>(type: "datetime2", nullable: false),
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
                    table.PrimaryKey("PK_AppointmentScheduleProposalLines", x => x.AppointmentScheduleProposalLineId);
                    table.CheckConstraint("CK_AppointmentScheduleProposalLine_PreviousTime", "([PreviousStartTime] IS NULL AND [PreviousEndTime] IS NULL) OR ([PreviousStartTime] IS NOT NULL AND [PreviousEndTime] IS NOT NULL AND [PreviousEndTime] > [PreviousStartTime])");
                    table.CheckConstraint("CK_AppointmentScheduleProposalLine_Time", "[ProposedEndTime] > [ProposedStartTime]");
                    table.ForeignKey(
                        name: "FK_AppointmentScheduleProposalLines_AppointmentScheduleProposals_AppointmentScheduleProposalId",
                        column: x => x.AppointmentScheduleProposalId,
                        principalTable: "AppointmentScheduleProposals",
                        principalColumn: "AppointmentScheduleProposalId");
                    table.ForeignKey(
                        name: "FK_AppointmentScheduleProposalLines_AppointmentServices_AppointmentServiceId",
                        column: x => x.AppointmentServiceId,
                        principalTable: "AppointmentServices",
                        principalColumn: "AppointmentServiceId");
                });

            migrationBuilder.CreateIndex(
                name: "IX_AppointmentScheduleProposalLines_AppointmentScheduleProposalId",
                table: "AppointmentScheduleProposalLines",
                column: "AppointmentScheduleProposalId");

            migrationBuilder.CreateIndex(
                name: "IX_AppointmentScheduleProposalLines_AppointmentServiceId",
                table: "AppointmentScheduleProposalLines",
                column: "AppointmentServiceId");

            migrationBuilder.CreateIndex(
                name: "IX_AppointmentScheduleProposals_AppointmentId",
                table: "AppointmentScheduleProposals",
                column: "AppointmentId",
                unique: true,
                filter: "[Status] = 'Pending' AND [IsDeleted] = 0");

            migrationBuilder.CreateIndex(
                name: "IX_AppointmentScheduleProposals_AppointmentId_ProposedAt",
                table: "AppointmentScheduleProposals",
                columns: new[] { "AppointmentId", "ProposedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AppointmentScheduleProposalLines");

            migrationBuilder.DropTable(
                name: "AppointmentScheduleProposals");
        }
    }
}
