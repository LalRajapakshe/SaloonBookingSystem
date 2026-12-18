
using System.Data;
using Microsoft.EntityFrameworkCore;
using SalonBooking.Application.Common;
using SalonBooking.Application.Features.Scheduling;
using SalonBooking.Domain.Entities;
using SalonBooking.Domain.Enums;
using SalonBooking.Infrastructure.Scheduling;

namespace SalonBooking.Infrastructure.Services;

public sealed partial class AppointmentWorkflowService
{
    public async Task<CustomerOwnAppointmentResponse> AcceptOwnScheduleProposalAsync(
        long appointmentId,
        long proposalId,
        long optionId,
        CancellationToken cancellationToken = default)
    {
        var customer = await RequireSignedInCustomerAsync(cancellationToken);

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        // Locks the appointment and reloads its latest state.
        var appointment = await LockOwnAppointmentAsync(
            appointmentId,
            customer,
            cancellationToken);

        if (!IsOpenBooking(appointment.Status))
        {
            throw new SchedulingException(
                "This appointment can no longer be scheduled.");
        }

        // Load the customer's proposal and its options/lines.
        var proposal = await _context.AppointmentScheduleProposals
            .IgnoreQueryFilters()
            .Include(item => item.Options)
                .ThenInclude(option => option.Lines)
            .FirstOrDefaultAsync(item =>
                item.AppointmentScheduleProposalId == proposalId &&
                item.AppointmentId == appointmentId &&
                item.TenantId == customer.TenantId &&
                item.BranchId == appointment.BranchId &&
                !item.IsDeleted,
                cancellationToken);

        if (proposal == null)
        {
            throw new SchedulingException(
                "The schedule proposal could not be found.");
        }

        if (proposal.Status != "Pending")
        {
            throw new SchedulingException(
                "This schedule proposal is no longer available.");
        }

        var now = DateTime.UtcNow;

        if (proposal.ExpiresAt <= now)
        {
            proposal.Status = "Expired";
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            throw new SchedulingException(
                "These schedule options have expired. Please request new options.");
        }

        var option = proposal.Options.FirstOrDefault(item =>
            item.AppointmentScheduleProposalOptionId == optionId &&
            item.TenantId == customer.TenantId &&
            item.BranchId == appointment.BranchId &&
            !item.IsDeleted);

        if (option == null)
        {
            throw new SchedulingException(
                "The selected schedule option does not belong to this proposal.");
        }

        var optionLines = option.Lines
            .Where(line =>
                !line.IsDeleted &&
                line.TenantId == customer.TenantId &&
                line.BranchId == appointment.BranchId)
            .ToList();

        if (optionLines.Count == 0)
        {
            throw new SchedulingException(
                "The selected schedule option contains no services.");
        }

        // The option must cover every currently unscheduled service line,
        // exactly once. Do not accept incomplete or stale options.
        var requiredLineIds = appointment.AppointmentServices
            .Where(line =>
                !line.IsDeleted &&
                !line.IsCancelled &&
                line.LineStatus != ServiceLineStatus.Cancelled &&
                line.LineStatus != ServiceLineStatus.Completed &&
                !SchedulingStateCalculator.IsFullyScheduled(
                    line.EmployeeId,
                    line.StartTime,
                    line.EndTime,
                    line.IsCancelled))
            .Select(line => line.AppointmentServiceId)
            .ToHashSet();

        var optionLineIds = optionLines
            .Select(line => line.AppointmentServiceId)
            .ToList();

        if (optionLineIds.Count != optionLineIds.Distinct().Count() ||
            !requiredLineIds.SetEquals(optionLineIds))
        {
            throw new SchedulingConflictException(
                "The appointment has changed since these options were created. Please request fresh options.");
        }

        // Build the allocation using the CURRENT service-line row versions.
        // Never trust an old row version or client-supplied employee/time values.
        var allocationLines = new List<ApplyAllocationLineRequest>();

        foreach (var proposedLine in optionLines)
        {
            var currentLine = appointment.AppointmentServices.FirstOrDefault(line =>
                line.AppointmentServiceId == proposedLine.AppointmentServiceId &&
                !line.IsDeleted);

            if (currentLine == null)
            {
                throw new SchedulingConflictException(
                    "A service in this proposal is no longer available.");
            }

            if (currentLine.RowVersion == null ||
                currentLine.RowVersion.Length == 0)
            {
                throw new SchedulingConflictException(
                    "The service has changed. Please request fresh schedule options.");
            }

        if (proposedLine.ProposedEmployeeId <= 0 ||
            proposedLine.ProposedEndTime <= proposedLine.ProposedStartTime)
        {
            throw new SchedulingException(
                "The selected schedule option contains invalid allocation details.");
        }

        allocationLines.Add(new ApplyAllocationLineRequest
        {
            AppointmentServiceId = currentLine.AppointmentServiceId,
            EmployeeId = proposedLine.ProposedEmployeeId,
            StartTime = proposedLine.ProposedStartTime,
            EndTime = proposedLine.ProposedEndTime,
            RowVersion = SchedulingGuard.WriteRowVersion(
                currentLine.RowVersion)
        }); 
    }

        var allocationRequest = new ApplyAllocationRequest
        {
            Lines = allocationLines
        };

        // Reuses the same availability, capability, overlap, duration,
        // row-version and complete-allocation checks as staff allocation.
        // This runs inside the transaction already opened above.
        await ApplyAllocationWithinTransactionAsync(
            appointment,
            allocationRequest,
            cancellationToken);

        // Only mark the proposal accepted after the entire allocation succeeds.
        proposal.Status = "Accepted";
        proposal.RespondedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return await LoadOwnAppointmentAsync(
            appointment.AppointmentId,
            customer,
            cancellationToken);
    }

    public async Task<CustomerOwnAppointmentResponse> RejectOwnScheduleProposalAsync(
        long appointmentId,
        long proposalId,
        CancellationToken cancellationToken = default)
    {
        var customer = await RequireSignedInCustomerAsync(cancellationToken);

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        var appointment = await LockOwnAppointmentAsync(
            appointmentId,
            customer,
            cancellationToken);

        if (!IsOpenBooking(appointment.Status))
        {
            throw new SchedulingException(
                "This appointment can no longer be changed.");
        }

        var proposal = await _context.AppointmentScheduleProposals
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(item =>
                item.AppointmentScheduleProposalId == proposalId &&
                item.AppointmentId == appointmentId &&
                item.TenantId == customer.TenantId &&
                item.BranchId == appointment.BranchId &&
                !item.IsDeleted,
                cancellationToken);

        if (proposal == null)
        {
            throw new SchedulingException(
                "The schedule proposal could not be found.");
        }

        if (proposal.Status != "Pending")
        {
            throw new SchedulingException(
                "This schedule proposal is no longer available.");
        }

        var now = DateTime.UtcNow;

        if (proposal.ExpiresAt <= now)
        {
            proposal.Status = "Expired";
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            return await LoadOwnAppointmentAsync(
                appointment.AppointmentId,
                customer,
                cancellationToken);
        }

        proposal.Status = "Rejected";
        proposal.RespondedAt = now;

        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await LoadOwnAppointmentAsync(
            appointment.AppointmentId,
            customer,
            cancellationToken);
    }
}
