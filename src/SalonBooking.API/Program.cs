using Microsoft.EntityFrameworkCore;
using SalonBooking.Persistence.Context;

using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using System.Text;

using SalonBooking.Application.Common.Settings;
using SalonBooking.Application.Interfaces;
using SalonBooking.Infrastructure.Authentication;
using SalonBooking.API.Controllers;
using SalonBooking.Infrastructure.Messaging;
using SalonBooking.Infrastructure.Services;

using FluentValidation;
using FluentValidation.AspNetCore;
using SalonBooking.Application.Features.Customer.Validators;

using Microsoft.OpenApi.Models;
using Microsoft.AspNetCore.Identity;
using SalonBooking.API.Authorization;
using SalonBooking.API.Infrastructure;
using SalonBooking.Application.Security;
using SalonBooking.Domain.Entities;


var builder = WebApplication.CreateBuilder(args);


var connectionString =
    builder.Configuration.GetConnectionString("DefaultConnection");

if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "Database connection string is missing. Set ConnectionStrings:DefaultConnection with user secrets or environment variables.");
}

var jwtSettings =
    builder.Configuration.GetSection("JwtSettings");

var secretKey =
    jwtSettings["SecretKey"];

if (string.IsNullOrWhiteSpace(secretKey))
{
    throw new InvalidOperationException(
        "JWT Secret Key is missing. Set JwtSettings:SecretKey with user secrets or environment variables.");
}

var key =
    Encoding.UTF8.GetBytes(secretKey);

builder.Services.Configure<JwtSettings>(builder.Configuration.GetSection("JwtSettings"));
builder.Services.Configure<CustomerOnboardingOptions>(
    builder.Configuration.GetSection(CustomerOnboardingOptions.SectionName));

builder.Services.AddScoped<IJwtTokenService,    JwtTokenService>();    

builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddScoped<IAuthenticationService, AuthenticationService>();    
builder.Services.AddHttpClient<ICustomerOnboardingSender, WhatsAppCloudOnboardingSender>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false
});
builder.Services.AddScoped<CustomerOnboardingCoordinator>();
builder.Services.AddScoped<ICustomerService, CustomerService>();
builder.Services.AddScoped<IDocumentNumberService, DocumentNumberService>();
builder.Services.Configure<SalonBooking.Infrastructure.Storage.CustomerPhotoOptions>(
    builder.Configuration.GetSection(SalonBooking.Infrastructure.Storage.CustomerPhotoOptions.SectionName));
builder.Services.AddScoped<ICustomerPhotoService, SalonBooking.Infrastructure.Storage.CustomerPhotoService>();
builder.Services.Configure<SalonBooking.Infrastructure.Storage.CataloguePhotoOptions>(
    builder.Configuration.GetSection(SalonBooking.Infrastructure.Storage.CataloguePhotoOptions.SectionName));
builder.Services.AddScoped<SalonBooking.Infrastructure.Storage.CatalogueFileStore>();
builder.Services.AddScoped<SalonBooking.Infrastructure.Services.CatalogueImageAdminService>();
builder.Services.AddScoped<ICustomerCatalogueService, CustomerCatalogueService>();
builder.Services.AddScoped<IQualificationAdminService, QualificationAdminService>();
builder.Services.AddScoped<ItenantService, TenantService>();
builder.Services.AddScoped<IBranchService, BranchService>();


builder.Services.AddScoped<IEmployeeService, SalonBooking.Infrastructure.Services.EmployeeService>();

builder.Services.AddScoped<IServiceCategoryService, ServiceCategoryService>();
builder.Services.AddScoped<IServiceService, ServiceService>();
builder.Services.AddScoped<IAppointmentWorkflowService, AppointmentWorkflowService>();
builder.Services.AddScoped<IBillingService, BillingService>();
builder.Services.AddScoped<IRentalService, RentalService>();
builder.Services.AddScoped<IFeedbackService, FeedbackService>();
builder.Services.AddScoped<IOperationsService, OperationsService>();
builder.Services.AddScoped<IEmployeeCapabilityService, EmployeeCapabilityService>();
builder.Services.AddScoped<IStaffScheduleService, StaffScheduleService>();
builder.Services.AddScoped<IStaffLeaveService, StaffLeaveService>();
builder.Services.AddScoped<IAvailabilityQueryService, AvailabilityQueryService>();
builder.Services.AddScoped<IUserAccountService, UserAccountService>();
builder.Services.AddScoped<IRoleAdminService, RoleAdminService>();

