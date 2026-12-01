using SalonBooking.Application.Features.Customer.DTOs;
using SalonBooking.Application.Interfaces;
using SalonBooking.Application.Common;
using SalonBooking.Application.Common.Settings;
using SalonBooking.Persistence.Context;
using SalonBooking.Domain.Entities;
using SalonBooking.Application.Documents;
using SalonBooking.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace SalonBooking.Infrastructure.Services;

public class CustomerService : ICustomerService
{
    private readonly SalonBookingDbContext _context;
     private readonly ICurrentUserService _currentUserService;
    private readonly IDocumentNumberService _numbers;
    private readonly CustomerOnboardingCoordinator _onboarding;
    private readonly CustomerOnboardingOptions _onboardingOptions;

    public CustomerService(
        SalonBookingDbContext context,
        ICurrentUserService currentUserService,
        IDocumentNumberService numbers,
        CustomerOnboardingCoordinator onboarding,
        IOptions<CustomerOnboardingOptions> onboardingOptions)
    {
            _context = context;
            _currentUserService = currentUserService;
            _numbers = numbers;
            _onboarding = onboarding;
            _onboardingOptions = onboardingOptions.Value;
    }

    public async Task<CustomerResponse> CreateAsync(
        CreateCustomerRequest request,
        CancellationToken cancellationToken = default)
    {
        var prepared = await _numbers.ExecuteAsync(
            () => CreatePreparedAsync(request, cancellationToken),
            cancellationToken);
        return await _onboarding.DeliverAsync(prepared, cancellationToken);
    }

    public Task<CustomerResponse> ResendOnboardingAsync(
        long customerId,
        bool whatsAppOptIn,
        CancellationToken cancellationToken = default)
    {
        return _onboarding.ResendAsync(customerId, whatsAppOptIn, cancellationToken);
    }

    private async Task<PreparedOnboarding> CreatePreparedAsync(
        CreateCustomerRequest request,
        CancellationToken cancellationToken)
    {
        var tenantId = _currentUserService.RequireTenantId();
        var branchId = _currentUserService.ResolveBranchId(request.BranchId);

        var tenant = await _context.Tenants
            .FirstOrDefaultAsync(t =>
                t.TenantId == tenantId,
                cancellationToken);
        if (tenant == null)
            throw new KeyNotFoundException();

        var branch = await _context.Branches
        .FirstOrDefaultAsync(b =>
        b.BranchId == branchId &&
        b.TenantId == tenantId,
        cancellationToken);
        if (branch == null)
            throw new KeyNotFoundException();

        var mobile = NormalizeOptionalMobile(request.MobileNo);
        var customer = new Customer
        {
            TenantId = tenantId,
            BranchId = branchId,
            CustomerCode = await _numbers.NextCodeAsync(tenantId, DocSeriesKind.Customer, cancellationToken),
            FirstName = request.FirstName.Trim(),
            LastName = request.LastName.Trim(),
            MobileNo = mobile ?? string.Empty,
            Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim(),
            Gender = request.Gender,
            DateOfBirth = request.DateOfBirth,
            Remarks = request.Remarks,
        };

        _context.Customers.Add(customer);
        await _context.SaveChangesAsync(cancellationToken);
        return await _onboarding.PrepareForCreateAsync(customer, request.WhatsAppOptIn, cancellationToken);
    }

    private string? NormalizeOptionalMobile(string? mobileNo)
    {
        if (string.IsNullOrWhiteSpace(mobileNo))
        {
            return null;
        }

        if (!MobileNumber.TryNormalize(mobileNo, _onboardingOptions.CountryCallingCode, out var normalized))
        {
            throw new IdentityException("Mobile number must contain exactly 10 digits.");
        }

        return normalized;
    }

  public async Task<PagedResult<CustomerResponse>> GetCustomersAsync(CustomerQueryRequest request)
  {
    var query = _context.Customers.Where(c => c.IsActive &&
    c.TenantId == _currentUserService.TenantId &&
        !c.IsDeleted).AsQueryable();
    if (_currentUserService.BranchId is long customerBranchId and > 0)
    {
        query = query.Where(customer => customer.BranchId == customerBranchId);
    }
    if (!string.IsNullOrWhiteSpace(request.Search))
    {
    query = query.Where(c =>
        c.FirstName.Contains(request.Search) ||
        c.LastName.Contains(request.Search) ||
        c.MobileNo.Contains(request.Search) ||
        c.Email.Contains(request.Search) ||
        c.CustomerCode.Contains(request.Search));
    }
    if (!string.IsNullOrWhiteSpace(request.Gender))
    {
    query = query.Where(c => c.Gender == request.Gender);
    }

    query = request.SortBy.ToLower() switch
    {
    "firstname" => request.SortOrder == "desc"
        ? query.OrderByDescending(c => c.FirstName)
        : query.OrderBy(c => c.FirstName),

    "lastname" => request.SortOrder == "desc"
        ? query.OrderByDescending(c => c.LastName)
        : query.OrderBy(c => c.LastName),

    "customercode" => request.SortOrder == "desc"
        ? query.OrderByDescending(c => c.CustomerCode)
        : query.OrderBy(c => c.CustomerCode),

    _ => query.OrderByDescending(c => c.CustomerId)
   };

   var totalRecords = await query.CountAsync();

   var customers = await query
    .Skip((request.Page - 1) * request.PageSize)
    .Take(request.PageSize)
    .ToListAsync();

    var items = customers.Select(CustomerResponse.From).ToList();

    return new PagedResult<CustomerResponse>
    {
    Page = request.Page,
    PageSize = request.PageSize,
    TotalRecords = totalRecords,
    TotalPages = (int)Math.Ceiling((double)totalRecords / request.PageSize),
    Items = items
    };
  }

