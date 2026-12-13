using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

using SalonBooking.Application.Features.Authentication.DTOs;
using SalonBooking.Application.Interfaces;


namespace SalonBooking.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly IAuthenticationService
        _authenticationService;

    public AuthController(
        IAuthenticationService authenticationService)
    {
        _authenticationService =
            authenticationService;
    }

    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginRequest request)
    {
        var response = await _authenticationService.LoginAsync(request);
        return Ok(response);
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth-codes")]
    [HttpPost("activate")]
    public async Task<IActionResult> Activate(ActivateCustomerRequest request, CancellationToken cancellationToken)
    {
        await _authenticationService.ActivateCustomerAsync(request, cancellationToken);
        return Ok(new { activated = true });
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth-codes")]
    [HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        return Ok(await _authenticationService.RequestPasswordResetAsync(request, cancellationToken));
    }

    [AllowAnonymous]
    [EnableRateLimiting("auth-codes")]
    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken cancellationToken)
    {
        await _authenticationService.ResetPasswordAsync(request, cancellationToken);
        return Ok(new { reset = true });
    }

    [Authorize]
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        return Ok(await _authenticationService.GetCurrentAsync(cancellationToken));
    }
}
