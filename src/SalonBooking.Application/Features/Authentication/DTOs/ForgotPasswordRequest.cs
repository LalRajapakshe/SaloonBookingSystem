namespace SalonBooking.Application.Features.Authentication.DTOs;

public class ForgotPasswordRequest
{
    public string MobileNo { get; set; } = string.Empty;

    public string? TenantCode { get; set; }
}

public class ForgotPasswordResponse
{
    public string Message { get; set; } = string.Empty;
}
