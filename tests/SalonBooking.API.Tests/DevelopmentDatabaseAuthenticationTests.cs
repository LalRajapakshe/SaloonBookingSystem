using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SalonBooking.Application.Common.Settings;
using SalonBooking.Application.Features.Authentication.DTOs;
using SalonBooking.Application.Features.Customer.DTOs;
using SalonBooking.Application.Interfaces;
using SalonBooking.Domain.Entities;
using SalonBooking.Infrastructure.Authentication;
using SalonBooking.Infrastructure.Services;
using SalonBooking.Persistence.Context;

namespace SalonBooking.API.Tests;

public sealed class DevelopmentDatabaseAuthenticationTests
{
    [DevelopmentDatabaseFact]
    public async Task A_dedicated_customer_can_register_activate_and_reset_without_sending_whatsapp()
    {
        var connection = Environment.GetEnvironmentVariable("SILK_DEV_CONNECTION");
        Assert.False(string.IsNullOrWhiteSpace(connection));
        if (!connection.Contains("TrustServerCertificate", StringComparison.OrdinalIgnoreCase))
        {
            connection += ";TrustServerCertificate=True";
        }
        var sender = new RecordingResetSender();
        var current = new DeskUser();
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUserService>(current);
        services.AddDbContext<SalonBookingDbContext>(options => options.UseSqlServer(connection));
        services.AddScoped<IDocumentNumberService, DocumentNumberService>();
        services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
        services.AddSingleton<IOptions<CustomerOnboardingOptions>>(Options.Create(new CustomerOnboardingOptions
        {
            ActivationHours = 72,
            MaxActivationAttempts = 5,
            CountryCallingCode = "94",
            AppleAppStoreUrl = "https://apps.example.test/silk",
            GooglePlayUrl = "https://play.example.test/silk"
        }));
        services.AddSingleton<IOptions<JwtSettings>>(Options.Create(new JwtSettings
        {
            SecretKey = "test-signing-key-0123456789-test-signing-key",
            Issuer = "SalonBooking",
            Audience = "SalonBookingClient",
            ExpiryMinutes = 60
        }));
        services.AddSingleton<ICustomerOnboardingSender>(sender);
        services.AddSingleton<ILogger<CustomerOnboardingCoordinator>>(NullLogger<CustomerOnboardingCoordinator>.Instance);
        services.AddSingleton<ILogger<AuthenticationService>>(NullLogger<AuthenticationService>.Instance);
        services.AddScoped<CustomerOnboardingCoordinator>();
        services.AddScoped<ICustomerService, CustomerService>();
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.AddScoped<IAuthenticationService, AuthenticationService>();

        await using var provider = services.BuildServiceProvider();
        long tenantId;
        long branchId;
        List<RowStamp> beforeCustomers;
        List<long> beforeUsers;
        List<SeriesStamp> beforeSeries;
        await using (var discovery = provider.CreateAsyncScope())
        {
            var discoveryDb = discovery.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
            var server = await discoveryDb.Database.SqlQueryRaw<string>("SELECT @@SERVERNAME AS Value").SingleAsync();
            var name = await discoveryDb.Database.SqlQueryRaw<string>("SELECT DB_NAME() AS Value").SingleAsync();
            Assert.Equal("NAGSERVER", server);
            Assert.Equal("saloonDB", name);
            beforeCustomers = await discoveryDb.Customers.IgnoreQueryFilters()
                .Select(item => new RowStamp(item.CustomerId, item.ModifiedDate, item.MobileNo))
                .ToListAsync();
            beforeUsers = await discoveryDb.Users.IgnoreQueryFilters().Select(item => item.UserId).ToListAsync();
            beforeSeries = await discoveryDb.DocSeries.IgnoreQueryFilters()
                .Select(item => new SeriesStamp(item.DocId, item.LastNo))
                .ToListAsync();
            var branch = await discoveryDb.Branches.IgnoreQueryFilters()
                .Where(item => item.IsActive && !item.IsDeleted)
                .OrderBy(item => item.BranchId)
                .FirstAsync();
            tenantId = branch.TenantId;
            branchId = branch.BranchId;
        }

        current.TenantId = tenantId;
        current.BranchId = branchId;
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();

        var mobile = "0799800101";
        Assert.DoesNotContain(beforeCustomers, item => item.MobileNo == mobile && item.CustomerId > 0);
        var taken = await database.Customers.IgnoreQueryFilters().AnyAsync(item =>
            item.TenantId == tenantId && !item.IsDeleted && item.MobileNo == mobile);
        Assert.False(taken);

        long customerId = 0;
        long userId = 0;
        try
        {
            var customers = scope.ServiceProvider.GetRequiredService<ICustomerService>();
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            var created = await customers.CreateAsync(new CreateCustomerRequest
            {
                BranchId = branchId,
                FirstName = "Silk",
                LastName = "AuthTest",
                MobileNo = mobile,
                WhatsAppOptIn = true
            });
            customerId = created.CustomerId;
            Assert.True(created.AccountCreated);
            Assert.True(created.PendingActivation);
            Assert.DoesNotContain(sender.ActivationCodes.Single(), created.OnboardingMessage);
            userId = await database.Users.IgnoreQueryFilters().Where(item => item.CustomerId == customerId).Select(item => item.UserId).SingleAsync();

            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                auth.LoginAsync(new LoginRequest { Username = mobile, Password = "NotThePassword1" }));
            var pendingReset = await auth.RequestPasswordResetAsync(new ForgotPasswordRequest { MobileNo = mobile });
            Assert.Empty(sender.ResetCodes);
            Assert.Contains("If an activated account", pendingReset.Message);

            await auth.ActivateCustomerAsync(new ActivateCustomerRequest
            {
                MobileNo = mobile,
                ActivationCode = sender.ActivationCodes.Single(),
                Password = "ChosenPass1"
            });
            var signedIn = await auth.LoginAsync(new LoginRequest { Username = mobile, Password = "ChosenPass1" });
            Assert.Equal(customerId, signedIn.Profile.CustomerId);
            Assert.Equal(tenantId, signedIn.Profile.TenantId);

            await auth.RequestPasswordResetAsync(new ForgotPasswordRequest { MobileNo = mobile });
            await auth.ResetPasswordAsync(new ResetPasswordRequest
            {
                MobileNo = mobile,
                ResetCode = sender.ResetCodes.Single(),
                Password = "Replacement1"
            });
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                auth.LoginAsync(new LoginRequest { Username = mobile, Password = "ChosenPass1" }));
            var replaced = await auth.LoginAsync(new LoginRequest { Username = mobile, Password = "Replacement1" });
            Assert.Equal(customerId, replaced.Profile.CustomerId);
            Assert.Empty(sender.NetworkCalls);
        }
        finally
        {
            if (userId > 0)
            {
                await database.UserRoles.Where(item => item.UserId == userId).ExecuteDeleteAsync();
                await database.CustomerOnboardings.IgnoreQueryFilters().Where(item => item.CustomerId == customerId).ExecuteDeleteAsync();
                await database.Users.IgnoreQueryFilters().Where(item => item.UserId == userId).ExecuteDeleteAsync();
            }

            if (customerId > 0)
            {
                await database.Customers.IgnoreQueryFilters().Where(item => item.CustomerId == customerId).ExecuteDeleteAsync();
            }

            var previousSeries = beforeSeries.Select(item => item.DocId).ToArray();
            await database.DocSeries.IgnoreQueryFilters()
                .Where(item => item.TenantId == tenantId && !previousSeries.Contains(item.DocId))
                .ExecuteDeleteAsync();
            foreach (var series in beforeSeries)
            {
                await database.DocSeries.IgnoreQueryFilters()
                    .Where(item => item.DocId == series.DocId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.LastNo, series.LastNo));
            }
        }

        var afterCustomers = await database.Customers.IgnoreQueryFilters()
            .Select(item => new RowStamp(item.CustomerId, item.ModifiedDate, item.MobileNo))
            .ToListAsync();
        Assert.Equal(beforeCustomers.Count, afterCustomers.Count);
        Assert.Equal(
            beforeCustomers.OrderBy(item => item.CustomerId).Select(item => $"{item.CustomerId}:{item.ModifiedDate:O}:{item.MobileNo}"),
            afterCustomers.OrderBy(item => item.CustomerId).Select(item => $"{item.CustomerId}:{item.ModifiedDate:O}:{item.MobileNo}"));
        var afterUsers = await database.Users.IgnoreQueryFilters().Select(item => item.UserId).ToListAsync();
        Assert.Equal(beforeUsers.OrderBy(item => item), afterUsers.OrderBy(item => item));
        Assert.Equal(0, await database.CustomerOnboardings.IgnoreQueryFilters().CountAsync(item => item.CustomerId == customerId));
    }

    private sealed record RowStamp(long CustomerId, DateTime? ModifiedDate, string? MobileNo);

    private sealed record SeriesStamp(long DocId, long LastNo);

    private sealed class RecordingResetSender : ICustomerOnboardingSender
    {
        public bool IsReady { get; } = true;

        public bool IsPasswordResetReady { get; } = true;

        public List<string> ActivationCodes { get; } = [];

        public List<string> ResetCodes { get; } = [];

        public List<string> NetworkCalls { get; } = [];

        public Task<CustomerOnboardingSendResult> SendAsync(
            CustomerOnboardingDispatch dispatch,
            CancellationToken cancellationToken = default)
        {
            ActivationCodes.Add(dispatch.ActivationCode);
            return Task.FromResult(CustomerOnboardingSendResult.Succeeded("test-only"));
        }

        public Task<CustomerOnboardingSendResult> SendPasswordResetAsync(
            PasswordResetDispatch dispatch,
            CancellationToken cancellationToken = default)
        {
            ResetCodes.Add(dispatch.ResetCode);
            return Task.FromResult(CustomerOnboardingSendResult.Succeeded("test-only"));
        }
    }

    private sealed class DeskUser : ICurrentUserService
    {
        public bool IsAuthenticated => true;
        public long? UserId => 1;
        public long? TenantId { get; set; }
        public long? BranchId { get; set; }
        public string? Username => "desk";
        public string? Role => "Staff";
        public Domain.Enums.UserCategory? UserCategory => Domain.Enums.UserCategory.General;
        public long? EmployeeId => null;
        public long? CustomerId => null;
        public bool IsPlatformAdministrator => false;
    }
}

public sealed class DevelopmentDatabaseFactAttribute : FactAttribute
{
    public DevelopmentDatabaseFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SILK_DEV_CONNECTION")))
        {
            Skip = "Set SILK_DEV_CONNECTION to run the development-database authentication check.";
        }
    }
}
