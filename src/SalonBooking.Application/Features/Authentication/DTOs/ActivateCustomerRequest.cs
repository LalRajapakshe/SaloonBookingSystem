namespace SalonBooking.Application.Features.Authentication.DTOs;

public class ActivateCustomerRequest
{
    public string MobileNo { get; set; } = string.Empty;

    public string ActivationCode { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    public string? TenantCode { get; set; }
}
