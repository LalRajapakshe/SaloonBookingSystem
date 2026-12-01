using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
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
    private readonly SalonBookingDbContext _context;
    private readonly IJwtTokenService _jwtTokenService;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly ICurrentUserService _currentUser;
    private readonly JwtSettings _jwtSettings;
    private readonly CustomerOnboardingOptions _onboardingOptions;

    public AuthenticationService(
        SalonBookingDbContext context,
        IJwtTokenService jwtTokenService,
        IPasswordHasher<User> passwordHasher,
        ICurrentUserService currentUser,
        IOptions<JwtSettings> jwtOptions,
        IOptions<CustomerOnboardingOptions> onboardingOptions)
    {
        _context = context;
        _jwtTokenService = jwtTokenService;
        _passwordHasher = passwordHasher;
        _currentUser = currentUser;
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
        if (code.Length is < 6 or > 12)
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
        var verification = string.IsNullOrEmpty(onboarding.ActivationCodeHash) || expired || consumed || locked
            ? PasswordVerificationResult.Failed
            : _passwordHasher.VerifyHashedPassword(account, onboarding.ActivationCodeHash, code);

        if (verification == PasswordVerificationResult.Failed)
        {
            onboarding.ActivationFailedAttempts += 1;
            if (onboarding.ActivationFailedAttempts >= _onboardingOptions.EffectiveMaxAttempts)
            {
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
}
