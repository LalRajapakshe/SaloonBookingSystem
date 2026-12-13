using SalonBooking.Domain.Common;

namespace SalonBooking.Domain.Entities;

/// <summary>
/// One onboarding record per customer. The activation code is stored only as a hash.
/// </summary>
public class CustomerOnboarding : TenantEntity
{
    public long CustomerOnboardingId { get; set; }

    public long CustomerId { get; set; }

    public long? UserId { get; set; }

    public bool WhatsAppOptIn { get; set; }

    public DateTime? OptInAt { get; set; }

    public string DeliveryStatus { get; set; } = string.Empty;

    public int AttemptCount { get; set; }

    public DateTime? LastAttemptAt { get; set; }

    public string? LastError { get; set; }

    public string? ProviderMessageId { get; set; }

    public string? ActivationCodeHash { get; set; }

    public DateTime? ActivationExpiresAt { get; set; }

    public DateTime? ActivationConsumedAt { get; set; }

    public int ActivationFailedAttempts { get; set; }

    public bool AccountActivated { get; set; }

    public string? ResetCodeHash { get; set; }

    public DateTime? ResetExpiresAt { get; set; }

    public DateTime? ResetConsumedAt { get; set; }

    public int ResetFailedAttempts { get; set; }

    public DateTime? ResetRequestedAt { get; set; }

    public int ResetRequestCount { get; set; }

    public Customer? Customer { get; set; }

    public User? User { get; set; }
}
