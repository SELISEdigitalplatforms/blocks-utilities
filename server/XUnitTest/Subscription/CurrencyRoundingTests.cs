using FluentAssertions;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Services;

namespace XUnitTest.Subscription;

/// <summary>Spec 012: CHF payable amounts and discounts land on CHF 0.50, halves away from zero.</summary>
public sealed class CurrencyRoundingTests
{
    [Theory]
    [InlineData(313_839, 313_850, 11)] // INV-2026-000209: 3'138.39 -> 3'138.50
    [InlineData(364_053, 364_050, -3)]
    [InlineData(10_025, 10_050, 25)] // exactly halfway goes up
    [InlineData(10_074, 10_050, -24)]
    [InlineData(10_075, 10_100, 25)]
    [InlineData(10_000, 10_000, 0)]
    [InlineData(24, 0, -24)] // under 0.25 is nothing due
    public void A_chf_payable_amount_lands_on_half_a_franc(long exact, long charged, long adjustment) =>
        CurrencyRounding.Payable(exact, "CHF").Should().Be((charged, adjustment));

    [Theory]
    [InlineData("EUR")]
    [InlineData(null)]
    public void Other_currencies_are_charged_exactly(string? currency) =>
        CurrencyRounding.Payable(313_839, currency).Should().Be((313_839, 0));

    [Theory]
    [InlineData("CHF", 313_850)]
    [InlineData("EUR", 313_839)]
    public void Checkout_takes_the_frozen_opening_charge_rounded(string currency, long taken) =>
        SubscriptionAmountCalculator.InitialChargeAmountMinor(new SubscriptionDetail
        {
            CurrencyCode = currency,
            InitialChargeAmountMinor = 313_839
        }).Should().Be(taken);

    [Fact]
    public void A_credit_is_never_rounded() =>
        CurrencyRounding.Payable(-1_234, "CHF").Should().Be((-1_234, 0));

    [Theory]
    [InlineData(5_935, 800, "CHF", 450)] // 8% of 59.35 = 4.748 -> 4.50
    [InlineData(290_323, 800, "CHF", 23_250)] // 8% of 2'903.23 = 232.26 -> 232.50
    [InlineData(5_000, 850, "CHF", 450)] // exactly 4.25 -> 4.50
    [InlineData(5_935, 800, "EUR", 474)] // other currencies keep truncation
    public void A_percentage_discount(long amount, int basisPoints, string currency, long expected)
    {
        var charge = SubscriptionAmountCalculator.ApplyDiscount(
            amount,
            new DiscountTerms { Kind = DiscountKind.Percent, PercentBasisPoints = basisPoints },
            0,
            DateTime.UtcNow,
            currency);

        (amount - charge.AmountMinor).Should().Be(expected);
    }

    [Fact]
    public void A_chf_fixed_discount_is_rounded_and_never_exceeds_the_amount()
    {
        var discount = new DiscountTerms { Kind = DiscountKind.FixedAmount, AmountMinor = 1_030 };

        SubscriptionAmountCalculator.ApplyDiscount(5_000, discount, 0, DateTime.UtcNow, "CHF")
            .AmountMinor.Should().Be(3_950, "10.30 off rounds to 10.50");
        SubscriptionAmountCalculator.ApplyDiscount(1_000, discount, 0, DateTime.UtcNow, "CHF")
            .AmountMinor.Should().Be(0, "a discount takes a charge to nothing, never below");
    }

    [Fact]
    public void A_chf_automatic_discount_is_rounded_and_capped_at_the_gross()
    {
        var builtIn = BuiltInDiscountCalculator.Resolve(
            5_935,
            new QuantityDiscountOutcome(null, 0, 5_935, 0, 5_935),
            automaticBasisPoints: 800,
            combination: AutomaticDiscountCombination.BestDiscount,
            currencyCode: "CHF");

        builtIn.DiscountAmountMinor.Should().Be(450);
        builtIn.SubtotalMinor.Should().Be(5_485);

        // 100% of 0.30 rounds to a 0.50 discount, capped at the 0.30 there is.
        BuiltInDiscountCalculator.Resolve(
                30,
                new QuantityDiscountOutcome(null, 0, 30, 0, 30),
                automaticBasisPoints: 10_000,
                combination: AutomaticDiscountCombination.BestDiscount,
                currencyCode: "CHF")
            .SubtotalMinor.Should().Be(0);
    }
}
