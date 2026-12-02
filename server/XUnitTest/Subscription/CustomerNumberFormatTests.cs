using FluentAssertions;
using Subscription.DomainService.Repositories;

namespace XUnitTest.Subscription;

public sealed class CustomerNumberFormatTests
{
    [Theory]
    [InlineData("AmLora", "tier", 42, "AML-TIE-0042")]
    [InlineData("SELISE Group AG", "Enterprise", 1, "SEL-ENT-0001")]
    [InlineData("Blocks AG", "pro", 12_345, "BLO-PRO-12345")]
    [InlineData(null, null, 3, "CUS-GEN-0003")]
    [InlineData("12 34", "---", 3, "CUS-GEN-0003")]
    public void Three_letters_of_merchant_and_family_then_the_sequence(
        string? merchant, string? family, long sequence, string expected) =>
        FinancialDocumentNumberAllocator.CustomerNumber(merchant, family, sequence).Should().Be(expected);
}
