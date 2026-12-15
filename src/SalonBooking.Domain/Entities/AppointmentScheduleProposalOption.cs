using SalonBooking.Domain.Common;

namespace SalonBooking.Domain.Entities;

public class AppointmentScheduleProposalOption : TenantEntity
{
    public long AppointmentScheduleProposalOptionId { get; set; }

    public long BranchId { get; set; }

    public long AppointmentScheduleProposalId { get; set; }

    // Display order: 1, 2, 3...
    public int OptionNumber { get; set; }

    // True when this option honours the customer's preferred stylist(s).
    public bool UsesPreferredStylist { get; set; }

    // Ranking information used when generating alternatives.
    public int DayDifference { get; set; }

    public int MinuteDifference { get; set; }

    public string? Reason { get; set; }

    public AppointmentScheduleProposal Proposal { get; set; } = null!;

    public ICollection<AppointmentScheduleProposalLine> Lines { get; set; }
        = new List<AppointmentScheduleProposalLine>();
}