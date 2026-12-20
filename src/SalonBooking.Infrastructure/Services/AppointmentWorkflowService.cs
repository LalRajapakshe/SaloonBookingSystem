using System.Data;
using Microsoft.EntityFrameworkCore;
using SalonBooking.Application.Common;
using SalonBooking.Application.Features.Scheduling;
using SalonBooking.Application.Interfaces;
using SalonBooking.Application.Security;
using SalonBooking.Domain.Entities;
using SalonBooking.Domain.Enums;
using SalonBooking.Infrastructure.Scheduling;
using SalonBooking.Infrastructure.Security;
using SalonBooking.Persistence.Context;

namespace SalonBooking.Infrastructure.Services;

public sealed partial class AppointmentWorkflowService : IAppointmentWorkflowService
{
    private readonly SalonBookingDbContext _context;
    private readonly ICurrentUserService _currentUser;

    public AppointmentWorkflowService(
        SalonBookingDbContext context,
        ICurrentUserService currentUser)
    {
        _context = context;
        _currentUser = currentUser;
    }

    public async Task<PagedResult<AppointmentResponse>> GetAppointmentsAsync(
        AppointmentQueryRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenantId = _currentUser.RequireTenantId();
        // A branch user stays on that branch. A salon-wide user with no branch
        // on the token can list every appointment in the tenant, or one branch
        // when the request names it.
        long? branchId = _currentUser.BranchId is > 0 || request.BranchId > 0
            ? _currentUser.ResolveBranchId(request.BranchId)
            : null;
        var page = request.Page < 1 ? 1 : request.Page;
        var pageSize = request.PageSize is < 1 or > 100 ? 20 : request.PageSize;

        var query = _context.Appointments
            .Where(appointment => appointment.TenantId == tenantId);
        if (branchId is > 0)
        {
            query = query.Where(appointment => appointment.BranchId == branchId);
        }

        if (request.Date is DateOnly date)
        {
            query = query.Where(appointment => appointment.AppointmentDate == date);
        }

        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            var status = SchedulingGuard.ParseStatus(request.Status, AppointmentStatus.Pending);
            query = query.Where(appointment => appointment.Status == status);
        }

        var appointments = await query
            .Include(appointment => appointment.AppointmentServices)
            .OrderBy(appointment => appointment.AppointmentDate)
            .ThenBy(appointment => appointment.AppointmentId)
            .ToListAsync(cancellationToken);

        var mapped = appointments
            .Select(appointment => MapAppointment(appointment, appointment.AppointmentServices, []))
            .ToList();

        if (request.NeedsScheduling == true)
        {
            mapped = mapped.Where(appointment => appointment.NeedsScheduling).ToList();
        }

        var pageItems = mapped.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        await AttachCancellationRequestsAsync(pageItems, cancellationToken);
        return new PagedResult<AppointmentResponse>
        {
            Items = pageItems,
            Page = page,
            PageSize = pageSize,
            TotalRecords = mapped.Count,
            TotalPages = mapped.Count == 0 ? 0 : (int)Math.Ceiling(mapped.Count / (double)pageSize)
        };
    }

    public async Task<AppointmentResponse> GetAppointmentAsync(
        long appointmentId,
        CancellationToken cancellationToken = default)
    {
        var appointment = await RequireAppointmentAsync(appointmentId, cancellationToken);
        return await MapLoadedAppointmentAsync(appointment, cancellationToken);
    }

    public async Task<AppointmentResponse> CreateAppointmentAsync(
        CreateAppointmentRequest request,
        CancellationToken cancellationToken = default)
    {
        var tenantId = _currentUser.RequireTenantId();
        var branchId = _currentUser.ResolveBranchId(request.BranchId);
        await SchedulingGuard.RequireBranchAsync(_context, tenantId, branchId, cancellationToken);
        await SchedulingGuard.RequireCustomerAsync(
            _context, _currentUser, tenantId, branchId, request.CustomerId, cancellationToken);

        if (request.AppointmentDate == default)
        {
            throw new SchedulingException("Appointment date is required.");
        }

        var status = SchedulingGuard.ParseStatus(request.Status, AppointmentStatus.Pending);
        var appointment = new Appointment
        {
            TenantId = tenantId,
            BranchId = branchId,
            CustomerId = request.CustomerId,
            AppointmentDate = request.AppointmentDate,
            Status = status,
            Notes = request.Notes
        };

        if (status == AppointmentStatus.Cancelled)
        {
            appointment.CancelledAt = DateTime.UtcNow;
            appointment.CancelledByUserId = _currentUser.UserId;
            appointment.CancellationReason = request.Notes;
        }

        _context.Appointments.Add(appointment);
        AddStatusHistory(appointment, null, status, "Appointment created");
        await _context.SaveChangesAsync(cancellationToken);
        return await MapLoadedAppointmentAsync(appointment, cancellationToken);
    }

    public async Task<IReadOnlyList<CustomerServiceChoiceResponse>> ListOwnServicesAsync(
        CancellationToken cancellationToken = default)
    {
        var customer = await RequireSignedInCustomerAsync(cancellationToken);
        var services = await _context.Services
            .IgnoreQueryFilters()
            .Where(service =>
                service.TenantId == customer.TenantId &&
                service.BranchId == customer.BranchId &&
                service.IsActive &&
                !service.IsDeleted)
            .OrderBy(service => service.ServiceName)
            .Select(service => new CustomerServiceChoiceResponse
            {
                ServiceId = service.ServiceId,
                BranchId = service.BranchId,
                ServiceName = service.ServiceName,
                DurationMinutes = service.DurationMinutes,
                Price = service.Price
            })
            .ToListAsync(cancellationToken);

        return services;
    }
////////////////////////////////////////////////////////////////////////

public async Task<AppointmentResponse> CreateOwnAppointmentAsync(
    CreateOwnAppointmentRequest request,
    CancellationToken cancellationToken = default)
{
    var customer = await RequireSignedInCustomerAsync(cancellationToken);

    if (request.AppointmentDate == default)
        throw new SchedulingException("Appointment date is required.");

    if (request.PreferredStartTime == null)
        throw new SchedulingException("A preferred time is required.");

    // Support both the new multi-service payload and the legacy single-service payload.
    var requestedServices = request.Services ?? [];

    var hasNewServices = requestedServices.Count > 0;
    var hasLegacyService = request.ServiceId > 0 ||
                           request.PreferredEmployeeId.HasValue;

    if (hasNewServices && hasLegacyService)
        throw new SchedulingException(
            "Send either Services or the legacy ServiceId fields, not both.");

    if (!hasNewServices && request.ServiceId > 0)
    {
        requestedServices =
        [
            new CreateOwnAppointmentServiceRequest
            {
                ServiceId = request.ServiceId,
                PreferredEmployeeId = request.PreferredEmployeeId
            }
        ];
    }

    if (requestedServices.Count == 0)
        throw new SchedulingException("Select at least one service.");

    if (requestedServices.Any(item => item.ServiceId <= 0))
        throw new SchedulingException("Every selected service must have a valid service ID.");

    if (requestedServices.Select(item => item.ServiceId).Distinct().Count()
        != requestedServices.Count)
        throw new SchedulingException("The same service cannot be selected more than once.");

    var branchId = request.BranchId > 0
        ? request.BranchId
        : customer.BranchId;

    var branch = await _context.Branches
        .IgnoreQueryFilters()
        .FirstOrDefaultAsync(
            item => item.BranchId == branchId &&
                    item.TenantId == customer.TenantId &&
                    item.IsActive &&
                    !item.IsDeleted &&
                    item.IsCustomerVisible,
            cancellationToken);

    if (branch == null)
        throw new SchedulingException("That studio is not available.");

    // Load and validate every selected service.
    var serviceIds = requestedServices
        .Select(item => item.ServiceId)
        .ToList();

    var services = await _context.Services
        .IgnoreQueryFilters()
        .Where(item =>
            serviceIds.Contains(item.ServiceId) &&
            item.TenantId == customer.TenantId &&
            item.BranchId == branch.BranchId &&
            item.IsActive &&
            !item.IsDeleted &&
            item.IsCustomerVisible)
        .ToListAsync(cancellationToken);

    if (services.Count != requestedServices.Count)
        throw new SchedulingException(
            "One or more selected services are unavailable at this studio.");

    var servicesById = services.ToDictionary(item => item.ServiceId);

    // Preserve the order selected by the customer.
    var orderedServices = requestedServices
        .Select(item => new
        {
            Request = item,
            Service = servicesById[item.ServiceId]
        })
        .ToList();

    var notes = string.IsNullOrWhiteSpace(request.Notes)
        ? null
        : request.Notes.Trim();

    if (notes is { Length: > 1000 })
        notes = notes[..1000];

    await using var transaction =
        await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

    // Determine each service's requested time.
    // Services are arranged consecutively from the requested start time.
    var requestedStart = request.PreferredStartTime.Value;
    var cursor = requestedStart;

    var preparedLines = new List<AppointmentService>();

    foreach (var item in orderedServices)
    {
        var service = item.Service;
        var preferredEnd = cursor.AddMinutes(service.DurationMinutes);

        ValidatePreferredTimes(
            request.AppointmentDate,
            cursor,
            preferredEnd);

        var eligible = await EligibleStylistIdsAsync(
            customer.TenantId,
            branch.BranchId,
            service.ServiceId,
            cancellationToken);

        if (eligible.Count == 0)
            throw new SchedulingException(
                $"No eligible stylist is configured for {service.ServiceName}.");

        var preferredEmployeeId = item.Request.PreferredEmployeeId;

        if (preferredEmployeeId is > 0 &&
            !eligible.Contains(preferredEmployeeId.Value))
        {
            throw new SchedulingException(
                $"The selected stylist cannot perform {service.ServiceName}.");
        }

        var line = new AppointmentService
        {
            TenantId = customer.TenantId,
            BranchId = branch.BranchId,
            ServiceId = service.ServiceId,
            DurationMinutes = service.DurationMinutes,
            UnitPrice = service.Price,
            Sequence = preparedLines.Count + 1,
            PreferredEmployeeId = preferredEmployeeId is > 0
                ? preferredEmployeeId
                : null,
            PreferredStartTime = cursor,
            PreferredEndTime = preferredEnd,
            LineStatus = ServiceLineStatus.Pending
        };

        preparedLines.Add(line);
        cursor = preferredEnd;
    }

    // Check whether the COMPLETE requested schedule can be allocated.
    // Do not allocate individual services if another service cannot fit.
    var availability = new Dictionary<long, IReadOnlyList<TimeRange>>();
    var placements = new List<(long EmployeeId, DateTime Start, DateTime End)>();
    var selectedEmployees = new List<long>();

    var exactMatch = true;

    foreach (var line in preparedLines)
    {
        var eligible = await EligibleStylistIdsAsync(
            customer.TenantId,
            branch.BranchId,
            line.ServiceId,
            cancellationToken);

        var candidates = line.PreferredEmployeeId is > 0
            ? new List<long> { line.PreferredEmployeeId.Value }
            : eligible;

        long? selectedEmployeeId = null;

        foreach (var employeeId in candidates)
        {
            if (!availability.TryGetValue(employeeId, out var free))
            {
                free = await EmployeeAvailabilityLoader.GetFreeWindowsAsync(
                    _context,
                    customer.TenantId,
                    branch.BranchId,
                    employeeId,
                    request.AppointmentDate,
                    excludedAppointmentServiceId: null,
                    cancellationToken);

                availability[employeeId] = free;
            }

            var alreadyPlaced = placements
                .Where(item => item.EmployeeId == employeeId)
                .Select(item => new TimeRange(item.Start, item.End))
                .ToList();

            var remaining = AvailabilityMath.Subtract(free, alreadyPlaced);

            if (AvailabilityMath.Fits(
                remaining,
                line.PreferredStartTime!.Value,
                line.PreferredEndTime!.Value))
            {
                selectedEmployeeId = employeeId;
                break;
            }
        }

        if (selectedEmployeeId is null)
        {
            exactMatch = false;
            break;
        }

        selectedEmployees.Add(selectedEmployeeId.Value);

        placements.Add((
            selectedEmployeeId.Value,
            line.PreferredStartTime!.Value,
            line.PreferredEndTime!.Value));
    }

    var appointment = new Appointment
    {
        TenantId = customer.TenantId,
        BranchId = branch.BranchId,
        CustomerId = customer.CustomerId,
        AppointmentDate = request.AppointmentDate,
        Status = AppointmentStatus.Pending,
        Notes = notes
    };

    _context.Appointments.Add(appointment);

    AddStatusHistory(
        appointment,
        null,
        AppointmentStatus.Pending,
        CustomerBookingRequest.RequestedReason);

    for (var index = 0; index < preparedLines.Count; index++)
    {
        var line = preparedLines[index];
        line.Appointment = appointment;

        if (exactMatch)
        {
            var previousEmployeeId = line.EmployeeId;
            var previousStatus = line.LineStatus;
            line.EmployeeId = selectedEmployees[index];
            line.StartTime = line.PreferredStartTime;
            line.EndTime = line.PreferredEndTime;

            RecordAssignment(
                line,
                previousEmployeeId,
                previousStatus,
                "Automatically allocated at the customer's requested time.");
        }

        PrepareInsertedRowVersion(line);

        _context.AppointmentServices.Add(line);

        if (!exactMatch)
        {
            AddLineStatusHistory(
                line,
                null,
                ServiceLineStatus.Pending,
                "Initial",
                "Service added. Awaiting schedule options.");
        }
    }

    try
    {
        await _context.SaveChangesAsync(cancellationToken);
    }
    catch (DbUpdateConcurrencyException)
    {
        throw new SchedulingConflictException(
            "Availability changed while the booking was being created. Please try again.");
    }

// Generate alternatives only when the complete requested
// schedule could not be automatically allocated.
if (!exactMatch)
{
    await CreateScheduleProposalsAsync(
        appointment,
        cancellationToken);
}

    await transaction.CommitAsync(cancellationToken);

    return await MapLoadedAppointmentAsync(
        appointment,
        cancellationToken);
}

