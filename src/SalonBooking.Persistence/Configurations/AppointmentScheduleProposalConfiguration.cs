
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SalonBooking.Domain.Entities;

namespace SalonBooking.Persistence.Configurations;

public class AppointmentScheduleProposalConfiguration
    : IEntityTypeConfiguration<AppointmentScheduleProposal>
{
    public void Configure(EntityTypeBuilder<AppointmentScheduleProposal> builder)
    {
        builder.HasKey(x => x.AppointmentScheduleProposalId);

        builder.Property(x => x.Status)
            .HasMaxLength(24)
            .IsRequired();

        builder.Property(x => x.CustomerResponseNote)
            .HasMaxLength(1000);

        builder.HasIndex(x => new { x.AppointmentId, x.ProposedAt });

        // Only one pending proposal per appointment.
        builder.HasIndex(x => x.AppointmentId)
            .IsUnique()
            .HasFilter("[Status] = 'Pending' AND [IsDeleted] = 0");

        builder.HasOne(x => x.Appointment)
            .WithMany()
            .HasForeignKey(x => x.AppointmentId)
            .OnDelete(DeleteBehavior.NoAction);

        builder.HasMany(x => x.Options)
            .WithOne(x => x.Proposal)
            .HasForeignKey(x => x.AppointmentScheduleProposalId)
            .OnDelete(DeleteBehavior.NoAction);
    }
}
