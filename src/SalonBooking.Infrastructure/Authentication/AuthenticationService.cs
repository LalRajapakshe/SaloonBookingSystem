using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SalonBooking.Application.Common;
using SalonBooking.Application.Common.Settings;
using SalonBooking.Application.Features.Authentication.DTOs;
using SalonBooking.Application.Interfaces;
using SalonBooking.Domain.Entities;
using SalonBooking.Domain.Enums;
using SalonBooking.Persistence.Context;

namespace SalonBooking.Infrastructure.Authentication;

public class AuthenticationService : IAuthenticationService
{
    public const string PasswordResetAcceptedMessage =
        "If an activated account matches this mobile number, a password reset code has been sent by WhatsApp.";

    public const string PasswordResetUnavailableMessage =
        "Password reset by WhatsApp is not available until the server has an approved authentication template and WhatsApp Business configuration.";

    private readonly SalonBookingDbContext _context;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly ICurrentUserService _currentUser;
    private readonly ICustomerOnboardingSender _sender;
    private readonly ILogger<AuthenticationService> _logger;
    private readonly JwtSettings _jwtSettings;
    private readonly CustomerOnboardingOptions _onboardingOptions;

    public AuthenticationService(
        SalonBookingDbContext context,
        IJwtTokenService jwtTokenService,
        IPasswordHasher<User> passwordHasher,
        ICurrentUserService currentUser,
        ICustomerOnboardingSender sender,
        ILogger<AuthenticationService> logger,
        IOptions<JwtSettings> jwtOptions,
        IOptions<CustomerOnboardingOptions> onboardingOptions)
    {
        _context = context;
        _jwtTokenService = jwtTokenService;
        _passwordHasher = passwordHasher;
        _currentUser = currentUser;
        _sender = sender;
        _logger = logger;
        _jwtSettings = jwtOptions.Value;
        _onboardingOptions = onboardingOptions.Value;
    }

    public async Task<LoginResponse> LoginAsync(LoginRequest request)
    {
        var username = request.Username.Trim();
        var query = _context.Users
            .IgnoreQueryFilters()
            .Where(user =>
                user.Username == username &&
                user.IsActive &&
                !user.IsDeleted);

        if (!string.IsNullOrWhiteSpace(request.TenantCode))
        {
            var tenantCode = request.TenantCode.Trim();
            query = query.Where(user =>
                _context.Tenants.IgnoreQueryFilters().Any(tenant =>
                    tenant.TenantId == user.TenantId &&
                    tenant.TenantCode == tenantCode &&
                    !tenant.IsDeleted));
        }

        var users = await query.Take(2).ToListAsync();
        if (users.Count == 0)
        {
            throw new UnauthorizedAccessException("Invalid username or password.");
        }

        if (users.Count > 1)
        {
            throw new IdentityException(
                "More than one account uses this username. Enter the tenant code.");
        }

        var user = users[0];
        var verification = _passwordHasher.VerifyHashedPassword(
            user,
            user.PasswordHash,
            request.Password);

        if (verification == PasswordVerificationResult.Failed)
        {
            throw new UnauthorizedAccessException("Invalid username or password.");
        }

        if (user.UserCategory == UserCategory.Customer)
        {
            var activated = await _context.CustomerOnboardings
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(item => item.UserId == user.UserId && !item.IsDeleted)
                .Select(item => (bool?)item.AccountActivated)
                .FirstOrDefaultAsync();
            if (activated == false)
            {
                throw new UnauthorizedAccessException("Activate this account before signing in.");
            }
        }

        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = _passwordHasher.HashPassword(user, request.Password);
        }

        user.LastLoginDate = DateTime.UtcNow;
        var profile = await AccessReader.ReadProfileAsync(_context, user, CancellationToken.None);
        await _context.SaveChangesAsync();