/////////////////////////////////////////////////////////////////////////
/*     public async Task<AppointmentResponse> CreateOwnAppointmentAsync(
        CreateOwnAppointmentRequest request,
        CancellationToken cancellationToken = default)
    {
        var customer = await RequireSignedInCustomerAsync(cancellationToken);
        if (request.AppointmentDate == default)
        {
            throw new SchedulingException("Appointment date is required.");
        }

        var branchId = request.BranchId > 0 ? request.BranchId : customer.BranchId;
        var branch = await _context.Branches
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                item => item.BranchId == branchId &&
                    item.TenantId == customer.TenantId &&
                    item.IsActive &&
                    !item.IsDeleted &&
                    item.IsCustomerVisible,
                cancellationToken);
        if (branch == null)
        {
            throw new SchedulingException("That studio is not available.");
        }

        var service = await _context.Services
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                item => item.ServiceId == request.ServiceId &&
                    item.TenantId == customer.TenantId &&
                    item.BranchId == branch.BranchId &&
                    item.IsActive &&
                    !item.IsDeleted &&
                    item.IsCustomerVisible,
                cancellationToken);
        if (service == null)
        {
            throw new SchedulingException("That service is not available at the selected studio.");
        }

        if (request.PreferredStartTime == null)
        {
            throw new SchedulingException("A preferred time is required.");
        }

        DateTime? preferredStart = request.PreferredStartTime;
        DateTime? preferredEnd = preferredStart?.AddMinutes(service.DurationMinutes);
        ValidatePreferredTimes(request.AppointmentDate, preferredStart, preferredEnd);

        var eligible = await EligibleStylistIdsAsync(
            customer.TenantId,
            branch.BranchId,
            service.ServiceId,
            cancellationToken);
        if (request.PreferredEmployeeId is > 0 && !eligible.Contains(request.PreferredEmployeeId.Value))
        {
            throw new SchedulingException("That stylist cannot perform this service.");
        }

        var stylistsToCheck = request.PreferredEmployeeId is > 0
            ? new List<long> { request.PreferredEmployeeId.Value }
            : eligible;
        if (stylistsToCheck.Count == 0)
        {
            throw new SchedulingException("No stylist is available for this service.");
        }

        var stillOpen = false;
        foreach (var employeeId in stylistsToCheck)
        {
            var free = await EmployeeAvailabilityLoader.GetFreeWindowsAsync(
                _context,
                customer.TenantId,
                branch.BranchId,
                employeeId,
                request.AppointmentDate,
                excludedAppointmentServiceId: null,
                cancellationToken);
            if (AvailabilityMath.Fits(free, preferredStart!.Value, preferredEnd!.Value))
            {
                stillOpen = true;
                break;
            }
        }

        if (!stillOpen)
        {
            throw new SchedulingConflictException(
                "That time is no longer available. Choose another time.");
        }

        var notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        if (notes is { Length: > 1000 })
        {
            notes = notes[..1000];
        }

        var appointment = new Appointment
        {
            TenantId = customer.TenantId,
            BranchId = branch.BranchId,
            CustomerId = customer.CustomerId,
            AppointmentDate = request.AppointmentDate,
            Status = AppointmentStatus.Pending,
            Notes = notes
        };
        _context.Appointments.Add(appointment);
        AddStatusHistory(appointment, null, AppointmentStatus.Pending, CustomerBookingRequest.RequestedReason);

        var line = new AppointmentService
        {
            TenantId = customer.TenantId,
            BranchId = branch.BranchId,
            Appointment = appointment,
            ServiceId = service.ServiceId,
            DurationMinutes = service.DurationMinutes,
            UnitPrice = service.Price,
            Sequence = 1,
            PreferredEmployeeId = request.PreferredEmployeeId is > 0 ? request.PreferredEmployeeId : null,
            PreferredStartTime = preferredStart,
            PreferredEndTime = preferredEnd,
            LineStatus = ServiceLineStatus.Pending
        };
        PrepareInsertedRowVersion(line);
        _context.AppointmentServices.Add(line);
        AddLineStatusHistory(line, null, ServiceLineStatus.Pending, "Initial", "Service added.");
        await _context.SaveChangesAsync(cancellationToken);
        return await MapLoadedAppointmentAsync(appointment, cancellationToken);
    } */

    public async Task<IReadOnlyList<CustomerOwnAppointmentResponse>> ListOwnAppointmentsAsync(
        CancellationToken cancellationToken = default)
    {
        var customer = await RequireSignedInCustomerAsync(cancellationToken);
        var appointments = await _context.Appointments
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(appointment =>
                appointment.CustomerId == customer.CustomerId &&
                appointment.TenantId == customer.TenantId &&
                !appointment.IsDeleted)
            .Include(appointment => appointment.Branch)
            .Include(appointment => appointment.StatusHistory)
            .Include(appointment => appointment.AppointmentServices)
                .ThenInclude(line => line.Service)
            .Include(appointment => appointment.AppointmentServices)
                .ThenInclude(line => line.Employee)
            .OrderByDescending(appointment => appointment.AppointmentDate)
            .ThenByDescending(appointment => appointment.AppointmentId)
            .ToListAsync(cancellationToken);

    var responses = appointments
    .Select(MapOwnAppointment)
    .ToList();

    await AttachScheduleProposalsAsync(
    responses,
    customer,
    cancellationToken);

     return responses;    
     //   return appointments.Select(MapOwnAppointment).ToList();
    }

    public async Task<CustomerOwnAppointmentResponse> RequestOwnCancellationAsync(
        long appointmentId,
        CancellationToken cancellationToken = default)
    {
        var customer = await RequireSignedInCustomerAsync(cancellationToken);
        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var appointment = await LockOwnAppointmentAsync(appointmentId, customer, cancellationToken);
        if (appointment.Status is AppointmentStatus.Completed or AppointmentStatus.Cancelled or AppointmentStatus.NoShow)
        {
            throw new SchedulingException("This appointment can no longer be cancelled.");
        }

        if (appointment.AppointmentDate < SalonTime.Today())
        {
            throw new SchedulingException("This appointment date has passed and can no longer be cancelled.");
        }

        if (CancellationState(appointment.StatusHistory) == CustomerCancellationRequest.Requested)
        {
            throw new SchedulingException("A cancellation request is already waiting for the salon.");
        }

        AddStatusHistory(
            appointment,
            appointment.Status,
            appointment.Status,
            CustomerCancellationRequest.RequestedReason);
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await LoadOwnAppointmentAsync(appointment.AppointmentId, customer, cancellationToken);
    }

    public async Task<IReadOnlyList<CancellationRequestNotificationResponse>> ListStaffNotificationsAsync(
        CancellationToken cancellationToken = default,
        long? branchId = null)
    {
        var tenantId = _currentUser.RequireTenantId();
        var requestedBranchId = branchId;
        branchId = _currentUser.BranchId is > 0 || requestedBranchId is > 0
            ? _currentUser.ResolveBranchId(requestedBranchId ?? 0)
            : null;
        if (requestedBranchId is > 0)
        {
            var branchBelongsToTenant = await _context.Branches.AsNoTracking().AnyAsync(
                branch => branch.BranchId == branchId && branch.TenantId == tenantId && !branch.IsDeleted,
                cancellationToken);
            if (!branchBelongsToTenant)
            {
                throw new UnauthorizedAccessException("You cannot access another branch.");
            }
        }

        var historyRows = await (
            from history in _context.AppointmentStatusHistories.AsNoTracking()
            join appointment in _context.Appointments.AsNoTracking()
                on history.AppointmentId equals appointment.AppointmentId
            where appointment.TenantId == tenantId &&
                  (branchId == null || appointment.BranchId == branchId.Value) &&
                  (history.Reason == CustomerCancellationRequest.RequestedReason ||
                   history.Reason == CustomerBookingRequest.RequestedReason)
            select appointment.AppointmentId).Distinct().ToListAsync(cancellationToken);
        var today = SalonTime.Today();
        var awaitingIds = await _context.Appointments.AsNoTracking()
            .Where(appointment =>
                appointment.TenantId == tenantId &&
                appointment.Status == AppointmentStatus.Pending &&
                appointment.AppointmentDate >= today &&
                (branchId == null || appointment.BranchId == branchId.Value) &&
                appointment.AppointmentServices.Any(line => !line.IsDeleted && !line.IsCancelled) &&
                !appointment.AppointmentServices.Any(line =>
                    !line.IsDeleted &&
                    !line.IsCancelled &&
                    (line.EmployeeId == null || line.StartTime == null || line.EndTime == null)))
            .Select(appointment => appointment.AppointmentId)
            .ToListAsync(cancellationToken);
        var historyIds = historyRows.Concat(awaitingIds).Distinct().ToList();
        if (historyIds.Count == 0) return [];

        // A booking with an active customer schedule proposal is waiting for
        // the customer's decision, not for staff allocation.
        var nowUtc = DateTime.UtcNow;
        var pendingCustomerProposalIds = (await _context.AppointmentScheduleProposals
            .AsNoTracking()
            .Where(proposal =>
                proposal.TenantId == tenantId &&
                proposal.Status == "Pending" &&
                proposal.ExpiresAt > nowUtc &&
                !proposal.IsDeleted &&
                (branchId == null || proposal.BranchId == branchId.Value))
            .Select(proposal => proposal.AppointmentId)
            .ToListAsync(cancellationToken))
            .ToHashSet();

        var appointments = await _context.Appointments
            .AsNoTracking()
            .Where(appointment => historyIds.Contains(appointment.AppointmentId))
            .Include(appointment => appointment.Customer)
            .Include(appointment => appointment.Branch)
            .Include(appointment => appointment.StatusHistory)
            .Include(appointment => appointment.AppointmentServices)
                .ThenInclude(line => line.Service)
            .ToListAsync(cancellationToken);

        var stylistIds = appointments
            .SelectMany(appointment => appointment.AppointmentServices)
            .Where(line => line.PreferredEmployeeId is > 0)
            .Select(line => line.PreferredEmployeeId!.Value)
            .Distinct()
            .ToList();
        var stylistNames = stylistIds.Count == 0
            ? new Dictionary<long, string>()
            : await _context.Employees.AsNoTracking()
                .Where(employee => stylistIds.Contains(employee.EmployeeId))
                .ToDictionaryAsync(employee => employee.EmployeeId, employee => employee.FirstName, cancellationToken);

        var notices = new List<CancellationRequestNotificationResponse>();
        foreach (var appointment in appointments)
        {
            var cancellation = CancellationState(appointment.StatusHistory);
            if (cancellation == CustomerCancellationRequest.Requested)
            {
                notices.Add(DescribeNotice(
                    appointment,
                    "CancellationRequest",
                    stylistNames,
                    cancellationRequestedAt: true));
                continue;
            }

            if (pendingCustomerProposalIds.Contains(appointment.AppointmentId))
            {
                continue;
            }

            var openLines = OpenLines(appointment);
            var fullyAllocated = openLines.Count > 0 && openLines.All(line =>
                SchedulingStateCalculator.IsFullyScheduled(line.EmployeeId, line.StartTime, line.EndTime, false));
            if (appointment.Status == AppointmentStatus.Pending && fullyAllocated)
            {
                if (appointment.AppointmentDate < today) continue;
                notices.Add(DescribeNotice(
                    appointment,
                    CustomerBookingRequest.AwaitingConfirmation,
                    stylistNames,
                    cancellationRequestedAt: false));
                continue;
            }

            if (!IsOpenBooking(appointment.Status)) continue;
            if (!appointment.StatusHistory.Any(item =>
                    !item.IsDeleted && item.Reason == CustomerBookingRequest.RequestedReason))
            {
                continue;
            }

            if (openLines.Count == 0 || fullyAllocated) continue;
            if (appointment.AppointmentDate < today) continue;
            notices.Add(DescribeNotice(appointment, CustomerBookingRequest.NotificationType, stylistNames, cancellationRequestedAt: false));
        }

        var allowed = await AllowedNotificationTypesAsync(cancellationToken);
        return notices
            .Where(item => allowed.Contains(item.NotificationType))
            .OrderByDescending(item => item.NotificationType == CustomerBookingRequest.NotificationType)
            .ThenByDescending(item => item.NotificationType == CustomerBookingRequest.AwaitingConfirmation)
            .ThenByDescending(item => item.RequestedAt)
            .ToList();
    }

    private async Task<HashSet<string>> AllowedNotificationTypesAsync(CancellationToken cancellationToken)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        if (_currentUser.IsPlatformAdministrator)
        {
            allowed.Add(CustomerBookingRequest.NotificationType);
            allowed.Add("CancellationRequest");
            allowed.Add(CustomerBookingRequest.AwaitingConfirmation);
            return allowed;
        }

        if (_currentUser.UserId is not > 0)
        {
            return allowed;
        }

        var tenantId = _currentUser.RequireTenantId();
        var codes = await (
            from userRole in _context.UserRoles.AsNoTracking()
            join role in _context.Roles.IgnoreQueryFilters().AsNoTracking()
                on userRole.RoleId equals role.RoleId
            join rolePermission in _context.RolePermissions.AsNoTracking()
                on role.RoleId equals rolePermission.RoleId
            join permission in _context.Permissions.AsNoTracking()
                on rolePermission.PermissionId equals permission.PermissionId
            where userRole.UserId == _currentUser.UserId &&
                  role.TenantId == tenantId &&
                  role.IsActive &&
                  !role.IsDeleted &&
                  permission.IsActive &&
                  !permission.IsDeleted &&
                  (permission.PermissionCode == PermissionCatalog.NotificationsBookingsRead ||
                   permission.PermissionCode == PermissionCatalog.NotificationsCancellationsRead ||
                   permission.PermissionCode == PermissionCatalog.NotificationsConfirmationRead)
            select permission.PermissionCode
        ).ToListAsync(cancellationToken);

        if (codes.Contains(PermissionCatalog.NotificationsBookingsRead))
        {
            allowed.Add(CustomerBookingRequest.NotificationType);
        }

        if (codes.Contains(PermissionCatalog.NotificationsCancellationsRead))
        {
            allowed.Add("CancellationRequest");
        }

        if (codes.Contains(PermissionCatalog.NotificationsConfirmationRead))
        {
            allowed.Add(CustomerBookingRequest.AwaitingConfirmation);
        }

        return allowed;
    }

    public async Task<IReadOnlyList<AppointmentResponse>> ListMyAssignedAppointmentsAsync(
        CancellationToken cancellationToken = default)
    {
        if (_currentUser.EmployeeId is not > 0)
        {
            throw new SchedulingException("This account is not linked to an employee.");
        }

        var employeeId = _currentUser.EmployeeId.Value;
        var tenantId = _currentUser.RequireTenantId();
        long? branchId = _currentUser.BranchId is > 0 ? _currentUser.BranchId : null;
        var appointments = await _context.Appointments
            .AsNoTracking()
            .Where(appointment =>
                appointment.TenantId == tenantId &&
                (branchId == null || appointment.BranchId == branchId.Value) &&
                appointment.AppointmentServices.Any(line =>
                    !line.IsDeleted && !line.IsCancelled && line.EmployeeId == employeeId))
            .Include(appointment => appointment.Customer)
            .Include(appointment => appointment.AppointmentServices)
                .ThenInclude(line => line.Service)
            .OrderBy(appointment => appointment.AppointmentDate)
            .ThenBy(appointment => appointment.AppointmentId)
            .ToListAsync(cancellationToken);

        return appointments
            .Select(appointment => MapOwnAppointment(
                appointment,
                appointment.AppointmentServices
                    .Where(line => !line.IsDeleted && line.EmployeeId == employeeId)
                    .ToList()))
            .ToList();
    }

    public async Task<AppointmentServiceResponse> ProgressOwnServiceAsync(
        long appointmentId,
        long appointmentServiceId,
        ProgressOwnServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        var action = NormalizeProgressAction(request.Action);
        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var appointment = await RequireAppointmentAsync(appointmentId, cancellationToken);
        if (appointment.Status is AppointmentStatus.Cancelled
            or AppointmentStatus.Completed
            or AppointmentStatus.NoShow)
        {
            throw new SchedulingException("Services cannot be progressed on a closed appointment.");
        }

        var line = await RequireLineAsync(appointmentId, appointmentServiceId, cancellationToken);
        if (!string.IsNullOrWhiteSpace(request.RowVersion))
        {
            ApplyRowVersion(line, request.RowVersion);
        }

        await AuthorizeLineProgressAsync(line, cancellationToken);
        if (line.LineStatus == ServiceLineStatus.Completed)
        {
            throw new SchedulingException("A completed service cannot be progressed.");
        }

        if (line.LineStatus == ServiceLineStatus.Cancelled || line.IsCancelled)
        {
            throw new SchedulingException("A cancelled service cannot be progressed.");
        }

        var previous = line.LineStatus;
        if (action == "Start")
        {
            if (appointment.Status == AppointmentStatus.Pending)
            {
                throw new SchedulingException("Confirm the appointment before starting a service.");
            }

            if (line.EmployeeId is not > 0 || line.LineStatus == ServiceLineStatus.Pending)
            {
                throw new SchedulingException("Assign the service before starting it.");
            }

            if (line.LineStatus != ServiceLineStatus.Assigned)
            {
                throw new SchedulingException("The service is already in progress.");
            }

            line.LineStatus = ServiceLineStatus.InProgress;
            AddLineStatusHistory(line, previous, ServiceLineStatus.InProgress, "Start", request.Reason);
        }
        else
        {
            if (line.LineStatus != ServiceLineStatus.InProgress)
            {
                throw new SchedulingException("Start the service before finishing it.");
            }

            line.LineStatus = ServiceLineStatus.Completed;
            line.IsCancelled = false;
            AddLineStatusHistory(line, previous, ServiceLineStatus.Completed, "Finish", request.Reason);
        }

        TouchRowVersion(line);
        var lines = await LoadLinesAsync(appointment.AppointmentId, cancellationToken);
        SyncAppointmentFromLines(appointment, lines);
        await SaveProtectingConcurrencyAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return MapLine(line, await LoadScheduleHistoryAsync(line.AppointmentServiceId, cancellationToken));
    }

    public async Task<IReadOnlyList<ServiceLineProgressHistoryResponse>> ListLineProgressHistoryAsync(
        long appointmentId,
        long appointmentServiceId,
        CancellationToken cancellationToken = default)
    {
        var line = await RequireLineAsync(appointmentId, appointmentServiceId, cancellationToken);
        if (!await CanReadLineHistoryAsync(line, cancellationToken))
        {
            throw new UnauthorizedAccessException("You cannot view this service history.");
        }

        var rows = await _context.AppointmentServiceStatusHistories
            .AsNoTracking()
            .Where(item => item.AppointmentServiceId == line.AppointmentServiceId)
            .OrderBy(item => item.ChangedAt)
            .ThenBy(item => item.AppointmentServiceStatusHistoryId)
            .ToListAsync(cancellationToken);
        return rows.Select(item => new ServiceLineProgressHistoryResponse
        {
            AppointmentServiceStatusHistoryId = item.AppointmentServiceStatusHistoryId,
            AppointmentServiceId = item.AppointmentServiceId,
            AppointmentId = item.AppointmentId,
            OldStatus = item.OldStatus?.ToString(),
            NewStatus = item.NewStatus.ToString(),
            EmployeeId = item.EmployeeId,
            ChangedByUserId = item.ChangedByUserId,
            ChangedAt = item.ChangedAt,
            Reason = item.Reason,
            Action = item.Action
        }).ToList();
    }

    private static string NormalizeProgressAction(string? action)
    {
        var value = action?.Trim() ?? string.Empty;
        if (string.Equals(value, "Commence", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "Start", StringComparison.OrdinalIgnoreCase))
        {
            return "Start";
        }

        if (string.Equals(value, "Complete", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, "Finish", StringComparison.OrdinalIgnoreCase))
        {
            return "Finish";
        }

        throw new SchedulingException("Say whether to commence or complete the service.");
    }

    private async Task AuthorizeLineProgressAsync(
        AppointmentService line,
        CancellationToken cancellationToken)
    {
        if (_currentUser.IsPlatformAdministrator)
        {
            return;
        }

        if (await HasPermissionAsync(PermissionCatalog.AppointmentsLinesProgress, cancellationToken))
        {
            return;
        }

        throw new UnauthorizedAccessException("You cannot progress this service line.");
    }

    private async Task<bool> CanReadLineHistoryAsync(
        AppointmentService line,
        CancellationToken cancellationToken)
    {
        if (_currentUser.IsPlatformAdministrator)
        {
            return true;
        }

        if (await HasPermissionAsync(PermissionCatalog.AppointmentsRead, cancellationToken) ||
            await HasPermissionAsync(PermissionCatalog.AppointmentsLinesProgress, cancellationToken))
        {
            return true;
        }

        var ownsLine = _currentUser.EmployeeId is > 0 && line.EmployeeId == _currentUser.EmployeeId;
        return ownsLine &&
            (await HasPermissionAsync(PermissionCatalog.AppointmentsOwnRead, cancellationToken) ||
             await HasPermissionAsync(PermissionCatalog.AppointmentsOwnProgress, cancellationToken));
    }

    private async Task<bool> HasPermissionAsync(string code, CancellationToken cancellationToken)
    {
        if (_currentUser.IsPlatformAdministrator && PermissionCatalog.IsStaffCode(code))
        {
            return true;
        }

        if (_currentUser.UserId is not > 0)
        {
            return false;
        }

        var tenantId = _currentUser.RequireTenantId();
        return await (
            from userRole in _context.UserRoles.AsNoTracking()
            join role in _context.Roles.IgnoreQueryFilters().AsNoTracking()
                on userRole.RoleId equals role.RoleId
            join rolePermission in _context.RolePermissions.AsNoTracking()
                on role.RoleId equals rolePermission.RoleId
            join permission in _context.Permissions.AsNoTracking()
                on rolePermission.PermissionId equals permission.PermissionId
            where userRole.UserId == _currentUser.UserId &&
                  role.TenantId == tenantId &&
                  role.IsActive &&
                  !role.IsDeleted &&
                  permission.IsActive &&
                  !permission.IsDeleted &&
                  permission.PermissionCode == code
            select permission.PermissionId
        ).AnyAsync(cancellationToken);
    }

    private static AppointmentResponse MapOwnAppointment(
        Appointment appointment,
        IReadOnlyList<AppointmentService> lines)
    {
        var mapped = MapAppointment(appointment, lines, []);
        var customerName = $"{appointment.Customer?.FirstName} {appointment.Customer?.LastName}".Trim();
        mapped.CustomerName = string.IsNullOrWhiteSpace(customerName) ? null : customerName;
        mapped.Notes = null;
        mapped.CancelledAt = null;
        mapped.CancelledByUserId = null;
        mapped.CancellationReason = null;
        mapped.CancellationRequest = CustomerCancellationRequest.None;
        mapped.StatusHistory = [];
        foreach (var line in mapped.Services)
        {
            line.ScheduleHistory = [];
            line.UnitPrice = 0;
        }

        return mapped;
    }

    private static bool IsOpenBooking(AppointmentStatus status) =>
        status is AppointmentStatus.Pending
            or AppointmentStatus.Confirmed
            or AppointmentStatus.CheckedIn
            or AppointmentStatus.InProgress;

    private static List<AppointmentService> OpenLines(Appointment appointment) =>
        appointment.AppointmentServices
            .Where(line => !line.IsDeleted && !line.IsCancelled)
            .OrderBy(line => line.Sequence)
            .ToList();

    private static CancellationRequestNotificationResponse DescribeNotice(
        Appointment appointment,
        string notificationType,
        IReadOnlyDictionary<long, string> stylistNames,
        bool cancellationRequestedAt)
    {
        var lines = OpenLines(appointment);
        var names = lines
            .Select(line => line.Service?.ServiceName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToList();
        var when = notificationType == CustomerBookingRequest.NotificationType
            ? lines.Select(line => line.PreferredStartTime).FirstOrDefault(time => time != null)
            : lines.Select(line => line.StartTime ?? line.PreferredStartTime).FirstOrDefault(time => time != null);
        var requestedAt = cancellationRequestedAt
            ? appointment.StatusHistory
                .Where(item =>
                    !item.IsDeleted &&
                    item.OldStatus == item.NewStatus &&
                    item.Reason == CustomerCancellationRequest.RequestedReason)
                .OrderByDescending(item => item.ChangedAt)
                .ThenByDescending(item => item.AppointmentStatusHistoryId)
                .Select(item => item.ChangedAt)
                .FirstOrDefault()
            : appointment.CreatedDate;
        var preferredId = lines.Select(line => line.PreferredEmployeeId).FirstOrDefault(id => id is > 0);
        var customerName = $"{appointment.Customer?.FirstName} {appointment.Customer?.LastName}".Trim();
        var scheduledCount = lines.Count(line => SchedulingStateCalculator.IsFullyScheduled(
            line.EmployeeId, line.StartTime, line.EndTime, line.IsCancelled));
        var allocation = scheduledCount == 0
            ? CustomerBookingRequest.Unallocated
            : scheduledCount == lines.Count
                ? SchedulingStateCalculator.Scheduled
                : CustomerBookingRequest.PartiallyScheduled;
        return new CancellationRequestNotificationResponse
        {
            NotificationType = notificationType,
            AppointmentId = appointment.AppointmentId,
            CustomerName = string.IsNullOrWhiteSpace(customerName)
                ? $"Customer {appointment.CustomerId}"
                : customerName,
            ServiceNames = names,
            ServiceName = names.Count == 0 ? string.Empty : string.Join(", ", names),
            AppointmentDate = appointment.AppointmentDate,
            AppointmentTime = when,
            BranchId = appointment.BranchId,
            BranchName = appointment.Branch?.BranchName ?? string.Empty,
            RequestedAt = requestedAt,
            RequestState = notificationType switch
            {
                CustomerBookingRequest.NotificationType => allocation,
                CustomerBookingRequest.AwaitingConfirmation => CustomerBookingRequest.AwaitingConfirmation,
                _ => CustomerCancellationRequest.Requested
            },
            PreferredStylistName = preferredId is > 0 && stylistNames.TryGetValue(preferredId.Value, out var stylist)
                ? stylist
                : null,
            AllocationState = allocation
        };
    }

    public async Task<AppointmentResponse> DeclineCancellationRequestAsync(
        long appointmentId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var appointment = await LockStaffAppointmentAsync(appointmentId, cancellationToken);
        if (CancellationState(appointment.StatusHistory) != CustomerCancellationRequest.Requested)
        {
            throw new SchedulingException("There is no cancellation request to decline.");
        }

        AddStatusHistory(
            appointment,
            appointment.Status,
            appointment.Status,
            CustomerCancellationRequest.DeclinedReason);
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await MapLoadedAppointmentAsync(appointment, cancellationToken);
    }

    public async Task<AppointmentResponse> ApproveCancellationRequestAsync(
        long appointmentId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var appointment = await LockStaffAppointmentAsync(appointmentId, cancellationToken);
        if (appointment.Status is AppointmentStatus.Completed or AppointmentStatus.Cancelled or AppointmentStatus.NoShow)
        {
            throw new SchedulingException("This appointment can no longer be cancelled.");
        }

        if (CancellationState(appointment.StatusHistory) != CustomerCancellationRequest.Requested)
        {
            throw new SchedulingException("There is no cancellation request to approve.");
        }

        var previous = appointment.Status;
        appointment.Status = AppointmentStatus.Cancelled;
        appointment.CancelledAt = DateTime.UtcNow;
        appointment.CancelledByUserId = _currentUser.UserId;
        appointment.CancellationReason = CustomerCancellationRequest.ApprovedReason;
        AddStatusHistory(appointment, previous, AppointmentStatus.Cancelled, CustomerCancellationRequest.ApprovedReason);

        var lines = await LoadLinesAsync(appointment.AppointmentId, cancellationToken);
        foreach (var line in lines)
        {
            CloseOpenLine(line, CustomerCancellationRequest.ApprovedReason);
        }

        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await MapLoadedAppointmentAsync(appointment, cancellationToken);
    }

    private async Task<CustomerOwnAppointmentResponse> LoadOwnAppointmentAsync(
        long appointmentId,
        Customer customer,
        CancellationToken cancellationToken)
    {
        var appointment = await _context.Appointments
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(item => item.Branch)
            .Include(item => item.StatusHistory)
            .Include(item => item.AppointmentServices)
                .ThenInclude(line => line.Service)
            .Include(item => item.AppointmentServices)
                .ThenInclude(line => line.Employee)
            .FirstAsync(item =>
                item.AppointmentId == appointmentId &&
                item.CustomerId == customer.CustomerId &&
                !item.IsDeleted,
                cancellationToken);
      var response = MapOwnAppointment(appointment);

        await AttachScheduleProposalsAsync(
            new List<CustomerOwnAppointmentResponse> { response },
            customer,
            cancellationToken);

        return response;          
     //   return MapOwnAppointment(appointment);
    }

    private static CustomerOwnAppointmentResponse MapOwnAppointment(Appointment appointment)
    {
        var lines = appointment.AppointmentServices
            .Where(item => !item.IsDeleted)
            .OrderBy(item => item.Sequence)
            .ToList();
        var line = lines.FirstOrDefault();
        var names = lines
            .Select(item => item.Service?.ServiceName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToList();
        return new CustomerOwnAppointmentResponse
        {
            AppointmentId = appointment.AppointmentId,
            BranchId = appointment.BranchId,
            BranchName = appointment.Branch?.BranchName ?? string.Empty,
            ServiceId = line?.ServiceId ?? 0,
            ServiceName = names.Count == 0 ? string.Empty : string.Join(", ", names),
            ServiceNames = names,
            AppointmentDate = appointment.AppointmentDate,
            PreferredStartTime = line?.PreferredStartTime,
            ScheduledStartTime = line?.StartTime,
            StylistName = lines.Select(item => item.Employee?.FirstName).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)),
            Status = appointment.Status.ToString(),
            CancellationRequest = CancellationState(appointment.StatusHistory),
            CreatedDate = appointment.CreatedDate
        };
    }
  /////////////////////////////////////////////////////
            private async Task AttachScheduleProposalsAsync(
            List<CustomerOwnAppointmentResponse> responses,
            Customer customer,
            CancellationToken cancellationToken)
        {
            var appointmentIds = responses
                .Select(item => item.AppointmentId)
                .Distinct()
                .ToList();

            if (appointmentIds.Count == 0)
                return;

            // Retrieve pending proposals belonging to these customer appointments.
            var proposals = await _context.AppointmentScheduleProposals
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(proposal =>
                    appointmentIds.Contains(proposal.AppointmentId) &&
                    proposal.TenantId == customer.TenantId &&
                    proposal.Status == "Pending" &&
                    !proposal.IsDeleted)
                .Include(proposal => proposal.Options)
                    .ThenInclude(option => option.Lines)
                        .ThenInclude(line => line.AppointmentService)
                            .ThenInclude(serviceLine => serviceLine.Service)
                .OrderByDescending(proposal => proposal.ProposedAt)
                .ToListAsync(cancellationToken);

            if (proposals.Count == 0)
                return;

            // Load stylist names separately using the proposed employee IDs.
            var employeeIds = proposals
                .SelectMany(proposal => proposal.Options)
                .SelectMany(option => option.Lines)
                .Where(line => !line.IsDeleted)
                .Select(line => line.ProposedEmployeeId)
                .Distinct()
                .ToList();

            var employees = await _context.Employees
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(employee =>
                    employeeIds.Contains(employee.EmployeeId) &&
                    employee.TenantId == customer.TenantId &&
                    !employee.IsDeleted)
                .Select(employee => new
                {
                    employee.EmployeeId,
                    employee.FirstName
                })
                .ToDictionaryAsync(
                    employee => employee.EmployeeId,
                    employee => employee.FirstName,
                    cancellationToken);

            // There should be only one active pending proposal per appointment.
            var proposalsByAppointment = proposals
                .GroupBy(proposal => proposal.AppointmentId)
                .ToDictionary(
                    group => group.Key,
                    group => group.First());

            foreach (var response in responses)
            {
                if (!proposalsByAppointment.TryGetValue(
                        response.AppointmentId,
                        out var proposal))
                {
                    continue;
                }

                response.ScheduleProposal = new CustomerScheduleProposalResponse
                {
                    ProposalId = proposal.AppointmentScheduleProposalId,
                    Status = proposal.Status,
                    ProposedAt = proposal.ProposedAt,
                    ExpiresAt = proposal.ExpiresAt,
                    RespondedAt = proposal.RespondedAt,

                    Options = proposal.Options
                        .Where(option =>
                            !option.IsDeleted &&
                            option.TenantId == customer.TenantId &&
                            option.BranchId == proposal.BranchId)
                        .OrderBy(option => option.OptionNumber)
                        .Select(option => new CustomerScheduleProposalOptionResponse
                        {
                            OptionId = option.AppointmentScheduleProposalOptionId,
                            OptionNumber = option.OptionNumber,
                            UsesPreferredStylist = option.UsesPreferredStylist,
                            DayDifference = option.DayDifference,
                            MinuteDifference = option.MinuteDifference,
                            Reason = option.Reason,

                            Lines = option.Lines
                                .Where(line =>
                                    !line.IsDeleted &&
                                    line.TenantId == customer.TenantId &&
                                    line.BranchId == proposal.BranchId)
                                .OrderBy(line => line.AppointmentService.Sequence)
                                .Select(line => new CustomerScheduleProposalLineResponse
                                {
                                    AppointmentServiceId = line.AppointmentServiceId,
                                    ServiceId = line.AppointmentService.ServiceId,
                                    ServiceName = line.AppointmentService.Service.ServiceName,
                                    ProposedEmployeeId = line.ProposedEmployeeId,

                                    StylistName = employees.TryGetValue(
                                        line.ProposedEmployeeId,
                                        out var stylistName)
                                            ? stylistName ?? string.Empty
                                            : string.Empty,

                                    ProposedStartTime = line.ProposedStartTime,
                                    ProposedEndTime = line.ProposedEndTime
                                })
                                .ToList()
                        })
                        .ToList()
                };
            }
        }
  /////////////////////////////////////////////////////
    private async Task AttachCancellationRequestsAsync(
        List<AppointmentResponse> appointments,
        CancellationToken cancellationToken)
    {
        var ids = appointments.Select(item => item.AppointmentId).ToList();
        if (ids.Count == 0) return;
        var history = await _context.AppointmentStatusHistories
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(item => ids.Contains(item.AppointmentId) && !item.IsDeleted)
            .Select(item => new
            {
                item.AppointmentId,
                item.AppointmentStatusHistoryId,
                item.ChangedAt,
                item.OldStatus,
                item.NewStatus,
                item.Reason
            })
            .ToListAsync(cancellationToken);
        foreach (var appointment in appointments)
        {
            appointment.CancellationRequest = CustomerCancellationRequest.FromHistory(
                history.Where(item => item.AppointmentId == appointment.AppointmentId)
                    .Select(item => new CancellationHistoryEntry(
                        item.ChangedAt,
                        item.AppointmentStatusHistoryId,
                        item.OldStatus,
                        item.NewStatus,
                        item.Reason)));
        }
    }

    private async Task<List<long>> EligibleStylistIdsAsync(
        long tenantId,
        long branchId,
        long serviceId,
        CancellationToken cancellationToken)
    {
        return await (
            from skill in _context.EmployeeServices.IgnoreQueryFilters().AsNoTracking()
            join employee in _context.Employees.IgnoreQueryFilters().AsNoTracking()
                on skill.EmployeeId equals employee.EmployeeId
            where skill.TenantId == tenantId &&
                  skill.BranchId == branchId &&
                  skill.ServiceId == serviceId &&
                  skill.IsActive &&
                  !skill.IsDeleted &&
                  employee.TenantId == tenantId &&
                  employee.BranchId == branchId &&
                  employee.IsActive &&
                  !employee.IsDeleted &&
                  employee.IsCustomerVisible
            select employee.EmployeeId
        ).Distinct().ToListAsync(cancellationToken);
    }

    private static string CancellationState(IEnumerable<AppointmentStatusHistory> history) =>
        CustomerCancellationRequest.FromHistory(history.Select(item => new CancellationHistoryEntry(
            item.ChangedAt,
            item.AppointmentStatusHistoryId,
            item.OldStatus,
            item.NewStatus,
            item.Reason)));

    private async Task LockAppointmentRowAsync(long appointmentId, CancellationToken cancellationToken)
    {
        var stamp = DateTime.UtcNow;
        var updated = await _context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Appointments SET ModifiedDate = {stamp} WHERE AppointmentId = {appointmentId} AND IsDeleted = 0",
            cancellationToken);
        if (updated == 0)
        {
            throw new SchedulingException("The appointment could not be found.");
        }
    }

    private async Task<Appointment> LockOwnAppointmentAsync(
        long appointmentId,
        Customer customer,
        CancellationToken cancellationToken)
    {
        var visible = await _context.Appointments
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(item =>
                item.AppointmentId == appointmentId &&
                item.CustomerId == customer.CustomerId &&
                item.TenantId == customer.TenantId &&
                !item.IsDeleted,
                cancellationToken);
        if (!visible)
        {
            throw new SchedulingException("The appointment could not be found.");
        }

        await LockAppointmentRowAsync(appointmentId, cancellationToken);
        _context.ChangeTracker.Clear();
        return await _context.Appointments
            .IgnoreQueryFilters()
            .Include(item => item.StatusHistory)
            .Include(item => item.AppointmentServices)
            .FirstAsync(item =>
                item.AppointmentId == appointmentId &&
                item.CustomerId == customer.CustomerId &&
                !item.IsDeleted,
                cancellationToken);
    }

    private async Task<Appointment> LockStaffAppointmentAsync(
        long appointmentId,
        CancellationToken cancellationToken)
    {
        var existing = await RequireAppointmentAsync(appointmentId, cancellationToken);
        await LockAppointmentRowAsync(existing.AppointmentId, cancellationToken);
        _context.ChangeTracker.Clear();
        return await _context.Appointments
            .IgnoreQueryFilters()
            .Include(item => item.StatusHistory)
            .FirstAsync(item => item.AppointmentId == existing.AppointmentId && !item.IsDeleted, cancellationToken);
    }

    private async Task<Customer> RequireSignedInCustomerAsync(CancellationToken cancellationToken)
    {
        if (_currentUser.UserCategory != UserCategory.Customer || _currentUser.CustomerId is not > 0)
        {
            throw new UnauthorizedAccessException("A customer sign-in is required.");
        }

        var tenantId = _currentUser.RequireTenantId();
        var customer = await _context.Customers
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                item => item.CustomerId == _currentUser.CustomerId &&
                    item.TenantId == tenantId &&
                    item.IsActive &&
                    !item.IsDeleted,
                cancellationToken);
        if (customer == null)
        {
            throw new UnauthorizedAccessException("The signed-in customer was not found.");
        }

        return customer;
    }

    public async Task<AppointmentResponse> UpdateAppointmentAsync(
        long appointmentId,
        UpdateAppointmentRequest request,
        CancellationToken cancellationToken = default)
    {
        var appointment = await RequireAppointmentAsync(appointmentId, cancellationToken);
        if (request.AppointmentDate == default)
        {
            throw new SchedulingException("Appointment date is required.");
        }

        if (appointment.Status != AppointmentStatus.Pending)
        {
            throw new SchedulingException(
                "The appointment can be edited only before the customer confirms it.");
        }

        var lines = await LoadLinesAsync(appointment.AppointmentId, cancellationToken);
        if (lines.Any(line => !line.IsCancelled && line.StartTime != null))
        {
            throw new SchedulingException(
                "The appointment can be edited only before a time slot is allocated.");
        }

        appointment.AppointmentDate = request.AppointmentDate;
        appointment.Notes = request.Notes;
        await _context.SaveChangesAsync(cancellationToken);
        return await MapLoadedAppointmentAsync(appointment, cancellationToken);
    }

    public async Task<AppointmentResponse> ChangeStatusAsync(
        long appointmentId,
        ChangeAppointmentStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        var appointment = await RequireAppointmentAsync(appointmentId, cancellationToken);
        var status = SchedulingGuard.ParseStatus(request.Status, appointment.Status);
        if (string.IsNullOrWhiteSpace(request.Status))
        {
            throw new SchedulingException("Appointment status is required.");
        }

        if (status == AppointmentStatus.Cancelled)
        {
            return await CancelAppointmentAsync(
                appointmentId,
                new CancelAppointmentRequest { Reason = request.Reason },
                cancellationToken);
        }

        if (appointment.Status == status)
        {
            throw new SchedulingException("The appointment already has that status.");
        }

        if (status == AppointmentStatus.Confirmed)
        {
            if (appointment.Status != AppointmentStatus.Pending)
            {
                throw new SchedulingException("Only a pending appointment can be confirmed.");
            }

            var lines = await LoadLinesAsync(appointment.AppointmentId, cancellationToken);
            var open = lines.Where(line => !line.IsCancelled).ToList();
            if (open.Count == 0 || open.Any(line => !SchedulingStateCalculator.IsFullyScheduled(
                    line.EmployeeId, line.StartTime, line.EndTime, line.IsCancelled)))
            {
                throw new SchedulingException("Allocate every service before confirming the appointment.");
            }
        }

        if (status == AppointmentStatus.Completed)
        {
            var lines = await LoadLinesAsync(appointment.AppointmentId, cancellationToken);
            var unfinished = lines.Any(line =>
                !line.IsDeleted &&
                line.LineStatus != ServiceLineStatus.Cancelled &&
                !line.IsCancelled &&
                line.LineStatus != ServiceLineStatus.Completed);
            if (unfinished)
            {
                throw new SchedulingException("Finish every service before completing the appointment.");
            }
        }

        var previous = appointment.Status;
        appointment.Status = status;
        appointment.CancelledAt = null;
        appointment.CancelledByUserId = null;
        appointment.CancellationReason = null;
        AddStatusHistory(appointment, previous, status, request.Reason);
        if (status == AppointmentStatus.NoShow)
        {
            var lines = await LoadLinesAsync(appointment.AppointmentId, cancellationToken);
            foreach (var line in lines)
            {
                CloseOpenLine(line, "The appointment was marked as a no-show.");
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
        return await MapLoadedAppointmentAsync(appointment, cancellationToken);
    }

    public async Task<AppointmentResponse> CancelAppointmentAsync(
        long appointmentId,
        CancelAppointmentRequest request,
        CancellationToken cancellationToken = default)
    {
        var appointment = await RequireAppointmentAsync(appointmentId, cancellationToken);
        if (appointment.Status == AppointmentStatus.Cancelled)
        {
            throw new SchedulingException("The appointment is already cancelled.");
        }

        var previous = appointment.Status;
        appointment.Status = AppointmentStatus.Cancelled;
        appointment.CancelledAt = DateTime.UtcNow;
        appointment.CancelledByUserId = _currentUser.UserId;
        appointment.CancellationReason = request.Reason;
        AddStatusHistory(appointment, previous, AppointmentStatus.Cancelled, request.Reason);

        var lines = await LoadLinesAsync(appointment.AppointmentId, cancellationToken);
        foreach (var line in lines)
        {
            CloseOpenLine(line, request.Reason);
        }

        await _context.SaveChangesAsync(cancellationToken);
        return await MapLoadedAppointmentAsync(appointment, cancellationToken);
    }

    public async Task<AppointmentServiceResponse> AddServiceAsync(
        long appointmentId,
        AddAppointmentServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        var appointment = await RequireOpenAppointmentAsync(appointmentId, cancellationToken);
        var service = await SchedulingGuard.RequireServiceAsync(
            _context,
            _currentUser,
            appointment.TenantId,
            appointment.BranchId,
            request.ServiceId,
            cancellationToken);

        var lines = await LoadLinesAsync(appointment.AppointmentId, cancellationToken);
        var line = new AppointmentService
        {
            TenantId = appointment.TenantId,
            BranchId = appointment.BranchId,
            AppointmentId = appointment.AppointmentId,
            ServiceId = service.ServiceId,
            DurationMinutes = service.DurationMinutes,
            UnitPrice = service.Price,
            Sequence = lines.Count == 0 ? 1 : lines.Max(item => item.Sequence) + 1,
            Notes = request.Notes,
            PreferredStartTime = request.PreferredStartTime,
            PreferredEndTime = request.PreferredEndTime,
            LineStatus = ServiceLineStatus.Pending
        };
        ValidatePreferredTimes(appointment.AppointmentDate, line.PreferredStartTime, line.PreferredEndTime);
        PrepareInsertedRowVersion(line);
        _context.AppointmentServices.Add(line);
        AddLineStatusHistory(line, null, ServiceLineStatus.Pending, "Initial", "Service added.");
        await _context.SaveChangesAsync(cancellationToken);
        return MapLine(line, []);
    }

    public async Task<AppointmentServiceResponse> UpdateServiceAsync(
        long appointmentId,
        long appointmentServiceId,
        UpdateAppointmentServiceRequest request,
        CancellationToken cancellationToken = default)
    {
        var line = await RequireLineAsync(appointmentId, appointmentServiceId, cancellationToken);
        ApplyRowVersion(line, request.RowVersion);
        if (line.IsCancelled)
        {
            throw new SchedulingException("A cancelled service line cannot be changed.");
        }

        line.Notes = request.Notes;
        TouchRowVersion(line);
        await SaveProtectingConcurrencyAsync(cancellationToken);
        return MapLine(line, await LoadScheduleHistoryAsync(line.AppointmentServiceId, cancellationToken));
    }

    public async Task<AppointmentServiceResponse> CancelServiceAsync(
        long appointmentId,
        long appointmentServiceId,
        string rowVersion,
        CancellationToken cancellationToken = default)
    {
        var line = await RequireLineAsync(appointmentId, appointmentServiceId, cancellationToken);
        ApplyRowVersion(line, rowVersion);
        if (line.IsCancelled || line.LineStatus == ServiceLineStatus.Cancelled)
        {
            throw new SchedulingException("The service line is already cancelled.");
        }

        if (line.LineStatus == ServiceLineStatus.Completed)
        {
            throw new SchedulingException("A completed service cannot be cancelled.");
        }

        CloseOpenLine(line, "Service cancelled.");
        var appointment = await RequireAppointmentAsync(appointmentId, cancellationToken);
        SyncAppointmentFromLines(appointment, await LoadLinesAsync(appointment.AppointmentId, cancellationToken));
        await SaveProtectingConcurrencyAsync(cancellationToken);
        return MapLine(line, await LoadScheduleHistoryAsync(line.AppointmentServiceId, cancellationToken));
    }

    public async Task<AppointmentServiceResponse> ScheduleServiceAsync(
    long appointmentId,
    long appointmentServiceId,
    ScheduleAppointmentServiceRequest request,
    CancellationToken cancellationToken = default)
{
    await using var transaction = await _context.Database.BeginTransactionAsync(
        IsolationLevel.Serializable,
        cancellationToken);

    // Verify access before locking the appointment row.
    await RequireOpenAppointmentAsync(
        appointmentId,
        cancellationToken);

    // Serialize scheduling operations for this appointment.
    await LockAppointmentRowAsync(
        appointmentId,
        cancellationToken);

    // Reload fresh data after acquiring the lock.
    _context.ChangeTracker.Clear();

    var appointment = await RequireOpenAppointmentAsync(
        appointmentId,
        cancellationToken);

    // Staff must not allocate while customer proposals are pending.
    await EnsureNoPendingScheduleProposalAsync(
        appointmentId,
        cancellationToken);

    var line = await RequireLineAsync(
        appointmentId,
        appointmentServiceId,
        cancellationToken);

    ApplyRowVersion(line, request.RowVersion);

    if (line.IsCancelled || line.LineStatus == ServiceLineStatus.Cancelled)
    {
        throw new SchedulingException("A cancelled service line cannot be scheduled.");
    }

    if (line.LineStatus == ServiceLineStatus.Completed)
    {
        throw new SchedulingException("A completed service cannot be reassigned.");
    }

    if (request.EndTime <= request.StartTime)
    {
        throw new SchedulingException("End time must be after start time.");
    }

    if (DateOnly.FromDateTime(request.StartTime) != appointment.AppointmentDate ||
        DateOnly.FromDateTime(request.EndTime) != appointment.AppointmentDate)
    {
        throw new SchedulingException("The service must be scheduled on the appointment date.");
    }

    if ((int)(request.EndTime - request.StartTime).TotalMinutes != line.DurationMinutes)
    {
        throw new SchedulingException("The scheduled length must match the service duration.");
    }

    await SchedulingGuard.RequireEmployeeAsync(
        _context,
        _currentUser,
        appointment.TenantId,
        appointment.BranchId,
        request.EmployeeId,
        cancellationToken);

    var capable = await _context.EmployeeServices.AnyAsync(
        capability =>
            capability.EmployeeId == request.EmployeeId &&
            capability.ServiceId == line.ServiceId &&
            capability.BranchId == appointment.BranchId &&
            capability.IsActive,
        cancellationToken);

    if (!capable)
    {
        throw new SchedulingException("The employee is not able to perform this service.");
    }

    var freeWindows = await EmployeeAvailabilityLoader.GetFreeWindowsAsync(
        _context,
        appointment.TenantId,
        appointment.BranchId,
        request.EmployeeId,
        appointment.AppointmentDate,
        line.AppointmentServiceId,
        cancellationToken);

    if (!AvailabilityMath.Fits(freeWindows, request.StartTime, request.EndTime))
    {
        throw new SchedulingConflictException(
            "The employee is not available for that time.");
    }

    var changed = line.EmployeeId != request.EmployeeId ||
        line.StartTime != request.StartTime ||
        line.EndTime != request.EndTime;

    if (changed)
    {
        _context.AppointmentServiceScheduleHistories.Add(
            new AppointmentServiceScheduleHistory
            {
                TenantId = appointment.TenantId,
                BranchId = appointment.BranchId,
                AppointmentServiceId = line.AppointmentServiceId,
                OldEmployeeId = line.EmployeeId,
                NewEmployeeId = request.EmployeeId,
                OldStartTime = line.StartTime,
                NewStartTime = request.StartTime,
                OldEndTime = line.EndTime,
                NewEndTime = request.EndTime,
                ChangedAt = DateTime.UtcNow,
                ChangedByUserId = _currentUser.UserId,
                Reason = request.Reason
            });
    }

    var previousEmployeeId = line.EmployeeId;
    var previousStatus = line.LineStatus;

    line.EmployeeId = request.EmployeeId;
    line.StartTime = request.StartTime;
    line.EndTime = request.EndTime;

    RecordAssignment(
        line,
        previousEmployeeId,
        previousStatus,
        request.Reason);

    TouchRowVersion(line);

    await SaveProtectingConcurrencyAsync(cancellationToken);

    await transaction.CommitAsync(cancellationToken);

    return MapLine(
        line,
        await LoadScheduleHistoryAsync(
            line.AppointmentServiceId,
            cancellationToken));
}
//////////////////////////////////////////////////////////////////////////

private async Task CreateScheduleProposalsAsync(
    Appointment appointment,
    CancellationToken cancellationToken)
{
    var recommendations = await RecommendAllocationAsync(
        appointment.AppointmentId,
        cancellationToken);

    if (recommendations.Options.Count == 0)
    {
        return;
    }

    var proposedAt = DateTime.UtcNow;

    var proposal = new AppointmentScheduleProposal
    {
        TenantId = appointment.TenantId,
        BranchId = appointment.BranchId,
        AppointmentId = appointment.AppointmentId,
        ProposedByUserId = null,
        Status = "Pending",
        ProposedAt = proposedAt,
        ExpiresAt = proposedAt.AddMinutes(30)
    };

    foreach (var recommendation in recommendations.Options)
    {
        var option = new AppointmentScheduleProposalOption
        {
            TenantId = appointment.TenantId,
            BranchId = appointment.BranchId,
            OptionNumber = recommendation.Rank,
            UsesPreferredStylist = recommendation.UsesPreferredStylist,
            DayDifference = recommendation.DayDifference,
            MinuteDifference = recommendation.MinuteDifference,
            Reason = recommendation.Reason
        };

        foreach (var recommendedLine in recommendation.Lines)
        {
            option.Lines.Add(new AppointmentScheduleProposalLine
            {
                TenantId = appointment.TenantId,
                BranchId = appointment.BranchId,
                AppointmentServiceId = recommendedLine.AppointmentServiceId,
                ProposedEmployeeId = recommendedLine.EmployeeId,
                ProposedStartTime = recommendedLine.StartTime,
                ProposedEndTime = recommendedLine.EndTime
            });
        }

        proposal.Options.Add(option);
    }

    _context.AppointmentScheduleProposals.Add(proposal);

    await _context.SaveChangesAsync(cancellationToken);
}

private async Task EnsureNoPendingScheduleProposalAsync(
    long appointmentId,
    CancellationToken cancellationToken)
{
    var now = DateTime.UtcNow;

    var hasActivePendingProposal =
        await _context.AppointmentScheduleProposals.AnyAsync(
            proposal =>
                proposal.AppointmentId == appointmentId &&
                proposal.Status == "Pending" &&
                proposal.ExpiresAt > now &&
                !proposal.IsDeleted,
            cancellationToken);

    if (hasActivePendingProposal)
    {
        throw new SchedulingException(
            "This appointment has schedule options awaiting the customer's response. " +
            "The customer must accept an option before staff can allocate the appointment.");
    }
}

//////////////////////////////////////////////////////////////////////////////
    private async Task<Appointment> RequireAppointmentAsync(
        long appointmentId,
        CancellationToken cancellationToken)
    {
        var tenantId = _currentUser.RequireTenantId();
        return await _context.Appointments.RequireOwnedAsync(
            _currentUser,
            appointment => appointment.AppointmentId == appointmentId && appointment.TenantId == tenantId,
            appointment => appointment.BranchId,
            cancellationToken);
    }

    private async Task<Appointment> RequireOpenAppointmentAsync(
        long appointmentId,
        CancellationToken cancellationToken)
    {
        var appointment = await RequireAppointmentAsync(appointmentId, cancellationToken);
        if (appointment.Status is AppointmentStatus.Cancelled
            or AppointmentStatus.Completed
            or AppointmentStatus.NoShow)
        {
            throw new SchedulingException("Services cannot be changed on a closed appointment.");
        }

        return appointment;
    }

    private async Task<AppointmentService> RequireLineAsync(
        long appointmentId,
        long appointmentServiceId,
        CancellationToken cancellationToken)
    {
        var appointment = await RequireAppointmentAsync(appointmentId, cancellationToken);
        var line = await _context.AppointmentServices
            .FirstOrDefaultAsync(
                item => item.AppointmentServiceId == appointmentServiceId &&
                    item.AppointmentId == appointment.AppointmentId,
                cancellationToken);

        if (line == null)
        {
            throw new KeyNotFoundException();
        }

        return line;
    }

    private async Task<List<AppointmentService>> LoadLinesAsync(
        long appointmentId,
        CancellationToken cancellationToken)
    {
        return await _context.AppointmentServices
            .Where(line => line.AppointmentId == appointmentId)
            .OrderBy(line => line.Sequence)
            .ToListAsync(cancellationToken);
    }

    private async Task<List<AppointmentStatusHistory>> LoadStatusHistoryAsync(
        long appointmentId,
        CancellationToken cancellationToken)
    {
        return await _context.AppointmentStatusHistories
            .Where(item => item.AppointmentId == appointmentId)
            .OrderBy(item => item.ChangedAt)
            .ThenBy(item => item.AppointmentStatusHistoryId)
            .ToListAsync(cancellationToken);
    }

    private async Task<List<AppointmentServiceScheduleHistory>> LoadScheduleHistoryAsync(
        long appointmentServiceId,
        CancellationToken cancellationToken)
    {
        return await _context.AppointmentServiceScheduleHistories
            .Where(item => item.AppointmentServiceId == appointmentServiceId)
            .OrderBy(item => item.ChangedAt)
            .ThenBy(item => item.AppointmentServiceScheduleHistoryId)
            .ToListAsync(cancellationToken);
    }

    private async Task<AppointmentResponse> MapLoadedAppointmentAsync(
        Appointment appointment,
        CancellationToken cancellationToken)
    {
        var lines = await LoadLinesAsync(appointment.AppointmentId, cancellationToken);
        var history = await LoadStatusHistoryAsync(appointment.AppointmentId, cancellationToken);
        var lineIds = lines.Select(line => line.AppointmentServiceId).ToArray();
        var scheduleHistory = await _context.AppointmentServiceScheduleHistories
            .Where(item => lineIds.Contains(item.AppointmentServiceId))
            .ToListAsync(cancellationToken);

        return MapAppointment(appointment, lines, history, scheduleHistory);
    }

    private void CloseOpenLine(AppointmentService line, string? reason)
    {
        if (line.IsDeleted || line.LineStatus == ServiceLineStatus.Completed)
        {
            return;
        }

        if (line.LineStatus == ServiceLineStatus.Cancelled || line.IsCancelled)
        {
            line.IsCancelled = true;
            line.LineStatus = ServiceLineStatus.Cancelled;
            return;
        }

        var previous = line.LineStatus;
        line.LineStatus = ServiceLineStatus.Cancelled;
        line.IsCancelled = true;
        TouchRowVersion(line);
        AddLineStatusHistory(line, previous, ServiceLineStatus.Cancelled, "Cancel", reason);
    }

    private void RecordAssignment(
        AppointmentService line,
        long? previousEmployeeId,
        ServiceLineStatus previousStatus,
        string? reason)
    {
        if (previousStatus == ServiceLineStatus.Pending)
        {
            line.LineStatus = ServiceLineStatus.Assigned;
            line.IsCancelled = false;
            AddLineStatusHistory(line, previousStatus, ServiceLineStatus.Assigned, "Assign", reason);
            return;
        }

        if (previousEmployeeId != line.EmployeeId &&
            previousStatus is ServiceLineStatus.Assigned or ServiceLineStatus.InProgress)
        {
            AddLineStatusHistory(line, previousStatus, previousStatus, "Reassign", reason);
        }
    }

    private void SyncAppointmentFromLines(Appointment appointment, IReadOnlyList<AppointmentService> lines)
    {
        if (appointment.Status is AppointmentStatus.Cancelled
            or AppointmentStatus.NoShow
            or AppointmentStatus.Completed)
        {
            return;
        }

        var applicable = lines
            .Where(line => !line.IsDeleted && line.LineStatus != ServiceLineStatus.Cancelled && !line.IsCancelled)
            .ToList();
        if (applicable.Count == 0)
        {
            return;
        }

        if (applicable.All(line => line.LineStatus == ServiceLineStatus.Completed))
        {
            var previous = appointment.Status;
            appointment.Status = AppointmentStatus.Completed;
            AddStatusHistory(appointment, previous, AppointmentStatus.Completed, "All services are complete.");
            return;
        }

        if (applicable.Any(line => line.LineStatus == ServiceLineStatus.InProgress) &&
            appointment.Status is AppointmentStatus.Confirmed or AppointmentStatus.CheckedIn)
        {
            var previous = appointment.Status;
            appointment.Status = AppointmentStatus.InProgress;
            AddStatusHistory(appointment, previous, AppointmentStatus.InProgress, "A service has started.");
        }
    }

    /// The transition time is the server clock. The request cannot supply it.
    private void AddLineStatusHistory(
        AppointmentService line,
        ServiceLineStatus? oldStatus,
        ServiceLineStatus newStatus,
        string action,
        string? reason)
    {
        _context.AppointmentServiceStatusHistories.Add(new AppointmentServiceStatusHistory
        {
            TenantId = line.TenantId,
            BranchId = line.BranchId,
            AppointmentId = line.AppointmentId,
            Appointment = line.AppointmentId == 0 ? line.Appointment : null,
            AppointmentService = line,
            OldStatus = oldStatus,
            NewStatus = newStatus,
            EmployeeId = line.EmployeeId,
            ChangedAt = DateTime.UtcNow,
            ChangedByUserId = _currentUser.UserId,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            Action = action
        });
    }

    private void AddStatusHistory(
        Appointment appointment,
        AppointmentStatus? oldStatus,
        AppointmentStatus newStatus,
        string? reason)
    {
        _context.AppointmentStatusHistories.Add(new AppointmentStatusHistory
        {
            TenantId = appointment.TenantId,
            BranchId = appointment.BranchId,
            AppointmentId = appointment.AppointmentId,
            Appointment = appointment,
            OldStatus = oldStatus,
            NewStatus = newStatus,
            ChangedAt = DateTime.UtcNow,
            ChangedByUserId = _currentUser.UserId,
            Reason = reason
        });
    }

    private void ApplyRowVersion(AppointmentService line, string rowVersion)
    {
        _context.Entry(line).Property(item => item.RowVersion).OriginalValue =
            SchedulingGuard.ReadRowVersion(rowVersion);
    }

    private void PrepareInsertedRowVersion(AppointmentService line)
    {
        if (!_context.Database.IsSqlServer())
        {
            line.RowVersion = Guid.NewGuid().ToByteArray();
        }
    }

    private void TouchRowVersion(AppointmentService line)
    {
        if (!_context.Database.IsSqlServer())
        {
            line.RowVersion = Guid.NewGuid().ToByteArray();
        }
    }

    private async Task SaveProtectingConcurrencyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new SchedulingConflictException(
                "The service line was changed by someone else. Reload it and try again.");
        }
    }

    private static AppointmentResponse MapAppointment(
        Appointment appointment,
        IEnumerable<AppointmentService> lines,
        IEnumerable<AppointmentStatusHistory> statusHistory,
        IEnumerable<AppointmentServiceScheduleHistory>? scheduleHistory = null)
    {
        var lineList = lines.OrderBy(line => line.Sequence).ToList();
        var scheduleLookup = (scheduleHistory ?? [])
            .GroupBy(item => item.AppointmentServiceId)
            .ToDictionary(group => group.Key, group => group.ToList());
        var mappedLines = lineList
            .Select(line => MapLine(
                line,
                scheduleLookup.TryGetValue(line.AppointmentServiceId, out var history)
                    ? history
                    : []))
            .ToList();
        var state = SchedulingStateCalculator.Calculate(mappedLines.Select(line =>
            new ScheduleLineState(line.IsCancelled, line.IsFullyScheduled)));

        return new AppointmentResponse
        {
            AppointmentId = appointment.AppointmentId,
            TenantId = appointment.TenantId,
            BranchId = appointment.BranchId,
            CustomerId = appointment.CustomerId,
            AppointmentDate = appointment.AppointmentDate,
            Status = appointment.Status.ToString(),
            SchedulingState = state,
            NeedsScheduling = SchedulingStateCalculator.NeedsScheduling(appointment.Status, state),
            Notes = appointment.Notes,
            CancelledAt = appointment.CancelledAt,
            CancelledByUserId = appointment.CancelledByUserId,
            CancellationReason = appointment.CancellationReason,
            CancellationRequest = CancellationState(statusHistory),
            Services = mappedLines,
            StatusHistory = statusHistory
                .OrderBy(item => item.ChangedAt)
                .Select(item => new AppointmentStatusHistoryResponse
                {
                    AppointmentStatusHistoryId = item.AppointmentStatusHistoryId,
                    OldStatus = item.OldStatus?.ToString(),
                    NewStatus = item.NewStatus.ToString(),
                    ChangedAt = item.ChangedAt,
                    ChangedByUserId = item.ChangedByUserId,
                    Reason = item.Reason
                })
                .ToList()
        };
    }

    private static void ValidatePreferredTimes(DateOnly appointmentDate, DateTime? start, DateTime? end)
    {
        if (start is null && end is null)
        {
            return;
        }

        if (start is null || end is null)
        {
            throw new SchedulingException("Enter both preferred start and preferred finish.");
        }

        if (end <= start)
        {
            throw new SchedulingException("Preferred finish must be after preferred start.");
        }

        if (DateOnly.FromDateTime(start.Value) != appointmentDate ||
            DateOnly.FromDateTime(end.Value) != appointmentDate)
        {
            throw new SchedulingException("The preferred time must be on the appointment date.");
        }
    }

    private static AppointmentServiceResponse MapLine(
        AppointmentService line,
        IEnumerable<AppointmentServiceScheduleHistory> history)
    {
        return new AppointmentServiceResponse
        {
            AppointmentServiceId = line.AppointmentServiceId,
            AppointmentId = line.AppointmentId,
            BranchId = line.BranchId,
            ServiceId = line.ServiceId,
            EmployeeId = line.EmployeeId,
            StartTime = line.StartTime,
            EndTime = line.EndTime,
            PreferredStartTime = line.PreferredStartTime,
            PreferredEndTime = line.PreferredEndTime,
            DurationMinutes = line.DurationMinutes,
            UnitPrice = line.UnitPrice,
            ServiceName = line.Service?.ServiceName,
            Sequence = line.Sequence,
            Notes = line.Notes,
            IsCancelled = line.IsCancelled,
            LineStatus = line.LineStatus.ToString(),
            IsFullyScheduled = SchedulingStateCalculator.IsFullyScheduled(
                line.EmployeeId,
                line.StartTime,
                line.EndTime,
                line.IsCancelled),
            RowVersion = line.RowVersion.Length == 0
                ? string.Empty
                : SchedulingGuard.WriteRowVersion(line.RowVersion),
            ScheduleHistory = history
                .OrderBy(item => item.ChangedAt)
                .Select(item => new AppointmentServiceScheduleHistoryResponse
                {
                    AppointmentServiceScheduleHistoryId = item.AppointmentServiceScheduleHistoryId,
                    OldEmployeeId = item.OldEmployeeId,
                    NewEmployeeId = item.NewEmployeeId,
                    OldStartTime = item.OldStartTime,
                    NewStartTime = item.NewStartTime,
                    OldEndTime = item.OldEndTime,
                    NewEndTime = item.NewEndTime,
                    ChangedAt = item.ChangedAt,
                    ChangedByUserId = item.ChangedByUserId,
                    Reason = item.Reason
                })
                .ToList()
        };
    }
}