  public async Task<List<CustomerResponse>> GetAllAsync()
    {
        var customers = await _context.Customers
            .Where(c => c.TenantId == _currentUserService.TenantId && c.IsActive ) //&& !c.IsDeleted
            .OrderBy(c => c.CustomerCode)
            .ToListAsync();

        return customers.Select(CustomerResponse.From).ToList();
    }

public async Task<CustomerResponse?> GetByIdAsync(long customerId)
{
    var tenantId = _currentUserService.RequireTenantId();
    var customer = await _context.Customers.RequireOwnedAsync(
        _currentUserService,
        item => item.CustomerId == customerId &&
                item.TenantId == tenantId &&
                !item.IsDeleted,
        item => item.BranchId);

    return CustomerResponse.From(customer);
}

public async Task<CustomerResponse> UpdateAsync(
  
    long customerId,
    UpdateCustomerRequest request)
{
    var tenantId = _currentUserService.RequireTenantId();
    var customer = await _context.Customers.RequireOwnedAsync(
        _currentUserService,
        item => item.CustomerId == customerId &&
                item.TenantId == tenantId &&
                !item.IsDeleted,
        item => item.BranchId);
    var branchId = _currentUserService.ResolveBranchId(request.BranchId);

           var tenant = await _context.Tenants
            .FirstOrDefaultAsync(t =>
                t.TenantId == tenantId); // &&
                //!t.IsDeleted);

        if (tenant == null)
            throw new KeyNotFoundException();

        var branch = await _context.Branches
            .FirstOrDefaultAsync(b =>
            b.BranchId == branchId &&
            b.TenantId == tenantId &&
            b.IsActive); // &&
         //   !b.IsDeleted);

            if (branch == null)
                throw new KeyNotFoundException();    

        var mobile = NormalizeOptionalMobile(request.MobileNo);
        var linkedUser = await _context.Users.IgnoreQueryFilters().AnyAsync(user =>
            user.CustomerId == customer.CustomerId &&
            !user.IsDeleted &&
            user.TenantId == tenantId);
        var currentMobile = string.IsNullOrWhiteSpace(customer.MobileNo) ? null : customer.MobileNo;
        if (linkedUser && !string.Equals(currentMobile, mobile, StringComparison.Ordinal))
        {
            throw new IdentityException(
                "This customer already has a sign-in account. The mobile number was not changed.");
        }

        if (mobile != null)
        {
            var exists = await _context.Customers.IgnoreQueryFilters().AnyAsync(c =>
                c.TenantId == tenantId &&
                !c.IsDeleted &&
                c.MobileNo == mobile &&
                c.CustomerId != customerId);
            if (exists)
            {
                throw new IdentityException(
                    "A customer with this mobile number already exists in this salon. The existing record was not changed.");
            }
        }

    customer.FirstName = request.FirstName;
    customer.LastName = request.LastName;
    customer.MobileNo = mobile ?? string.Empty;
    customer.Email = request.Email;
    customer.Gender = request.Gender;
    customer.DateOfBirth = request.DateOfBirth;
    customer.Remarks = request.Remarks;
    customer.IsActive = request.IsActive;
    //customer.TenantId = request.TenantId;
    customer.BranchId = branchId; 

    await _context.SaveChangesAsync();

    return CustomerResponse.From(customer);
}

public async Task DeleteAsync(long customerId)
    {
        var tenantId = _currentUserService.RequireTenantId();
        var customer = await _context.Customers.RequireOwnedAsync(
            _currentUserService,
            item => item.CustomerId == customerId &&
                    item.TenantId == tenantId &&
                    !item.IsDeleted,
            item => item.BranchId);

        customer.IsActive = false;
        customer.IsDeleted = true;

        await _context.SaveChangesAsync();
    }
}