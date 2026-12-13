using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SalonBooking.Application.Common;
using SalonBooking.Application.Common.Settings;
using SalonBooking.Application.Features.Customer;
using SalonBooking.Application.Features.Customer.DTOs;
using SalonBooking.Application.Interfaces;
using SalonBooking.Application.Security;
using SalonBooking.Domain.Entities;
using SalonBooking.Domain.Enums;
using SalonBooking.Infrastructure.Authentication;
using SalonBooking.Infrastructure.Security;
using SalonBooking.Persistence.Context;

namespace SalonBooking.Infrastructure.Services;

public sealed class CustomerOnboardingCoordinator
{
    private readonly SalonBookingDbContext _context;
    private readonly ICurrentUserService _currentUser;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly CustomerOnboardingOptions _options;
    private readonly ICustomerOnboardingSender _sender;
    private readonly ILogger<CustomerOnboardingCoordinator> _logger;

    public CustomerOnboardingCoordinator(
        SalonBookingDbContext context,
        ICurrentUserService currentUser,
        IPasswordHasher<User> passwordHasher,
        IOptions<CustomerOnboardingOptions> options,
        ICustomerOnboardingSender sender,
        ILogger<CustomerOnboardingCoordinator> logger)
    {
        _context = context;
        _currentUser = currentUser;
        _passwordHasher = passwordHasher;
        _options = options.Value;
        _sender = sender;
        _logger = logger;
    }

    internal Task<PreparedOnboarding> PrepareForCreateAsync(
        Customer customer,
        bool whatsAppOptIn,
        CancellationToken cancellationToken)
    {
        return PrepareNewCustomerAsync(customer, whatsAppOptIn, cancellationToken);
    }

    internal Task<CustomerResponse> DeliverAsync(
        PreparedOnboarding prepared,
        CancellationToken cancellationToken)
    {
        return DeliverCoreAsync(prepared, cancellationToken);
    }

    public async Task<CustomerResponse> ResendAsync(
        long customerId,
        bool whatsAppOptIn,
        CancellationToken cancellationToken)
    {
        var tenantId = _currentUser.RequireTenantId();
        var customer = await _context.Customers.RequireOwnedAsync(
            _currentUser,
            item => item.CustomerId == customerId && item.TenantId == tenantId && !item.IsDeleted,
            item => item.BranchId,
            cancellationToken);

        if (!MobileNumber.TryNormalize(customer.MobileNo, _options.CountryCallingCode, out _))
        {
            throw new IdentityException(
                "A 10-digit mobile number is required before a sign-in account or WhatsApp message can be created.");
        }
///////////////////add nem
        var onboardingConsent = await _context.CustomerOnboardings
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                item => item.CustomerId == customer.CustomerId &&
                        item.TenantId == tenantId &&
                        !item.IsDeleted,
                cancellationToken);

        if (!whatsAppOptIn)
        {
            var linkedUser = await _context.Users.IgnoreQueryFilters().AnyAsync(
                item => item.CustomerId == customer.CustomerId &&
                        item.TenantId == tenantId &&
                        !item.IsDeleted,
                cancellationToken);
            var hasSavedConsent = onboardingConsent?.WhatsAppOptIn == true;
            var noConsent = CustomerResponse.From(customer, hasSavedConsent);
            noConsent.AccountCreated = linkedUser;
            noConsent.PendingActivation = linkedUser && onboardingConsent?.AccountActivated != true;
            noConsent.OnboardingStatus = hasSavedConsent
                ? CustomerOnboardingStatus.NotStarted
                : CustomerOnboardingStatus.SkippedNoConsent;
            noConsent.OnboardingMessage = hasSavedConsent
                ? "No WhatsApp message was sent because consent was not confirmed for this resend request."
                : "No WhatsApp message was sent because the customer has not given onboarding consent.";
            return noConsent;
        }

        if (onboardingConsent?.WhatsAppOptIn != true)
        {
            throw new IdentityException(
                "Record the customer's WhatsApp onboarding consent before resending the message.");
        }
/// //////add new
        PreparedOnboarding prepared;
        if (_context.Database.CurrentTransaction != null)
        {
            prepared = await PrepareExistingCustomerAsync(customer, whatsAppOptIn, cancellationToken);
        }
        else
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            prepared = await PrepareExistingCustomerAsync(customer, whatsAppOptIn, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return await DeliverCoreAsync(prepared, cancellationToken);
    }

