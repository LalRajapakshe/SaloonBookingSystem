using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SalonBooking.Domain.Entities;

namespace SalonBooking.Persistence.Configurations;

public class AppointmentScheduleProposalOptionConfiguration
    : IEntityTypeConfiguration<AppointmentScheduleProposalOption>
{
    public void Configure(EntityTypeBuilder<AppointmentScheduleProposalOption> builder)
    {
        builder.HasKey(x => x.AppointmentScheduleProposalOptionId);

        builder.Property(x => x.Reason)
            .HasMaxLength(500);

        // Prevent duplicate option numbers within the same proposal.
        builder.HasIndex(x => new
        {
            x.AppointmentScheduleProposalId,
            x.OptionNumber
        }).IsUnique();

        builder.HasOne(x => x.Proposal)
            .WithMany(x => x.Options)
            .HasForeignKey(x => x.AppointmentScheduleProposalId)
            .OnDelete(DeleteBehavior.NoAction);

        builder.HasMany(x => x.Lines)
            .WithOne(x => x.Option)
            .HasForeignKey(x => x.AppointmentScheduleProposalOptionId)
            .OnDelete(DeleteBehavior.NoAction);
    }
}