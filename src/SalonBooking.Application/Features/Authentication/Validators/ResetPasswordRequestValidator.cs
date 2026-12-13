using FluentValidation;
using SalonBooking.Application.Features.Authentication.DTOs;

namespace SalonBooking.Application.Features.Authentication.Validators;

public class ResetPasswordRequestValidator : AbstractValidator<ResetPasswordRequest>
{
    public ResetPasswordRequestValidator()
    {
        RuleFor(x => x.MobileNo)
            .NotEmpty()
            .MaximumLength(30);

        RuleFor(x => x.ResetCode)
            .NotEmpty()
            .MaximumLength(12);

        RuleFor(x => x.Password)
            .NotEmpty()
            .MinimumLength(8)
            .MaximumLength(200);

        RuleFor(x => x.TenantCode)
            .MaximumLength(50);
    }
}
