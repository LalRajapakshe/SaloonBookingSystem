using FluentValidation;
using SalonBooking.Application.Features.Authentication.DTOs;

namespace SalonBooking.Application.Features.Authentication.Validators;

public class ForgotPasswordRequestValidator : AbstractValidator<ForgotPasswordRequest>
{
    public ForgotPasswordRequestValidator()
    {
        RuleFor(x => x.MobileNo)
            .NotEmpty()
            .MaximumLength(30);

        RuleFor(x => x.TenantCode)
            .MaximumLength(50);
    }
}
