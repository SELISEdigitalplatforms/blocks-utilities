using FluentValidation;
using Subscription.DomainService.Requests;
using Subscription.DomainService.Utilities;

namespace Subscription.DomainService.Validators;

public sealed class UpdateBillingProfileRequestValidator :
    AbstractValidator<UpdateBillingProfileRequest>
{
    public UpdateBillingProfileRequestValidator()
    {
        RuleFor(request => request.LegalName).NotEmpty().MaximumLength(200);
        RuleFor(request => request.DisplayName).MaximumLength(200);
        RuleFor(request => request.BillingContactName).NotEmpty().MaximumLength(200);
        RuleFor(request => request.BillingContactEmail).NotEmpty().EmailAddress().MaximumLength(320);
        RuleFor(request => request.TaxRegistrationId).MaximumLength(64);
        RuleFor(request => request.BillingContactLanguage)
            .Must(MailLanguage.IsWellFormed)
            .WithMessage("The billing contact language must be a language tag such as en-US.")
            .When(request => !string.IsNullOrWhiteSpace(request.BillingContactLanguage));

        // Bounded, not validated for shape. Every jurisdiction spells an address differently and a
        // pattern invented here would refuse a legitimate one; the country code is the single field
        // with an actual standard behind it.
        When(request => request.Address is not null, () =>
        {
            RuleFor(request => request.Address!.Line1).MaximumLength(200);
            RuleFor(request => request.Address!.Line2).MaximumLength(200);
            RuleFor(request => request.Address!.City).MaximumLength(120);
            RuleFor(request => request.Address!.Region).MaximumLength(120);
            RuleFor(request => request.Address!.PostalCode).MaximumLength(32);
            RuleFor(request => request.Address!.CountryCode)
                .Length(2)
                .Matches("^[A-Za-z]{2}$")
                .Must(IsoCountryCodes.IsAssigned)
                .WithMessage("'Country Code' must be an ISO 3166-1 country code.")
                .When(request => !string.IsNullOrWhiteSpace(request.Address!.CountryCode));
        });
    }
}
