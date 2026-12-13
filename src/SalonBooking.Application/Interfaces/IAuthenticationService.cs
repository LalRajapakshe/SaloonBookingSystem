using SalonBooking.Application.Features.Authentication.DTOs;

namespace SalonBooking.Application.Interfaces;

public interface IAuthenticationService
{
    Task<LoginResponse> LoginAsync(
        LoginRequest request);

    Task<CurrentUserResponse> GetCurrentAsync(
        CancellationToken cancellationToken = default);

    Task ActivateCustomerAsync(
        ActivateCustomerRequest request,
        CancellationToken cancellationToken = default);

    Task<ForgotPasswordResponse> RequestPasswordResetAsync(
        ForgotPasswordRequest request,
        CancellationToken cancellationToken = default);

    Task ResetPasswordAsync(
        ResetPasswordRequest request,
        CancellationToken cancellationToken = default);
}