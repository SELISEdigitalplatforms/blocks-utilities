using FluentAssertions;
using Subscription.DomainService.Repositories;

namespace XUnitTest.Subscription;

public sealed class CustomerNumberFormatTests
{
    [Theory]
    [InlineData("AmLora", "Law Firms", 1, "AML-LF-00001")]
    [InlineData("AmLora", "Fiduciaries", 2, "AML-FD-00002")]
    [InlineData("AmLora", "Notaries", 3, "AML-NT-00003")]
    [InlineData("AmLora", "Consultants", 4, "AML-CO-00004")]
    [InlineData("AmLora", "Financial Intermediaries", 5, "AML-FI-00005")]
    [InlineData("AmLora", "Real Estate", 6, "AML-RE-00006")]
    [InlineData("AmLora", "Others", 7, "AML-OT-00007")]
    public void Each_industry_has_its_agreed_code(
        string merchant, string family, long sequence, string expected) =>
        FinancialDocumentNumberAllocator.CustomerNumber(merchant, family, sequence).Should().Be(expected);

    [Theory]
    [InlineData("lawyers", "LF")]
    [InlineData("law-firm", "LF")]
    [InlineData("Fiduciary", "FD")]
    [InlineData("notary", "NT")]
    [InlineData("intermediary", "FI")]
    [InlineData("real_estate", "RE")]
    [InlineData("Immobilien", "RE")]
    [InlineData("lf", "LF")]
    [InlineData("RE", "RE")]
    [InlineData("pro", "OT")]
    [InlineData("", "OT")]
    [InlineData(null, "OT")]
    public void A_family_is_read_by_name_or_by_its_code(string? family, string expected) =>
        FinancialDocumentNumberAllocator.IndustryCode(family).Should().Be(expected);

    [Theory]
    [InlineData("Blocks AG", "pro", 123_456, "BLO-OT-123456")]
    [InlineData(null, null, 3, "CUS-OT-00003")]
    [InlineData("12 34", "x-", 3, "CUS-OT-00003")]
    public void Merchant_in_three_letters_then_a_five_digit_sequence(
        string? merchant, string? family, long sequence, string expected) =>
        FinancialDocumentNumberAllocator.CustomerNumber(merchant, family, sequence).Should().Be(expected);
}