    private async Task<PreparedOnboarding> PrepareNewCustomerAsync(
        Customer customer,
        bool whatsAppOptIn,
        CancellationToken cancellationToken)
    {
        if (!MobileNumber.TryNormalize(customer.MobileNo, _options.CountryCallingCode, out var mobile))
        {
            return PreparedOnboarding.WithoutAccount(
                customer,
                CustomerOnboardingStatus.SkippedNoMobile,
                "The customer was saved. No sign-in account was created because there is no mobile number.");
        }

        await RejectDuplicateLoginAsync(customer.TenantId, mobile, customer.CustomerId, null, cancellationToken);
        var user = await CreateCustomerUserAsync(customer, mobile, cancellationToken);
        var onboarding = NewOnboarding(customer, user, whatsAppOptIn);
        var code = IssueActivationCode(user, onboarding);
        _context.CustomerOnboardings.Add(onboarding);
        await SaveHandlingCollisionAsync(cancellationToken);
        return PreparedOnboarding.ForDelivery(customer, onboarding, code, whatsAppOptIn);
    }

    private async Task<PreparedOnboarding> PrepareExistingCustomerAsync(
        Customer customer,
        bool whatsAppOptIn,
        CancellationToken cancellationToken)
    {
        var mobile = RequiredMobile(customer.MobileNo);
        var onboarding = await _context.CustomerOnboardings
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                item => item.CustomerId == customer.CustomerId && !item.IsDeleted,
                cancellationToken);
        var user = await _context.Users
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                item => item.CustomerId == customer.CustomerId && !item.IsDeleted,
                cancellationToken);

        if (user != null && user.TenantId != customer.TenantId)
        {
            throw new IdentityException(
                "This customer is linked to a sign-in account in another salon. The records were not changed.");
        }

        if (onboarding?.AccountActivated == true)
        {
            return PreparedOnboarding.WithoutSend(
                customer,
                onboarding,
                CustomerOnboardingStatus.AlreadyActivated,
                "This customer has already activated their account. A new activation message was not sent.",
                accountCreated: true,
                pendingActivation: false);
        }

        if (onboarding != null &&
            onboarding.DeliveryStatus == CustomerOnboardingStatus.Sent &&
            onboarding.ActivationConsumedAt == null &&
            onboarding.ActivationExpiresAt > DateTime.UtcNow)
        {
            return PreparedOnboarding.WithoutSend(
                customer,
                onboarding,
                CustomerOnboardingStatus.AlreadySent,
                "An onboarding message was already sent and is still valid. Another message was not sent.",
                accountCreated: user != null,
                pendingActivation: true);
        }

        if (user == null)
        {
            await RejectDuplicateLoginAsync(customer.TenantId, mobile, customer.CustomerId, null, cancellationToken);
            user = await CreateCustomerUserAsync(customer, mobile, cancellationToken);
        }
        else if (!string.Equals(user.Username, mobile, StringComparison.Ordinal))
        {
            throw new IdentityException(
                "This customer already has a sign-in account with a different mobile number. It was not changed or linked again.");
        }

        onboarding ??= NewOnboarding(customer, user, whatsAppOptIn);
        onboarding.UserId = user.UserId;
        if (whatsAppOptIn)
        {
            onboarding.WhatsAppOptIn = true;
            onboarding.OptInAt ??= DateTime.UtcNow;
        }

        var code = IssueActivationCode(user, onboarding);
        onboarding.DeliveryStatus = onboarding.WhatsAppOptIn
            ? CustomerOnboardingStatus.Pending
            : CustomerOnboardingStatus.SkippedNoConsent;
        if (_context.Entry(onboarding).State == EntityState.Detached)
        {
            _context.CustomerOnboardings.Add(onboarding);
        }

        await SaveHandlingCollisionAsync(cancellationToken);
        return PreparedOnboarding.ForDelivery(customer, onboarding, code, whatsAppOptIn);
    }

    private async Task<CustomerResponse> DeliverCoreAsync(
        PreparedOnboarding prepared,
        CancellationToken cancellationToken)
    {
        if (!prepared.ShouldSend || prepared.OnboardingId is not long onboardingId || prepared.ActivationCode == null)
        {
            return prepared.ToResponse();
        }

        var onboarding = await _context.CustomerOnboardings
            .IgnoreQueryFilters()
            .FirstAsync(item => item.CustomerOnboardingId == onboardingId, cancellationToken);

        if (!onboarding.WhatsAppOptIn)
        {
            return Finish(prepared, CustomerOnboardingStatus.SkippedNoConsent,
                "The customer account was created. No WhatsApp message was sent because onboarding consent was not given. The account stays inactive until the customer receives an activation code.",
                pendingActivation: true);
        }

        if (!ConfiguredStoreLinks(out var linkProblem))
        {
            return await PersistDeliveryAsync(onboarding, prepared, CustomerOnboardingStatus.NotConfigured, linkProblem, null, cancellationToken);
        }

        if (MobileNumber.Digits(_options.CountryCallingCode).Length is < 1 or > 3)
        {
            return await PersistDeliveryAsync(
                onboarding,
                prepared,
                CustomerOnboardingStatus.NotConfigured,
                "The WhatsApp country calling code is not configured, so no message was sent.",
                null,
                cancellationToken);
        }

        if (!_sender.IsReady)
        {
            return await PersistDeliveryAsync(
                onboarding,
                prepared,
                CustomerOnboardingStatus.NotConfigured,
                "The customer account was created. WhatsApp Business is not configured on the server, so no message was sent.",
                null,
                cancellationToken);
        }

        onboarding.DeliveryStatus = CustomerOnboardingStatus.Sending;
        onboarding.AttemptCount += 1;
        onboarding.LastAttemptAt = DateTime.UtcNow;
        onboarding.LastError = null;
        await _context.SaveChangesAsync(cancellationToken);

        CustomerOnboardingSendResult result;
        try
        {
            result = await _sender.SendAsync(new CustomerOnboardingDispatch
            {
                ToDigits = MobileNumber.ToInternationalDigits(prepared.LoginMobile, _options.CountryCallingCode),
                GreetingName = Greeting(prepared.FirstName),
                LoginMobile = prepared.LoginMobile,
                ActivationCode = prepared.ActivationCode,
                AppleAppStoreUrl = _options.AppleAppStoreUrl.Trim(),
                GooglePlayUrl = _options.GooglePlayUrl.Trim()
            }, cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "WhatsApp onboarding failed for customer {CustomerId}.", prepared.CustomerId);
            result = CustomerOnboardingSendResult.Failed("WhatsApp delivery failed.");
        }

        if (result.Sent)
        {
            return await PersistDeliveryAsync(
                onboarding,
                prepared,
                CustomerOnboardingStatus.Sent,
                "The customer account was created. A WhatsApp message was sent with the app links and a one-time activation code. The customer signs in with this mobile number after choosing a password in the customer app.",
                TrimProviderId(result.ProviderMessageId),
                cancellationToken);
        }

        return await PersistDeliveryAsync(
            onboarding,
            prepared,
            CustomerOnboardingStatus.Failed,
            "The customer account was created, but the WhatsApp message was not sent. " +
            SafeError(result.Error) +
            " You can resend it without creating another account.",
            null,
            cancellationToken);
    }

    private async Task<CustomerResponse> PersistDeliveryAsync(
        CustomerOnboarding onboarding,
        PreparedOnboarding prepared,
        string status,
        string message,
        string? providerMessageId,
        CancellationToken cancellationToken)
    {
        onboarding.DeliveryStatus = status;
        onboarding.LastError = status is CustomerOnboardingStatus.Sent or CustomerOnboardingStatus.SkippedNoConsent
            ? null
            : TrimError(message);
        onboarding.ProviderMessageId = providerMessageId;
        if (onboarding.AttemptCount == 0 && status is CustomerOnboardingStatus.NotConfigured or CustomerOnboardingStatus.Failed)
        {
            onboarding.AttemptCount = 1;
            onboarding.LastAttemptAt = DateTime.UtcNow;
        }

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Customer {CustomerId} was saved, but the onboarding status {Status} could not be stored.",
                prepared.CustomerId,
                status);
        }

        _logger.LogInformation(
            "Customer onboarding for {CustomerId} is {Status}.",
            prepared.CustomerId,
            status);
        return Finish(prepared, status, message, pendingActivation: !onboarding.AccountActivated && prepared.AccountCreated);
    }

    private async Task RejectDuplicateLoginAsync(
        long tenantId,
        string mobile,
        long exceptCustomerId,
        long? exceptUserId,
        CancellationToken cancellationToken)
    {
        var customerTaken = await _context.Customers.IgnoreQueryFilters().AnyAsync(
            item => item.TenantId == tenantId &&
                    item.CustomerId != exceptCustomerId &&
                    !item.IsDeleted &&
                    item.MobileNo == mobile,
            cancellationToken);
        if (customerTaken)
        {
            throw new IdentityException(
                "A customer with this mobile number already exists in this salon. The existing record was not changed.");
        }

        var userTaken = await _context.Users.IgnoreQueryFilters().AnyAsync(
            item => item.TenantId == tenantId &&
                    !item.IsDeleted &&
                    item.Username == mobile &&
                    item.UserId != exceptUserId,
            cancellationToken);
        if (userTaken)
        {
            throw new IdentityException(
                "A sign-in account with this mobile number already exists in this salon and was not linked. Resolve it manually.");
        }
    }

    private async Task<User> CreateCustomerUserAsync(
        Customer customer,
        string mobile,
        CancellationToken cancellationToken)
    {
        var user = new User
        {
            TenantId = customer.TenantId,
            BranchId = customer.BranchId,
            UserCategory = UserCategory.Customer,
            CustomerId = customer.CustomerId,
            Username = mobile,
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            Email = customer.Email,
            MobileNo = mobile,
            Role = "Customer",
            IsPlatformAdministrator = false
        };
        user.PasswordHash = _passwordHasher.HashPassword(user, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        _context.Users.Add(user);
        await SaveHandlingCollisionAsync(cancellationToken);
        await AccessControlBootstrap.EnsureTenantRolesAsync(_context, customer.TenantId, cancellationToken);
        var role = await _context.Roles.IgnoreQueryFilters().FirstOrDefaultAsync(
            item => item.TenantId == customer.TenantId &&
                    item.RoleCode == PermissionCatalog.CustomerRoleCode &&
                    !item.IsDeleted,
            cancellationToken);
        if (role is not { IsActive: true })
        {
            throw new IdentityException("The customer role is not available, so the sign-in account was not created.");
        }

        _context.UserRoles.Add(new UserRole { UserId = user.UserId, RoleId = role.RoleId });
        await _context.SaveChangesAsync(cancellationToken);
        return user;
    }

    private string IssueActivationCode(User user, CustomerOnboarding onboarding)
    {
        Span<char> chars = stackalloc char[8];
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        }

        var code = new string(chars);
        onboarding.ActivationCodeHash = _passwordHasher.HashPassword(user, code);
        onboarding.ActivationExpiresAt = DateTime.UtcNow.AddHours(_options.EffectiveActivationHours);
        onboarding.ActivationConsumedAt = null;
        onboarding.ActivationFailedAttempts = 0;
        onboarding.AccountActivated = false;
        return code;
    }

    private CustomerOnboarding NewOnboarding(Customer customer, User user, bool whatsAppOptIn)
    {
        return new CustomerOnboarding
        {
            TenantId = customer.TenantId,
            CustomerId = customer.CustomerId,
            UserId = user.UserId,
            WhatsAppOptIn = whatsAppOptIn,
            OptInAt = whatsAppOptIn ? DateTime.UtcNow : null,
            DeliveryStatus = whatsAppOptIn ? CustomerOnboardingStatus.Pending : CustomerOnboardingStatus.SkippedNoConsent
        };
    }

    private string RequiredMobile(string mobileNo)
    {
        if (!MobileNumber.TryNormalize(mobileNo, _options.CountryCallingCode, out var mobile))
        {
            throw new IdentityException("Enter a 10-digit mobile number.");
        }

        return mobile;
    }

    private bool ConfiguredStoreLinks(out string problem)
    {
        if (!IsHttps(_options.AppleAppStoreUrl) || !IsHttps(_options.GooglePlayUrl))
        {
            problem = "The customer account was created, but the Apple App Store and Google Play links are not configured, so no WhatsApp message was sent.";
            return false;
        }

        problem = string.Empty;
        return true;
    }

    private static bool IsHttps(string? value)
    {
        return Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
    }

    private static string Greeting(string firstName)
    {
        var cleaned = new string(firstName.Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (cleaned.Length == 0)
        {
            return "there";
        }

        return cleaned.Length <= 80 ? cleaned : cleaned[..80];
    }

    private static string SafeError(string? error)
    {
        var text = string.IsNullOrWhiteSpace(error) ? "WhatsApp delivery failed." : error.Trim();
        return text.Length <= 180 ? text : text[..180];
    }

    private static string? TrimError(string message) =>
        message.Length <= 300 ? message : message[..300];

    private static string? TrimProviderId(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length <= 128 ? trimmed : trimmed[..128];
    }

    private async Task SaveHandlingCollisionAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            throw new IdentityException(
                "This mobile number is already registered in this salon. The existing record was not changed.");
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        var text = exception.InnerException?.Message ?? exception.Message;
        return text.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("duplicate", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("IX_Users_Tenant_Username", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("IX_CustomerOnboardings_CustomerId", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("2601", StringComparison.Ordinal) ||
               text.Contains("2627", StringComparison.Ordinal);
    }

    private static CustomerResponse Finish(
        PreparedOnboarding prepared,
        string status,
        string message,
        bool pendingActivation)
    {
        prepared.Status = status;
        prepared.Message = message;
        prepared.PendingActivation = pendingActivation;
        return prepared.ToResponse();
    }
}

internal sealed class PreparedOnboarding
{
    public long CustomerId { get; init; }

    public string CustomerCode { get; init; } = string.Empty;

    public string FirstName { get; init; } = string.Empty;

    public string LastName { get; init; } = string.Empty;

    public string MobileNo { get; init; } = string.Empty;

    public string? Email { get; init; }

    public string? Gender { get; init; }

    public DateTime? DateOfBirth { get; init; }

    public string? Remarks { get; init; }

    public bool IsActive { get; init; }

    public DateTime CreatedDate { get; init; }

    public long TenantId { get; init; }

    public long BranchId { get; init; }

    public string? PhotoPath { get; init; }

    public bool WhatsAppOptIn { get; set; }

    public long? OnboardingId { get; set; }

    public string LoginMobile { get; set; } = string.Empty;

    public string? ActivationCode { get; set; }

    public bool ShouldSend { get; set; }

    public bool AccountCreated { get; set; }

    public bool PendingActivation { get; set; }

    public string Status { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    public CustomerResponse ToResponse()
    {
        return new CustomerResponse
        {
            CustomerId = CustomerId,
            CustomerCode = CustomerCode,
            FirstName = FirstName,
            LastName = LastName,
            FullName = $"{FirstName} {LastName}".Trim(),
            MobileNo = MobileNo,
            Email = Email,
            Gender = Gender,
            DateOfBirth = DateOfBirth,
            Remarks = Remarks,
            IsActive = IsActive,
            CreatedDate = CreatedDate,
            TenantId = TenantId,
            BranchId = BranchId,
            PhotoPath = PhotoPath,
            WhatsAppOptIn = WhatsAppOptIn,
            AccountCreated = AccountCreated,
            PendingActivation = PendingActivation,
            OnboardingStatus = Status,
            OnboardingMessage = Message
        };
    }

    public static PreparedOnboarding WithoutAccount(Customer customer, string status, string message)
    {
        var prepared = FromCustomer(customer);
        prepared.Status = status;
        prepared.Message = message;
        prepared.AccountCreated = false;
        prepared.PendingActivation = false;
        return prepared;
    }

    public static PreparedOnboarding WithoutSend(
        Customer customer,
        CustomerOnboarding onboarding,
        string status,
        string message,
        bool accountCreated,
        bool pendingActivation)
    {
        var prepared = FromCustomer(customer);
        prepared.OnboardingId = onboarding.CustomerOnboardingId;
        prepared.Status = status;
        prepared.Message = message;
        prepared.AccountCreated = accountCreated;
        prepared.PendingActivation = pendingActivation;
        return prepared;
    }

    public static PreparedOnboarding ForDelivery(
        Customer customer,
        CustomerOnboarding onboarding,
        string activationCode,
        bool shouldSend)
    {
        var prepared = FromCustomer(customer);
        prepared.OnboardingId = onboarding.CustomerOnboardingId;
        prepared.LoginMobile = customer.MobileNo;
        prepared.ActivationCode = activationCode;
        prepared.ShouldSend = shouldSend;
        prepared.AccountCreated = true;
        prepared.PendingActivation = true;
        if (!shouldSend)
        {
            prepared.Status = CustomerOnboardingStatus.SkippedNoConsent;
            prepared.Message =
                "The customer account was created. No WhatsApp message was sent because onboarding consent was not given. The account stays inactive until the customer receives an activation code.";
        }

        return prepared;
    }

    private static PreparedOnboarding FromCustomer(Customer customer)
    {
        return new PreparedOnboarding
        {
            CustomerId = customer.CustomerId,
            CustomerCode = customer.CustomerCode,
            FirstName = customer.FirstName,
            LastName = customer.LastName,
            MobileNo = customer.MobileNo,
            Email = customer.Email,
            Gender = customer.Gender,
            DateOfBirth = customer.DateOfBirth,
            Remarks = customer.Remarks,
            IsActive = customer.IsActive,
            CreatedDate = customer.CreatedDate,
            TenantId = customer.TenantId,
            BranchId = customer.BranchId,
            PhotoPath = customer.PhotoPath
        };
    }
}
