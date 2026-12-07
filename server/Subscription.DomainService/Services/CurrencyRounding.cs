namespace Subscription.DomainService.Services;

/// <summary>
/// Spec 012: CHF payable amounts and CHF discounts are rounded to CHF 0.50, halves away from zero.
/// Every other currency keeps exact amounts and truncated discounts.
/// </summary>
public static class CurrencyRounding
{
    /// <summary>50 Rappen: the step both rounded CHF amounts land on.</summary>
    private const long ChfStepMinor = 50;

    /// <summary>Whether amounts in this currency are rounded at all.</summary>
    public static bool Rounds(string? currencyCode) =>
        string.Equals(currencyCode, "CHF", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A discount worth exactly <paramref name="numerator"/> / <paramref name="denominator"/> minor
    /// units. CHF: the nearest 0.50, exact halves up. Otherwise truncated, as before spec 012.
    /// </summary>
    public static long Discount(Int128 numerator, long denominator, string? currencyCode)
    {
        if (numerator <= 0)
        {
            return 0;
        }

        return Rounds(currencyCode)
            ? NearestStep(numerator, denominator)
            : checked((long)(numerator / denominator));
    }

    /// <summary>A discount already in whole minor units (a fixed amount, a volume band).</summary>
    public static long Discount(long amountMinor, string? currencyCode) =>
        Discount(amountMinor, 1, currencyCode);

    /// <summary>
    /// The amount actually charged and the adjustment that got it there (rounded minus exact).
    /// Only a positive CHF amount is rounded; a credit or another currency is returned as it is.
    /// </summary>
    public static (long AmountMinor, long AdjustmentMinor) Payable(long amountMinor, string? currencyCode)
    {
        if (amountMinor <= 0 || !Rounds(currencyCode))
        {
            return (amountMinor, 0);
        }

        var rounded = NearestStep(amountMinor, 1);

        return (rounded, rounded - amountMinor);
    }

    /// <summary>
    /// The rounding a payment shows against its exact amount: <c>paid - exact</c> when rounding the
    /// exact amount gives what was paid, otherwise 0. A payment from before spec 012, or one that
    /// differs for any other reason, is never explained away as rounding.
    /// </summary>
    public static long AdjustmentBetween(long paidMinor, long exactMinor, string? currencyCode)
    {
        var (rounded, adjustment) = Payable(exactMinor, currencyCode);

        return rounded == paidMinor ? adjustment : 0;
    }

    // round(n / d / step) * step for n > 0, halves up; integer only, so 425 Rappen is never 449.99.
    private static long NearestStep(Int128 numerator, long denominator)
    {
        var stepDenominator = (Int128)denominator * ChfStepMinor;

        return checked((long)((numerator * 2 + stepDenominator) / (stepDenominator * 2) * ChfStepMinor));
    }
}
