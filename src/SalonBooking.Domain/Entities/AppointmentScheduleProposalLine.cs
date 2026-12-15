
using SalonBooking.Domain.Common;

namespace SalonBooking.Domain.Entities;

public class AppointmentScheduleProposalLine : TenantEntity
{
    public long AppointmentScheduleProposalLineId { get; set; }

    public long BranchId { get; set; }

    public long AppointmentScheduleProposalOptionId { get; set; }

    public long AppointmentServiceId { get; set; }

    // Existing allocation before the proposal
    public long? PreviousEmployeeId { get; set; }

    public DateTime? PreviousStartTime { get; set; }

    public DateTime? PreviousEndTime { get; set; }

    // Proposed allocation awaiting customer approval
    public long ProposedEmployeeId { get; set; }

    public DateTime ProposedStartTime { get; set; }

    public DateTime ProposedEndTime { get; set; }

    public AppointmentScheduleProposalOption Option { get; set; } = null!;

    public AppointmentService AppointmentService { get; set; } = null!;
}
