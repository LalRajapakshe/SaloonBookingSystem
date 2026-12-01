using FluentValidation;
using Microsoft.Extensions.Options;
using SalonBooking.Application.Common;
using SalonBooking.Application.Common.Settings;
using SalonBooking.Application.Features.Customer.DTOs;

namespace SalonBooking.Application.Features.Customer.Validators;

public class CreateCustomerRequestValidator
    : AbstractValidator<CreateCustomerRequest>
{
    public CreateCustomerRequestValidator(IOptions<CustomerOnboardingOptions> options)
    {
        var countryCode = options.Value.CountryCallingCode;

        RuleFor(x => x.FirstName)
            .NotEmpty()
            .MaximumLength(100);

        RuleFor(x => x.LastName)
            .NotEmpty()
            .MaximumLength(100);

        RuleFor(x => x.MobileNo)
            .Must(value => string.IsNullOrWhiteSpace(value) || MobileNumber.TryNormalize(value, countryCode, out _))
            .WithMessage("Mobile number must contain exactly 10 digits.");

        RuleFor(x => x.Email)
            .EmailAddress()
            .When(x => !string.IsNullOrWhiteSpace(x.Email));

        RuleFor(x => x.DateOfBirth)
            .LessThan(DateTime.Today);

        RuleFor(x => x.Gender)
            .Must(x => x == "Male" ||
                       x == "Female" ||
                       x == "Other")
            .When(x => !string.IsNullOrWhiteSpace(x.Gender));
    }
}
