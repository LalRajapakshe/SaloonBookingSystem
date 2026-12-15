
using SalonBooking.Domain.Common;

namespace SalonBooking.Domain.Entities;

public class AppointmentScheduleProposal : TenantEntity
{
    public long AppointmentScheduleProposalId { get; set; }

    public long BranchId { get; set; }

    public long AppointmentId { get; set; }

    public long? ProposedByUserId { get; set; }

    // Pending, Accepted, Rejected, Expired, Superseded
    public string Status { get; set; } = "Pending";

    public DateTime ProposedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime? RespondedAt { get; set; }

    public string? CustomerResponseNote { get; set; }

    public Appointment Appointment { get; set; } = null!;

public ICollection<AppointmentScheduleProposalOption> Options { get; set; }
    = new List<AppointmentScheduleProposalOption>();
}
