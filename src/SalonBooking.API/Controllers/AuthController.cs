using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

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
    [HttpPost("activate")]
    public async Task<IActionResult> Activate(ActivateCustomerRequest request, CancellationToken cancellationToken)
    {
        await _authenticationService.ActivateCustomerAsync(request, cancellationToken);
        return Ok(new { activated = true });
    }

    [Authorize]
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        return Ok(await _authenticationService.GetCurrentAsync(cancellationToken));
    }
}