builder.Services.AddHttpContextAccessor();

builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();

builder.Services.AddAuthentication(
        JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters =
            new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,

                ValidIssuer =
                    jwtSettings["Issuer"],

                ValidAudience =
                    jwtSettings["Audience"],

                IssuerSigningKey =
                    new SymmetricSecurityKey(key),

                NameClaimType = System.Security.Claims.ClaimTypes.NameIdentifier,
                RoleClaimType = System.Security.Claims.ClaimTypes.Role
            };

        options.MapInboundClaims = true;
    });    

    builder.Services.AddAuthorization(options =>
    {
        foreach (var permission in PermissionCatalog.All)
        {
            options.AddPolicy(
                RequiresPermissionAttribute.Prefix + permission.Code,
                policy => policy.Requirements.Add(new PermissionRequirement(permission.Code)));
        }

        options.AddPolicy(
            RequiresAnyPermissionAttribute.NotificationsPolicy,
            policy => policy.Requirements.Add(
                new AnyPermissionRequirement(PermissionCatalog.NotificationReadCodes.ToArray())));
        options.AddPolicy(
            RequiresAnyPermissionAttribute.LineProgressPolicy,
            policy => policy.Requirements.Add(
                new AnyPermissionRequirement(
                [
                    PermissionCatalog.AppointmentsLinesProgress
                ])));
        options.AddPolicy(
            RequiresAnyPermissionAttribute.DashboardPolicy,
            policy => policy.Requirements.Add(
                new AnyPermissionRequirement(
                [
                    PermissionCatalog.AppointmentsRead,
                    PermissionCatalog.AppointmentsOwnRead
                ])));
        options.AddPolicy(
            RequiresAnyPermissionAttribute.LineHistoryPolicy,
            policy => policy.Requirements.Add(
                new AnyPermissionRequirement(
                [
                    PermissionCatalog.AppointmentsOwnRead,
                    PermissionCatalog.AppointmentsOwnProgress,
                    PermissionCatalog.AppointmentsLinesProgress,
                    PermissionCatalog.AppointmentsRead
                ])));
    });
    builder.Services.AddScoped<IAuthorizationHandler, PermissionAuthorizationHandler>();
    builder.Services.AddScoped<ActiveAccountMiddleware>();

builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsJsonAsync(
            new { title = "Too many attempts. Wait a minute and try again." },
            token);
    };
    options.AddPolicy("auth-codes", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddDbContext<SalonBookingDbContext>(
        options =>
            options.UseSqlServer(connectionString));
}
//builder.Services.AddDbContext<SalonBookingDbContext>(options =>
//{
//    options.UseSqlServer(
//        builder.Configuration.GetConnectionString("DefaultConnection"))
//        .EnableSensitiveDataLogging()
//        .LogTo(Console.WriteLine, LogLevel.Information);
//});


builder.Services.AddOpenApi();

builder.Services.AddControllers();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddCors(options =>
    {
        options.AddPolicy("FlutterWeb", policy =>
        {
            policy.WithOrigins(
                    "http://localhost:8090",
                    "http://localhost:8091",
                    "http://127.0.0.1:8090",
                    "http://127.0.0.1:8091")
                .WithMethods("GET", "POST", "PUT", "DELETE", "OPTIONS")
                .WithHeaders("Authorization", "Content-Type", "Accept");
        });
    });
}

builder.Services.AddEndpointsApiExplorer();

builder.Services.AddFluentValidationAutoValidation();
builder.Services.AddValidatorsFromAssemblyContaining<CreateCustomerRequestValidator>();

builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition(
        "Bearer",
        new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description =
                "Enter: Bearer {your JWT token}"
        });

    options.AddSecurityRequirement(
        new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecurityScheme
                {
                    Reference =
                        new OpenApiReference
                        {
                            Type =
                                ReferenceType.SecurityScheme,
                            Id = "Bearer"
                        }
                },
                Array.Empty<string>()
            }
        });
});

var app = builder.Build();

app.UseExceptionHandler();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
        app.UseSwagger();
    app.UseSwaggerUI();
   // app.MapOpenApi();
}

if (app.Environment.IsDevelopment() || app.Environment.IsProduction())
{
    await AccessControlBootstrap.EnsureAsync(app.Services);
}

app.UseHttpsRedirection();
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.UseCors("FlutterWeb");
}

app.UseAuthentication();
app.UseMiddleware<ActiveAccountMiddleware>();
app.UseAuthorization();

app.MapControllers();

app.Run();

public partial class Program
{
}



