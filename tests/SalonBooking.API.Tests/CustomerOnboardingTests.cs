using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SalonBooking.Application.Common;
using SalonBooking.Application.Common.Settings;
using SalonBooking.Application.Features.Authentication.DTOs;
using SalonBooking.Application.Features.Customer;
using SalonBooking.Application.Features.Customer.DTOs;
using SalonBooking.Application.Interfaces;
using SalonBooking.Domain.Entities;
using SalonBooking.Domain.Enums;
using SalonBooking.Infrastructure.Authentication;
using SalonBooking.Infrastructure.Services;
using SalonBooking.Persistence.Context;

namespace SalonBooking.API.Tests;

public sealed class CustomerOnboardingLogicTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DeskUser _user = new();
    private readonly RecordingSender _sender = new();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddSingleton<ICurrentUserService>(_user);
        services.AddDbContext<SalonBookingDbContext>(options => options.UseSqlite(_connection));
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
        services.AddSingleton<ICustomerOnboardingSender>(_sender);
        services.AddSingleton<ILogger<CustomerOnboardingCoordinator>>(NullLogger<CustomerOnboardingCoordinator>.Instance);
        services.AddScoped<CustomerOnboardingCoordinator>();
        services.AddScoped<ICustomerService, CustomerService>();
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.AddScoped<IAuthenticationService, AuthenticationService>();
        _provider = services.BuildServiceProvider();
        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        await database.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public void Mobile_numbers_keep_the_local_ten_digit_form()
    {
        Assert.True(MobileNumber.TryNormalize("077 300 0001", "94", out var spaced));
        Assert.Equal("0773000001", spaced);
        Assert.True(MobileNumber.TryNormalize("+94 77 300 0002", "94", out var international));
        Assert.Equal("0773000002", international);
        Assert.True(MobileNumber.TryNormalize("0094773000003", "94", out var zeros));
        Assert.Equal("0773000003", zeros);
        Assert.False(MobileNumber.TryNormalize("+94 77 300 0002", "", out _));
        Assert.Equal("94773000001", MobileNumber.ToInternationalDigits("0773000001", "94"));
    }

    [Fact]
    public async Task Valid_mobile_and_consent_create_a_linked_customer_user_and_send_once()
    {
        var branchId = await SeedSalonAsync("TEN-ONB", "BRN-ONB");
        var created = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Maya",
            LastName = "Fernando",
            MobileNo = "077 300 1001",
            Email = "maya@example.test",
            WhatsAppOptIn = true
        });

        Assert.True(created.AccountCreated);
        Assert.True(created.PendingActivation);
        Assert.Equal(CustomerOnboardingStatus.Sent, created.OnboardingStatus);
        Assert.Equal("0773001001", created.MobileNo);
        var code = Assert.Single(_sender.Sent).ActivationCode;
        Assert.Equal(8, code.Length);
        Assert.DoesNotContain(code, created.OnboardingMessage);
        Assert.Equal("94773001001", _sender.Sent[0].ToDigits);
        Assert.Equal("https://apps.example.test/silk", _sender.Sent[0].AppleAppStoreUrl);
        Assert.Equal("https://play.example.test/silk", _sender.Sent[0].GooglePlayUrl);
        Assert.Equal("Maya", _sender.Sent[0].GreetingName);

        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        var user = await database.Users.IgnoreQueryFilters().SingleAsync(item => item.CustomerId == created.CustomerId);
        var onboarding = await database.CustomerOnboardings.IgnoreQueryFilters().SingleAsync(item => item.CustomerId == created.CustomerId);
        Assert.Equal(UserCategory.Customer, user.UserCategory);
        Assert.Equal(created.TenantId, user.TenantId);
        Assert.Equal(created.BranchId, user.BranchId);
        Assert.Equal("0773001001", user.Username);
        Assert.Null(user.EmployeeId);
        Assert.NotEqual(code, user.PasswordHash);
        Assert.DoesNotContain(code, user.PasswordHash);
        Assert.NotEqual(code, onboarding.ActivationCodeHash);
        Assert.False(onboarding.AccountActivated);
        Assert.True(onboarding.WhatsAppOptIn);
        Assert.Equal("wamid.1", onboarding.ProviderMessageId);
        Assert.Contains("CUSTOMER", await RoleCodesAsync(database, user.UserId));

        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            auth.LoginAsync(new LoginRequest { Username = "0773001001", Password = "Password1!" }));

        await auth.ActivateCustomerAsync(new ActivateCustomerRequest
        {
            MobileNo = "+94 77 300 1001",
            ActivationCode = code,
            Password = "ChosenPass1"
        });
        var login = await auth.LoginAsync(new LoginRequest { Username = "0773001001", Password = "ChosenPass1" });
        Assert.Equal("Customer", login.Profile.UserCategory);
        Assert.Equal(created.CustomerId, login.Profile.CustomerId);
        Assert.Equal(created.TenantId, login.Profile.TenantId);

        var reused = await Assert.ThrowsAsync<IdentityException>(() => auth.ActivateCustomerAsync(new ActivateCustomerRequest
        {
            MobileNo = "0773001001",
            ActivationCode = code,
            Password = "AnotherPass1"
        }));
        Assert.Contains("already activated", reused.Message);

        await using (var verify = _provider.CreateAsyncScope())
        {
            var checkedDatabase = verify.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
            var stored = await checkedDatabase.CustomerOnboardings.IgnoreQueryFilters().SingleAsync(item => item.CustomerId == created.CustomerId);
            Assert.Null(stored.ActivationCodeHash);
            Assert.True(stored.AccountActivated);
        }

        var resend = await Customers().ResendOnboardingAsync(created.CustomerId, true);
        Assert.Equal(CustomerOnboardingStatus.AlreadyActivated, resend.OnboardingStatus);
        Assert.Single(_sender.Sent);
        await using (var after = _provider.CreateAsyncScope())
        {
            var checkedDatabase = after.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
            Assert.Equal(1, await checkedDatabase.Users.IgnoreQueryFilters().CountAsync(item => item.CustomerId == created.CustomerId));
        }
    }

    [Fact]
    public async Task Missing_mobile_creates_a_customer_without_a_user_or_message()
    {
        var branchId = await SeedSalonAsync("TEN-NOM", "BRN-NOM");
        var first = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "No",
            LastName = "Phone",
            MobileNo = "   "
        });
        var second = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Also",
            LastName = "None",
            MobileNo = ""
        });

        Assert.False(first.AccountCreated);
        Assert.Equal(CustomerOnboardingStatus.SkippedNoMobile, first.OnboardingStatus);
        Assert.False(second.AccountCreated);
        Assert.Empty(_sender.Sent);
        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        Assert.Equal(0, await database.Users.IgnoreQueryFilters().CountAsync(item =>
            item.CustomerId == first.CustomerId || item.CustomerId == second.CustomerId));
    }

    [Fact]
    public async Task Consent_is_required_before_a_message_is_sent()
    {
        var branchId = await SeedSalonAsync("TEN-CON", "BRN-CON");
        var created = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Nia",
            LastName = "Perera",
            MobileNo = "0773002001",
            WhatsAppOptIn = false
        });

        Assert.True(created.AccountCreated);
        Assert.Equal(CustomerOnboardingStatus.SkippedNoConsent, created.OnboardingStatus);
        Assert.Empty(_sender.Sent);

        var resent = await Customers().ResendOnboardingAsync(created.CustomerId, true);
        Assert.Equal(CustomerOnboardingStatus.Sent, resent.OnboardingStatus);
        Assert.Single(_sender.Sent);
        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        Assert.Equal(1, await database.Users.IgnoreQueryFilters().CountAsync(item => item.CustomerId == created.CustomerId));
    }

    [Fact]
    public async Task Duplicate_phone_and_existing_user_do_not_link_or_leave_a_partial_customer()
    {
        var branchId = await SeedSalonAsync("TEN-DUP", "BRN-DUP");
        await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "First",
            LastName = "Customer",
            MobileNo = "0773003001",
            WhatsAppOptIn = true
        });
        var before = await CountCustomersAsync();

        var duplicate = await Assert.ThrowsAsync<IdentityException>(() => Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Second",
            LastName = "Customer",
            MobileNo = "+94 77 300 3001",
            WhatsAppOptIn = true
        }));
        Assert.Contains("already exists", duplicate.Message);
        Assert.Equal(before, await CountCustomersAsync());

        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<User>>();
        var blocker = new User
        {
            TenantId = _user.TenantId!.Value,
            BranchId = branchId,
            UserCategory = UserCategory.General,
            Username = "0773003002",
            FirstName = "Staff",
            LastName = "Person",
            Role = string.Empty
        };
        blocker.PasswordHash = hasher.HashPassword(blocker, "Password1!");
        database.Users.Add(blocker);
        await database.SaveChangesAsync();

        var conflict = await Assert.ThrowsAsync<IdentityException>(() => Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Blocked",
            LastName = "Customer",
            MobileNo = "0773003002",
            WhatsAppOptIn = true
        }));
        Assert.Contains("was not linked", conflict.Message);
        var unchanged = await database.Users.IgnoreQueryFilters().SingleAsync(item => item.Username == "0773003002");
        Assert.Null(unchanged.CustomerId);
        Assert.Equal(UserCategory.General, unchanged.UserCategory);
        Assert.DoesNotContain(
            await database.Customers.IgnoreQueryFilters().Select(item => item.FirstName).ToListAsync(),
            name => name == "Blocked");
    }

    [Fact]
    public async Task The_same_mobile_in_another_salon_is_a_separate_account()
    {
        var firstBranch = await SeedSalonAsync("TEN-A1", "BRN-A1");
        await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = firstBranch,
            FirstName = "Amal",
            LastName = "One",
            MobileNo = "0773004001",
            WhatsAppOptIn = true
        });

        var secondBranch = await SeedSalonAsync("TEN-B1", "BRN-B1");
        var other = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = secondBranch,
            FirstName = "Amal",
            LastName = "Two",
            MobileNo = "0773004001",
            WhatsAppOptIn = true
        });

        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        var users = await database.Users.IgnoreQueryFilters().Where(item => item.Username == "0773004001").ToListAsync();
        Assert.Equal(2, users.Count);
        Assert.Equal(2, users.Select(item => item.TenantId).Distinct().Count());
        Assert.Equal(other.CustomerId, users.Single(item => item.TenantId == other.TenantId).CustomerId);
    }

    [Fact]
    public async Task WhatsApp_failure_keeps_the_customer_and_user()
    {
        var branchId = await SeedSalonAsync("TEN-FAIL", "BRN-FAIL");
        _sender.Fail = true;
        var created = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Failed",
            LastName = "Delivery",
            MobileNo = "0773005001",
            WhatsAppOptIn = true
        });

        Assert.True(created.AccountCreated);
        Assert.Equal(CustomerOnboardingStatus.Failed, created.OnboardingStatus);
        Assert.Contains("was not sent", created.OnboardingMessage);
        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        Assert.Equal(1, await database.Users.IgnoreQueryFilters().CountAsync(item => item.CustomerId == created.CustomerId));

        _sender.Fail = false;
        var resent = await Customers().ResendOnboardingAsync(created.CustomerId, true);
        Assert.Equal(CustomerOnboardingStatus.Sent, resent.OnboardingStatus);
        Assert.Equal(1, await database.Users.IgnoreQueryFilters().CountAsync(item => item.CustomerId == created.CustomerId));
    }

    [Fact]
    public async Task A_thrown_sender_does_not_remove_the_account()
    {
        var branchId = await SeedSalonAsync("TEN-THROW", "BRN-THROW");
        _sender.Throw = true;
        var created = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Thrown",
            LastName = "Delivery",
            MobileNo = "0773005002",
            WhatsAppOptIn = true
        });

        Assert.Equal(CustomerOnboardingStatus.Failed, created.OnboardingStatus);
        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        Assert.NotNull(await database.Customers.IgnoreQueryFilters().SingleAsync(item => item.CustomerId == created.CustomerId));
        Assert.NotNull(await database.Users.IgnoreQueryFilters().SingleAsync(item => item.CustomerId == created.CustomerId));
    }

    [Fact]
    public async Task Expired_and_reused_activation_codes_are_rejected()
    {
        var branchId = await SeedSalonAsync("TEN-EXP", "BRN-EXP");
        var created = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Expired",
            LastName = "Code",
            MobileNo = "0773006001",
            WhatsAppOptIn = true
        });
        var code = _sender.Sent[^1].ActivationCode;
        await using (var scope = _provider.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
            var onboarding = await database.CustomerOnboardings.IgnoreQueryFilters().SingleAsync(item => item.CustomerId == created.CustomerId);
            onboarding.ActivationExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            await database.SaveChangesAsync();
        }

        await using var check = _provider.CreateAsyncScope();
        var auth = check.ServiceProvider.GetRequiredService<IAuthenticationService>();
        var expired = await Assert.ThrowsAsync<IdentityException>(() => auth.ActivateCustomerAsync(new ActivateCustomerRequest
        {
            MobileNo = "0773006001",
            ActivationCode = code,
            Password = "ChosenPass1"
        }));
        Assert.Contains("not valid", expired.Message);

        var fresh = await Customers().ResendOnboardingAsync(created.CustomerId, true);
        Assert.Equal(CustomerOnboardingStatus.Sent, fresh.OnboardingStatus);
        var replacement = _sender.Sent[^1].ActivationCode;
        Assert.NotEqual(code, replacement);
        await using var activated = _provider.CreateAsyncScope();
        var freshAuth = activated.ServiceProvider.GetRequiredService<IAuthenticationService>();
        await freshAuth.ActivateCustomerAsync(new ActivateCustomerRequest
        {
            MobileNo = "0773006001",
            ActivationCode = replacement,
            Password = "ChosenPass1"
        });
        var again = await Assert.ThrowsAsync<IdentityException>(() => freshAuth.ActivateCustomerAsync(new ActivateCustomerRequest
        {
            MobileNo = "0773006001",
            ActivationCode = replacement,
            Password = "ChosenPass1"
        }));
        Assert.Contains("already activated", again.Message);
    }

    [Fact]
    public async Task Too_many_wrong_codes_lock_the_activation()
    {
        var branchId = await SeedSalonAsync("TEN-LOCK", "BRN-LOCK");
        await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Locked",
            LastName = "Code",
            MobileNo = "0773007001",
            WhatsAppOptIn = true
        });
        var code = _sender.Sent[^1].ActivationCode;
        await using var scope = _provider.CreateAsyncScope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await Assert.ThrowsAsync<IdentityException>(() => auth.ActivateCustomerAsync(new ActivateCustomerRequest
            {
                MobileNo = "0773007001",
                ActivationCode = "00000000",
                Password = "ChosenPass1"
            }));
        }

        await Assert.ThrowsAsync<IdentityException>(() => auth.ActivateCustomerAsync(new ActivateCustomerRequest
        {
            MobileNo = "0773007001",
            ActivationCode = code,
            Password = "ChosenPass1"
        }));
    }

    [Fact]
    public async Task A_valid_unsent_message_is_not_sent_again()
    {
        var branchId = await SeedSalonAsync("TEN-ONCE", "BRN-ONCE");
        var created = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Once",
            LastName = "Only",
            MobileNo = "0773008001",
            WhatsAppOptIn = true
        });
        var resent = await Customers().ResendOnboardingAsync(created.CustomerId, true);
        Assert.Equal(CustomerOnboardingStatus.AlreadySent, resent.OnboardingStatus);
        Assert.Single(_sender.Sent, item => item.LoginMobile == "0773008001");
    }

    [Fact]
    public async Task The_customer_photo_stays_on_the_customer_the_user_links_to()
    {
        var branchId = await SeedSalonAsync("TEN-PHO", "BRN-PHO");
        var created = await Customers().CreateAsync(new CreateCustomerRequest
        {
            BranchId = branchId,
            FirstName = "Photo",
            LastName = "Owner",
            MobileNo = "0773009001",
            WhatsAppOptIn = true
        });

        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        var customer = await database.Customers.IgnoreQueryFilters().SingleAsync(item => item.CustomerId == created.CustomerId);
        customer.PhotoPath = "11111111-1111-1111-1111-111111111111.jpg";
        await database.SaveChangesAsync();
        var user = await database.Users.IgnoreQueryFilters().SingleAsync(item => item.CustomerId == created.CustomerId);
        Assert.Equal(customer.CustomerId, user.CustomerId);
        Assert.Equal("11111111-1111-1111-1111-111111111111.jpg", customer.PhotoPath);
        Assert.Equal(1, await database.Customers.IgnoreQueryFilters().CountAsync(item => item.PhotoPath == customer.PhotoPath));
    }

    private ICustomerService Customers()
    {
        return _provider.CreateScope().ServiceProvider.GetRequiredService<ICustomerService>();
    }

    private async Task<long> CountCustomersAsync()
    {
        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        return await database.Customers.IgnoreQueryFilters().CountAsync(item => item.TenantId == _user.TenantId);
    }

    private static async Task<List<string>> RoleCodesAsync(SalonBookingDbContext database, long userId)
    {
        return await (
            from link in database.UserRoles.AsNoTracking()
            join role in database.Roles.IgnoreQueryFilters().AsNoTracking() on link.RoleId equals role.RoleId
            where link.UserId == userId
            select role.RoleCode).ToListAsync();
    }

    private async Task<long> SeedSalonAsync(string tenantCode, string branchCode)
    {
        await using var scope = _provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<SalonBookingDbContext>();
        var tenant = new Tenant
        {
            TenantCode = tenantCode,
            TenantName = tenantCode,
            BusinessName = tenantCode,
            SubscriptionPlan = SubscriptionPlan.Trial,
            SubscriptionStartDate = DateTime.UtcNow,
            SubscriptionEndDate = DateTime.UtcNow.AddYears(1),
            MaxBranches = 5
        };
        database.Tenants.Add(tenant);
        await database.SaveChangesAsync();
        var branch = new Branch
        {
            TenantId = tenant.TenantId,
            BranchCode = branchCode,
            BranchName = branchCode,
            IsHeadOffice = true
        };
        database.Branches.Add(branch);
        await database.SaveChangesAsync();
        _user.TenantId = tenant.TenantId;
        _user.BranchId = branch.BranchId;
        _sender.Sent.Clear();
        _sender.Fail = false;
        _sender.Throw = false;
        _sender.IsReady = true;
        return branch.BranchId;
    }

    private sealed class RecordingSender : ICustomerOnboardingSender
    {
        public bool IsReady { get; set; } = true;

        public bool Fail { get; set; }

        public bool Throw { get; set; }

        public List<CustomerOnboardingDispatch> Sent { get; } = [];

        public Task<CustomerOnboardingSendResult> SendAsync(
            CustomerOnboardingDispatch dispatch,
            CancellationToken cancellationToken = default)
        {
            if (Throw)
            {
                throw new HttpRequestException("down");
            }

            Sent.Add(dispatch);
            return Task.FromResult(Fail
                ? CustomerOnboardingSendResult.Failed("The WhatsApp service did not accept the message.")
                : CustomerOnboardingSendResult.Succeeded("wamid.1"));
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
        public UserCategory? UserCategory => Domain.Enums.UserCategory.General;
        public long? EmployeeId => null;
        public long? CustomerId => null;
        public bool IsPlatformAdministrator => false;
    }
}

