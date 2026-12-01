using FluentValidation;
using SalonBooking.Application.Features.Authentication.DTOs;

namespace SalonBooking.Application.Features.Authentication.Validators;

public class ActivateCustomerRequestValidator : AbstractValidator<ActivateCustomerRequest>
{
    public ActivateCustomerRequestValidator()
    {
        RuleFor(x => x.MobileNo)
            .NotEmpty()
            .MaximumLength(30);

        RuleFor(x => x.ActivationCode)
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
