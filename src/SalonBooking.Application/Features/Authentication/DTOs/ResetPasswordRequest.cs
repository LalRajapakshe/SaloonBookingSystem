namespace SalonBooking.Application.Features.Authentication.DTOs;

public class ResetPasswordRequest
{
    public string MobileNo { get; set; } = string.Empty;

    public string ResetCode { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    public string? TenantCode { get; set; }
}