[Collection(ApiCollection.Name)]
public sealed class CustomerOnboardingApiTests
{
    private readonly ApiFactory _factory;

    public CustomerOnboardingApiTests(ApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Create_response_reports_the_account_without_an_activation_secret()
    {
        using var client = await _factory.CreateAuthenticatedClientAsync(ApiFactory.BranchUserAName);
        var created = await client.PostAsJsonAsync("/api/Customers", new
        {
            firstName = "Api",
            lastName = "Onboard",
            mobileNo = "0783000001",
            whatsAppOptIn = true
        });

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var json = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("activationCode", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("passwordHash", json, StringComparison.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("accountCreated").GetBoolean());
        Assert.True(document.RootElement.GetProperty("pendingActivation").GetBoolean());
        Assert.Equal("NotConfigured", document.RootElement.GetProperty("onboardingStatus").GetString());
        var customerId = document.RootElement.GetProperty("customerId").GetInt64();

        using var anonymous = _factory.CreateClient();
        var login = await anonymous.PostAsJsonAsync("/api/Auth/login", new
        {
            username = "0783000001",
            password = "Password1!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);

        var user = await _factory.ReadAsync(db => db.Users.IgnoreQueryFilters().SingleAsync(item => item.CustomerId == customerId));
        Assert.Equal(UserCategory.Customer, user.UserCategory);
        Assert.Equal("0783000001", user.Username);
        Assert.Equal(_factory.TenantAId, user.TenantId);

        var duplicate = await client.PostAsJsonAsync("/api/Customers", new
        {
            firstName = "Api",
            lastName = "Again",
            mobileNo = "0783000001",
            whatsAppOptIn = true
        });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(1, await _factory.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(item => item.Username == "0783000001" && item.TenantId == _factory.TenantAId)));
    }

    [Fact]
    public async Task A_customer_without_a_mobile_has_no_user_account()
    {
        using var client = await _factory.CreateAuthenticatedClientAsync(ApiFactory.BranchUserAName);
        var created = await client.PostAsJsonAsync("/api/Customers", new
        {
            firstName = "Walk",
            lastName = "In",
            mobileNo = ""
        });

        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var document = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.False(document.RootElement.GetProperty("accountCreated").GetBoolean());
        Assert.Equal("SkippedNoMobile", document.RootElement.GetProperty("onboardingStatus").GetString());
        var customerId = document.RootElement.GetProperty("customerId").GetInt64();
        Assert.Equal(0, await _factory.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(item => item.CustomerId == customerId)));
    }

    [Fact]
    public async Task Resend_does_not_create_a_second_user()
    {
        using var client = await _factory.CreateAuthenticatedClientAsync(ApiFactory.BranchUserAName);
        var created = await client.PostAsJsonAsync("/api/Customers", new
        {
            firstName = "Resend",
            lastName = "Customer",
            mobileNo = "0783000002",
            whatsAppOptIn = false
        });
        created.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var customerId = document.RootElement.GetProperty("customerId").GetInt64();
        Assert.Equal("SkippedNoConsent", document.RootElement.GetProperty("onboardingStatus").GetString());

        var resent = await client.PostAsJsonAsync($"/api/Customers/{customerId}/onboarding", new { whatsAppOptIn = true });
        Assert.Equal(HttpStatusCode.OK, resent.StatusCode);
        Assert.Equal(1, await _factory.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(item => item.CustomerId == customerId)));
    }
}
