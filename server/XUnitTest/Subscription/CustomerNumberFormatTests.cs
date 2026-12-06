using FluentAssertions;
using Subscription.DomainService.Repositories;

namespace XUnitTest.Subscription;

public sealed class CustomerNumberFormatTests
{
    [Theory]
    [InlineData("AmLora", "lawyers", 42, "AML-LA-00042")]
    [InlineData("SELISE Group AG", "Fiduciary", 1, "SEL-FI-00001")]
    [InlineData("Blocks AG", "pro", 123_456, "BLO-PR-123456")]
    [InlineData(null, null, 3, "CUS-GE-00003")]
    [InlineData("12 34", "x-", 3, "CUS-GE-00003")]
    public void Merchant_in_three_letters_industry_in_two_then_a_five_digit_sequence(
        string? merchant, string? family, long sequence, string expected) =>
        FinancialDocumentNumberAllocator.CustomerNumber(merchant, family, sequence).Should().Be(expected);
}
