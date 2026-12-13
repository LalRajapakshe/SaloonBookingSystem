using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SalonBooking.Domain.Entities;

namespace SalonBooking.Persistence.Configurations;

public class CustomerOnboardingConfiguration : IEntityTypeConfiguration<CustomerOnboarding>
{
    public void Configure(EntityTypeBuilder<CustomerOnboarding> builder)
    {
        builder.ToTable("CustomerOnboardings");
        builder.HasKey(x => x.CustomerOnboardingId);

        builder.Property(x => x.DeliveryStatus)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(x => x.LastError)
            .HasMaxLength(300);

        builder.Property(x => x.ProviderMessageId)
            .HasMaxLength(128);

        builder.Property(x => x.ActivationCodeHash)
            .HasMaxLength(500);

        builder.Property(x => x.ResetCodeHash)
            .HasMaxLength(500);

        builder.HasIndex(x => x.CustomerId)
            .IsUnique()
            .HasDatabaseName("IX_CustomerOnboardings_CustomerId");

        builder.HasIndex(x => x.UserId)
            .IsUnique()
            .HasFilter("[UserId] IS NOT NULL")
            .HasDatabaseName("IX_CustomerOnboardings_UserId");

        builder.HasOne(x => x.Customer)
            .WithMany()
            .HasForeignKey(x => x.CustomerId)
            .OnDelete(DeleteBehavior.NoAction);

        builder.HasOne(x => x.User)
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.NoAction);
    }
}
