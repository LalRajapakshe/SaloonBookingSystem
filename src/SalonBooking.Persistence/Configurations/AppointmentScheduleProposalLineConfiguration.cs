
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SalonBooking.Domain.Entities;

namespace SalonBooking.Persistence.Configurations;

public class AppointmentScheduleProposalLineConfiguration
    : IEntityTypeConfiguration<AppointmentScheduleProposalLine>
{
public void Configure(EntityTypeBuilder<AppointmentScheduleProposalLine> builder)
{
    builder.HasKey(x => x.AppointmentScheduleProposalLineId);

    builder.HasIndex(x => new
    {
        x.AppointmentScheduleProposalOptionId,
        x.AppointmentServiceId
    });

    builder.HasOne(x => x.Option)
        .WithMany(x => x.Lines)
        .HasForeignKey(x => x.AppointmentScheduleProposalOptionId)
        .OnDelete(DeleteBehavior.NoAction);

    builder.HasOne(x => x.AppointmentService)
        .WithMany()
        .HasForeignKey(x => x.AppointmentServiceId)
        .OnDelete(DeleteBehavior.NoAction);

    builder.ToTable(table =>
    {
        table.HasCheckConstraint(
            "CK_AppointmentScheduleProposalLine_Time",
            "[ProposedEndTime] > [ProposedStartTime]");

        table.HasCheckConstraint(
            "CK_AppointmentScheduleProposalLine_PreviousTime",
            "([PreviousStartTime] IS NULL AND [PreviousEndTime] IS NULL) OR " +
            "([PreviousStartTime] IS NOT NULL AND [PreviousEndTime] IS NOT NULL AND " +
            "[PreviousEndTime] > [PreviousStartTime])");
    });
}

 /*    public void Configure(EntityTypeBuilder<AppointmentScheduleProposalLine> builder)
    {
        builder.HasKey(x => x.AppointmentScheduleProposalLineId);

        builder.HasIndex(x => x.AppointmentScheduleProposalId);

        builder.HasIndex(x => x.AppointmentServiceId);

        builder.HasOne(x => x.AppointmentService)
            .WithMany()
            .HasForeignKey(x => x.AppointmentServiceId)
            .OnDelete(DeleteBehavior.NoAction);

        builder.ToTable(table =>
        {
            table.HasCheckConstraint(
                "CK_AppointmentScheduleProposalLine_Time",
                "[ProposedEndTime] > [ProposedStartTime]");

            table.HasCheckConstraint(
                "CK_AppointmentScheduleProposalLine_PreviousTime",
                "([PreviousStartTime] IS NULL AND [PreviousEndTime] IS NULL) OR " +
                "([PreviousStartTime] IS NOT NULL AND [PreviousEndTime] IS NOT NULL AND " +
                "[PreviousEndTime] > [PreviousStartTime])");
        });
    } */
}
