using FluentAssertions;
using Subscription.DomainService.Requests;
using Subscription.DomainService.Utilities;
using Subscription.DomainService.Validators;

namespace XUnitTest.Subscription;

public sealed class IsoCountryCodeValidationTests
{
    [Theory]
    [InlineData("BD", true)]
    [InlineData("bd", true)]
    [InlineData("CH", true)]
    [InlineData("XX", false)]
    [InlineData("ZZ", false)]
    [InlineData("B", false)]
    [InlineData(null, false)]
    public void Only_assigned_codes_are_countries(string? code, bool assigned) =>
        IsoCountryCodes.IsAssigned(code).Should().Be(assigned);

    [Fact]
    public void A_billing_profile_naming_no_country_is_refused()
    {
        var result = new UpdateBillingProfileRequestValidator().Validate(new UpdateBillingProfileRequest
        {
            LegalName = "Northwind Trading AG",
            BillingContactName = "Ada Byron",
            BillingContactEmail = "ada@northwind.example",
            Address = new BillingAddressRequest { Line1 = "1 Road", CountryCode = "XX" }
        });

        result.Errors.Should().ContainSingle(error => error.PropertyName.EndsWith("CountryCode"));
    }
}