        return new LoginResponse
        {
            AccessToken = _jwtTokenService.GenerateToken(user, profile.Roles),
            Username = user.Username,
            FullName = profile.FullName,
            ExpiresAt = DateTime.UtcNow.AddMinutes(_jwtSettings.ExpiryMinutes),
            Profile = profile
        };
    }

    public async Task<CurrentUserResponse> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        if (_currentUser.UserId is not > 0)
        {
            throw new UnauthorizedAccessException("Sign in is required.");
        }

        var user = await _context.Users
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(
                item => item.UserId == _currentUser.UserId && !item.IsDeleted,
                cancellationToken);

        if (user == null || !user.IsActive)
        {
            throw new UnauthorizedAccessException("This account is inactive.");
        }

        return await AccessReader.ReadProfileAsync(_context, user, cancellationToken);
    }

    public async Task ActivateCustomerAsync(
        ActivateCustomerRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Length < 8)
        {
            throw new IdentityException("Password must be at least 8 characters.");
        }

        if (request.Password.Length > 200)
        {
            throw new IdentityException("Password must be 200 characters or fewer.");
        }

        if (!MobileNumber.TryNormalize(request.MobileNo, _onboardingOptions.CountryCallingCode, out var mobile))
        {
            throw new IdentityException("Mobile number must contain exactly 10 digits.");
        }

        var code = request.ActivationCode?.Trim() ?? string.Empty;
        if (!IsOneTimeCode(code))
        {
            throw new IdentityException("The activation code is not valid or has expired.");
        }

        var query = _context.Users.IgnoreQueryFilters().Where(user =>
            user.Username == mobile &&
            user.UserCategory == UserCategory.Customer &&
            user.IsActive &&
            !user.IsDeleted);
        if (!string.IsNullOrWhiteSpace(request.TenantCode))
        {
            var tenantCode = request.TenantCode.Trim();
            query = query.Where(user =>
                _context.Tenants.IgnoreQueryFilters().Any(tenant =>
                    tenant.TenantId == user.TenantId &&
                    tenant.TenantCode == tenantCode &&
                    !tenant.IsDeleted));
        }

        var users = await query.Take(2).ToListAsync(cancellationToken);
        if (users.Count != 1)
        {
            throw new IdentityException(
                users.Count > 1
                    ? "More than one account uses this mobile number. Enter the salon code."
                    : "The activation code is not valid or has expired.");
        }

        var account = users[0];
        var onboarding = await _context.CustomerOnboardings.IgnoreQueryFilters().FirstOrDefaultAsync(
            item => item.UserId == account.UserId && item.TenantId == account.TenantId && !item.IsDeleted,
            cancellationToken);
        if (onboarding == null)
        {
            throw new IdentityException("The activation code is not valid or has expired.");
        }

        if (onboarding.AccountActivated)
        {
            throw new IdentityException("This account is already activated. Sign in with your password.");
        }

        var expired = onboarding.ActivationExpiresAt is not DateTime expiresAt || expiresAt <= DateTime.UtcNow;
        var consumed = onboarding.ActivationConsumedAt != null;
        var locked = onboarding.ActivationFailedAttempts >= _onboardingOptions.EffectiveMaxAttempts;
        if (string.IsNullOrEmpty(onboarding.ActivationCodeHash) || expired || consumed || locked)
        {
            throw new IdentityException("The activation code is not valid or has expired.");
        }

        var verification = _passwordHasher.VerifyHashedPassword(account, onboarding.ActivationCodeHash, code);
        if (verification == PasswordVerificationResult.Failed)
        {
            onboarding.ActivationFailedAttempts += 1;
            if (onboarding.ActivationFailedAttempts >= _onboardingOptions.EffectiveMaxAttempts)
            {
                onboarding.ActivationCodeHash = null;
                onboarding.ActivationConsumedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync(cancellationToken);
            throw new IdentityException("The activation code is not valid or has expired.");
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        account.PasswordHash = _passwordHasher.HashPassword(account, request.Password);
        onboarding.AccountActivated = true;
        onboarding.ActivationConsumedAt = DateTime.UtcNow;
        onboarding.ActivationCodeHash = null;
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<ForgotPasswordResponse> RequestPasswordResetAsync(
        ForgotPasswordRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!PasswordResetDeliveryReady())
        {
            throw new IdentityException(PasswordResetUnavailableMessage);
        }

        if (!MobileNumber.TryNormalize(request.MobileNo, _onboardingOptions.CountryCallingCode, out var mobile))
        {
            throw new IdentityException("Mobile number must contain exactly 10 digits.");
        }

        var accepted = new ForgotPasswordResponse { Message = PasswordResetAcceptedMessage };
        var account = await FindSingleCustomerAsync(mobile, request.TenantCode, cancellationToken);
        if (account == null)
        {
            return accepted;
        }

        var onboarding = await _context.CustomerOnboardings.IgnoreQueryFilters().FirstOrDefaultAsync(
            item => item.UserId == account.UserId && item.TenantId == account.TenantId && !item.IsDeleted,
            cancellationToken);
        if (onboarding is not { AccountActivated: true })
        {
            return accepted;
        }

        var now = DateTime.UtcNow;
        if (onboarding.ResetRequestedAt is DateTime requested)
        {
            var withinHour = requested > now.AddHours(-1);
            if (withinHour && onboarding.ResetRequestCount >= _onboardingOptions.EffectiveMaxResetRequestsPerHour)
            {
                return accepted;
            }

            if (requested > now.AddSeconds(-_onboardingOptions.EffectiveResetCooldownSeconds))
            {
                return accepted;
            }

            if (!withinHour)
            {
                onboarding.ResetRequestCount = 0;
            }
        }

        var code = CreateOneTimeCode();
        var previousHash = account.PasswordHash;
        onboarding.ResetCodeHash = _passwordHasher.HashPassword(account, code);
        onboarding.ResetExpiresAt = now.AddMinutes(_onboardingOptions.EffectiveResetCodeMinutes);
        onboarding.ResetConsumedAt = null;
        onboarding.ResetFailedAttempts = 0;
        onboarding.ResetRequestedAt = now;
        onboarding.ResetRequestCount += 1;
        await _context.SaveChangesAsync(cancellationToken);

        CustomerOnboardingSendResult result;
        try
        {
            result = await _sender.SendPasswordResetAsync(new PasswordResetDispatch
            {
                ToDigits = MobileNumber.ToInternationalDigits(mobile, _onboardingOptions.CountryCallingCode),
                ResetCode = code,
                ExpiresInMinutes = _onboardingOptions.EffectiveResetCodeMinutes
            }, cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "WhatsApp password reset failed for user {UserId}.", account.UserId);
            result = CustomerOnboardingSendResult.Failed("WhatsApp delivery failed.");
        }

        if (!result.Sent)
        {
            onboarding.ResetCodeHash = null;
            onboarding.ResetExpiresAt = null;
            onboarding.ResetConsumedAt = null;
            onboarding.ResetFailedAttempts = 0;
            if (!string.Equals(account.PasswordHash, previousHash, StringComparison.Ordinal))
            {
                account.PasswordHash = previousHash;
            }

            await _context.SaveChangesAsync(cancellationToken);
            _logger.LogWarning("WhatsApp password reset was not delivered for user {UserId}.", account.UserId);
        }

        return accepted;
    }

    public async Task ResetPasswordAsync(
        ResetPasswordRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Password) || request.Password.Length is < 8 or > 200)
        {
            throw new IdentityException("Password must be at least 8 characters.");
        }

        if (!MobileNumber.TryNormalize(request.MobileNo, _onboardingOptions.CountryCallingCode, out var mobile) ||
            !IsOneTimeCode(request.ResetCode))
        {
            throw new IdentityException("The reset code is not valid or has expired.");
        }

        var account = await FindSingleCustomerAsync(mobile, request.TenantCode, cancellationToken);
        var onboarding = account == null
            ? null
            : await _context.CustomerOnboardings.IgnoreQueryFilters().FirstOrDefaultAsync(
                item => item.UserId == account.UserId && item.TenantId == account.TenantId && !item.IsDeleted,
                cancellationToken);
        if (account == null || onboarding is not { AccountActivated: true })
        {
            throw new IdentityException("The reset code is not valid or has expired.");
        }

        var code = request.ResetCode.Trim();
        var expired = onboarding.ResetExpiresAt is not DateTime expiresAt || expiresAt <= DateTime.UtcNow;
        var consumed = onboarding.ResetConsumedAt != null;
        var locked = onboarding.ResetFailedAttempts >= _onboardingOptions.EffectiveMaxResetAttempts;
        if (string.IsNullOrEmpty(onboarding.ResetCodeHash) || expired || consumed || locked)
        {
            throw new IdentityException("The reset code is not valid or has expired.");
        }

        var verification = _passwordHasher.VerifyHashedPassword(account, onboarding.ResetCodeHash, code);
        if (verification == PasswordVerificationResult.Failed)
        {
            onboarding.ResetFailedAttempts += 1;
            if (onboarding.ResetFailedAttempts >= _onboardingOptions.EffectiveMaxResetAttempts)
            {
                onboarding.ResetCodeHash = null;
                onboarding.ResetConsumedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync(cancellationToken);
            throw new IdentityException("The reset code is not valid or has expired.");
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        account.PasswordHash = _passwordHasher.HashPassword(account, request.Password);
        onboarding.ResetCodeHash = null;
        onboarding.ResetConsumedAt = DateTime.UtcNow;
        onboarding.ResetExpiresAt = null;
        onboarding.ResetFailedAttempts = 0;
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private bool PasswordResetDeliveryReady()
    {
        return _sender.IsPasswordResetReady &&
               MobileNumber.Digits(_onboardingOptions.CountryCallingCode).Length is >= 1 and <= 3;
    }

    private async Task<User?> FindSingleCustomerAsync(
        string mobile,
        string? tenantCode,
        CancellationToken cancellationToken)
    {
        var query = _context.Users.IgnoreQueryFilters().Where(user =>
            user.Username == mobile &&
            user.UserCategory == UserCategory.Customer &&
            user.IsActive &&
            !user.IsDeleted);
        if (!string.IsNullOrWhiteSpace(tenantCode))
        {
            var code = tenantCode.Trim();
            query = query.Where(user =>
                _context.Tenants.IgnoreQueryFilters().Any(tenant =>
                    tenant.TenantId == user.TenantId &&
                    tenant.TenantCode == code &&
                    !tenant.IsDeleted));
        }

        var users = await query.Take(2).ToListAsync(cancellationToken);
        return users.Count == 1 ? users[0] : null;
    }

    private static bool IsOneTimeCode(string? value)
    {
        var code = value?.Trim() ?? string.Empty;
        return code.Length == 8 && code.All(char.IsDigit);
    }

    private static string CreateOneTimeCode()
    {
        Span<char> chars = stackalloc char[8];
        for (var index = 0; index < chars.Length; index++)
        {
            chars[index] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        }

        return new string(chars);
    }
}
