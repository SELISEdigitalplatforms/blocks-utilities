using FluentAssertions;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Requests;
using Subscription.DomainService.Utilities;
using Subscription.DomainService.Validators;

namespace XUnitTest.Subscription;

public sealed class PlanDefinitionRequestValidatorTests
{
    [Fact]
    public async Task A_lifetime_capacity_without_overage_is_valid()
    {
        var request = RequestWithLifetimeMeter();

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task A_lifetime_capacity_cannot_promise_monthly_overage_billing()
    {
        var request = RequestWithLifetimeMeter();
        request.Meters[0].OverageAllowed = true;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_lifetime_meter_overage_invalid");
    }

    /// <summary>
    /// A trial grant on a lifetime meter replaces the plan's own quantity for the trial, the same
    /// as it does for a periodic meter — <see cref="MeterAllowance.Base"/> makes no distinction by
    /// reset policy. The renewal service's trial-conversion resnapshot widens the meter's one
    /// lifetime counter back to the plan's quantity the moment the trial converts, so nothing here
    /// needs the meter to reset for the swap to be well-defined.
    /// </summary>
    [Fact]
    public async Task A_lifetime_capacity_can_have_a_separate_trial_allowance()
    {
        var request = RequestWithLifetimeMeter();
        request.TrialGrants = [new TrialGrantRequest { MeterKey = "storage", IncludedQuantity = 1_000 }];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Legacy_trial_days_alone_is_valid()
    {
        var request = new UpdatePlanRequest { DisplayName = "Plan", TrialDays = 14 };

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task Legacy_trial_days_together_with_the_new_duration_fields_is_rejected()
    {
        var request = new UpdatePlanRequest
        {
            DisplayName = "Plan",
            TrialDays = 14,
            TrialDurationKind = TrialDurationKind.Days,
            TrialDurationCount = 14
        };

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_trial_duration_fields_conflict");
    }

    [Fact]
    public async Task A_days_mode_trial_requires_a_count_between_1_and_365()
    {
        var request = new UpdatePlanRequest
        {
            DisplayName = "Plan",
            TrialDurationKind = TrialDurationKind.Days
        };

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeFalse();

        request.TrialDurationCount = 366;
        result = await new PlanDefinitionRequestValidator().ValidateAsync(request);
        result.IsValid.Should().BeFalse();

        request.TrialDurationCount = 14;
        result = await new PlanDefinitionRequestValidator().ValidateAsync(request);
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task An_anniversary_months_trial_requires_a_count_between_1_and_12()
    {
        var request = new UpdatePlanRequest
        {
            DisplayName = "Plan",
            TrialDurationKind = TrialDurationKind.AnniversaryMonths
        };

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);
        result.IsValid.Should().BeFalse();

        request.TrialDurationCount = 13;
        result = await new PlanDefinitionRequestValidator().ValidateAsync(request);
        result.IsValid.Should().BeFalse();

        request.TrialDurationCount = 12;
        result = await new PlanDefinitionRequestValidator().ValidateAsync(request);
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task An_end_of_calendar_month_trial_must_not_specify_a_count()
    {
        var request = new UpdatePlanRequest
        {
            DisplayName = "Plan",
            TrialDurationKind = TrialDurationKind.EndOfCalendarMonth,
            TrialDurationCount = 1
        };

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeFalse();

        request.TrialDurationCount = null;
        result = await new PlanDefinitionRequestValidator().ValidateAsync(request);
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task A_duration_count_without_a_duration_kind_is_rejected()
    {
        var request = new UpdatePlanRequest { DisplayName = "Plan", TrialDurationCount = 14 };

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task No_trial_fields_at_all_is_valid()
    {
        var request = new UpdatePlanRequest { DisplayName = "Plan" };

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeTrue();
    }

    // ------------------------------------------------------------------ fractional quantities

    /// <summary>
    /// A meter that declares no scale counts whole units, and a fractional allowance on it is
    /// refused. This is the state of every plan authored before fractions existed.
    /// </summary>
    [Fact]
    public async Task A_fraction_on_a_whole_unit_meter_is_refused()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].IncludedQuantity = 512.5m;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_meter_quantity_scale_exceeded");
    }

    [Fact]
    public async Task A_fraction_within_the_declared_scale_is_accepted()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = 1;
        request.Meters[0].IncludedQuantity = 512.5m;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task A_quantity_finer_than_the_declared_scale_is_refused()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = 2;
        request.Meters[0].IncludedQuantity = 512.005m;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_meter_quantity_scale_exceeded");
    }

    [Fact]
    public async Task A_scale_beyond_the_platform_maximum_is_refused()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = MeterQuantity.MaxScale + 1;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_meter_quantity_scale_invalid");
    }

    /// <summary>
    /// An invalid scale reports one mistake, not two: the scale rule owns it, and the conformance
    /// rule stands down rather than also complaining that nothing fits a scale that is not a scale.
    /// </summary>
    [Fact]
    public async Task An_invalid_scale_is_not_reported_twice()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = -1;
        request.Meters[0].IncludedQuantity = 512.5m;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().NotContain(error =>
            error.ErrorCode == "subscription_meter_quantity_scale_exceeded");
    }

    /// <summary>
    /// A rate band's bound has to be a quantity the meter can hold, or the band's edge would sit
    /// between two representable quantities.
    /// </summary>
    [Fact]
    public async Task A_tier_bound_finer_than_the_meters_scale_is_refused()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = 1;
        request.Meters[0].RateTables =
        [
            new MeterRateTableRequest
            {
                CurrencyCode = "CHF",
                Tiers = [new MeterTierRequest { UpToQuantity = 400.05m, UnitAmountMinor = 10 }]
            }
        ];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_meter_quantity_scale_exceeded");
    }

    [Fact]
    public async Task A_carry_forward_cap_finer_than_the_meters_scale_is_refused()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = 1;
        request.Meters[0].ResetPolicy = MeterResetPolicy.CarryForward;
        request.Meters[0].CarryForwardCap = 50.05m;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_meter_quantity_scale_exceeded");
    }

    /// <summary>
    /// A trial grant replaces its meter's allowance, so it is held to that meter's scale — not to
    /// the plan's finest, and not to none at all.
    /// </summary>
    [Fact]
    public async Task A_trial_grant_finer_than_its_own_meters_scale_is_refused()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = 1;
        request.TrialGrants =
        [
            new TrialGrantRequest { MeterKey = "screening", IncludedQuantity = 25.25m }
        ];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_trial_grant_quantity_scale_exceeded");
    }

    [Fact]
    public async Task A_trial_grant_within_its_meters_scale_is_accepted()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = 2;
        request.TrialGrants =
        [
            new TrialGrantRequest { MeterKey = "screening", IncludedQuantity = 25.25m }
        ];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeTrue();
    }

    /// <summary>
    /// A quantity too large to hold is refused at authoring time, which is the only moment there
    /// is a person to tell. Decimal128 can carry more than a decimal can read back.
    /// </summary>
    [Fact]
    public async Task A_quantity_beyond_the_representable_range_is_refused()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].IncludedQuantity = MeterQuantity.MaxMagnitude + 1;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_meter_quantity_scale_exceeded");
    }

    /// <summary>
    /// A counted entitlement's limit may hold whatever its meter can.
    /// </summary>
    /// <remarks>
    /// The API had the same gap the plan form did: the limit is the allowance of the meter it draws
    /// down, and the plan builder fills it in from that meter, so refusing a fractional one made a
    /// fractional meter unusable from the form and inconsistent from the API.
    /// </remarks>
    [Fact]
    public async Task An_entitlement_limit_matching_its_meters_fractional_allowance_is_accepted()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = 2;
        request.Meters[0].IncludedQuantity = 550.55m;
        request.Entitlements =
        [
            new PlanEntitlementRequest
            {
                Key = "screening",
                LimitKind = EntitlementLimitKind.Count,
                Limit = 550.55m,
                MeterKey = "screening"
            }
        ];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeTrue();
    }

    /// <summary>
    /// A limit its meter cannot represent would advertise an allowance the usage gate could never
    /// agree with.
    /// </summary>
    [Fact]
    public async Task An_entitlement_limit_finer_than_its_meter_is_refused()
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].QuantityScale = 1;
        request.Entitlements =
        [
            new PlanEntitlementRequest
            {
                Key = "screening",
                LimitKind = EntitlementLimitKind.Count,
                Limit = 550.55m,
                MeterKey = "screening"
            }
        ];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_entitlement_limit_quantity_scale_exceeded");
    }

    [Fact]
    public async Task A_fractional_entitlement_limit_on_a_whole_unit_meter_is_refused()
    {
        var request = RequestWithPeriodicMeter();
        request.Entitlements =
        [
            new PlanEntitlementRequest
            {
                Key = "screening",
                LimitKind = EntitlementLimitKind.Count,
                Limit = 550.55m,
                MeterKey = "screening"
            }
        ];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_entitlement_limit_quantity_scale_exceeded");
    }

    /// <summary>
    /// An entitlement naming no meter caps something this module does not count, so no meter's
    /// scale governs it — only the platform maximum.
    /// </summary>
    [Fact]
    public async Task A_meterless_entitlement_limit_is_held_only_to_the_platform_maximum()
    {
        var request = RequestWithPeriodicMeter();
        request.Entitlements =
        [
            new PlanEntitlementRequest
            {
                Key = "projects",
                LimitKind = EntitlementLimitKind.Count,
                Limit = 1.5m
            }
        ];

        (await new PlanDefinitionRequestValidator().ValidateAsync(request))
            .Errors
            .Should()
            .NotContain(error =>
                error.ErrorCode == "subscription_entitlement_limit_quantity_scale_exceeded");

        request.Entitlements[0].Limit = 1.00000005m;

        (await new PlanDefinitionRequestValidator().ValidateAsync(request))
            .Errors
            .Should()
            .Contain(error =>
                error.ErrorCode == "subscription_entitlement_limit_quantity_scale_exceeded");
    }

    /// <summary>
    /// An entitlement naming a meter the plan does not define reports that one mistake, not two.
    /// </summary>
    [Fact]
    public async Task An_unknown_meter_does_not_also_report_a_scale_failure()
    {
        var request = RequestWithPeriodicMeter();
        request.Entitlements =
        [
            new PlanEntitlementRequest
            {
                Key = "screening",
                LimitKind = EntitlementLimitKind.Count,
                Limit = 550.55m,
                MeterKey = "nonexistent"
            }
        ];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_entitlement_meter_unknown");
        result.Errors.Should().NotContain(error =>
            error.ErrorCode == "subscription_entitlement_limit_quantity_scale_exceeded");
    }

    [Fact]
    public async Task A_short_pace_beside_a_longer_cap_is_valid()
    {
        var result = await ValidateLimits(
            Pace(UsageWindow.Hour, 1_000, count: 5, rolling: true),
            Pace(UsageWindow.Week, 20_000));

        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task A_meter_takes_at_most_three_limits()
    {
        var result = await ValidateLimits(
            Pace(UsageWindow.Hour, 10),
            Pace(UsageWindow.Day, 100),
            Pace(UsageWindow.Week, 500),
            Pace(UsageWindow.Week, 1_000, count: 2));

        result.Errors.Should().Contain(error => error.ErrorMessage.Contains("at most 3"));
    }

    /// <summary>A day and twenty-four hours are one limit however they were written.</summary>
    [Fact]
    public async Task Two_limits_of_the_same_length_are_refused_whatever_unit_they_use()
    {
        var result = await ValidateLimits(
            Pace(UsageWindow.Hour, 1_000, count: 24),
            Pace(UsageWindow.Day, 2_000));

        result.Errors.Should().Contain(error => error.ErrorMessage.Contains("same length"));
    }

    /// <summary>1,000 an hour beside 500 a day is 500 a day: the hourly figure never bites.</summary>
    [Fact]
    public async Task A_longer_limit_allowing_no_more_than_a_shorter_one_is_refused()
    {
        var result = await ValidateLimits(
            Pace(UsageWindow.Hour, 1_000),
            Pace(UsageWindow.Day, 500));

        result.Errors.Should().Contain(error => error.ErrorMessage.Contains("allow more"));
    }

    [Fact]
    public async Task Each_limit_is_held_to_the_single_pace_rules()
    {
        var result = await ValidateLimits(
            Pace(UsageWindow.Hour, 1_000, count: 5),
            Pace(UsageWindow.Week, 0));

        result.Errors.Should().Contain(error => error.ErrorMessage.Contains("divide a day evenly"));
        result.Errors.Should().Contain(error => error.ErrorMessage.Contains("refuses everything"));
    }

    private static PlanMeterSubLimitRequest Pace(
        UsageWindow window,
        decimal quantity,
        int count = 1,
        bool rolling = false) =>
        new() { Window = window, Quantity = quantity, WindowCount = count, Rolling = rolling };

    private static Task<FluentValidation.Results.ValidationResult> ValidateLimits(
        params PlanMeterSubLimitRequest[] limits)
    {
        var request = RequestWithPeriodicMeter();
        request.Meters[0].SubLimits = [.. limits];

        return new PlanDefinitionRequestValidator().ValidateAsync(request);
    }

    private static UpdatePlanRequest RequestWithPeriodicMeter() => new()
    {
        DisplayName = "Screening plan",
        Meters =
        [
            new PlanMeterRequest
            {
                MeterKey = "screening",
                DisplayName = "Screenings",
                UnitLabel = "screening",
                IncludedQuantity = 100,
                ResetPolicy = MeterResetPolicy.Periodic,
                OverageAllowed = false
            }
        ]
    };

    // ------------------------------------------------------------ unlimited (spec 010)

    [Fact]
    public async Task An_unlimited_meter_with_nothing_relative_to_an_allowance_is_valid()
    {
        var request = RequestWithUnlimitedMeter();
        request.Meters[0].SubLimits =
        [
            new PlanMeterSubLimitRequest { Window = UsageWindow.Day, Quantity = 1_000 }
        ];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors.Select(error => error.ErrorMessage)));
    }

    [Theory]
    [InlineData("quantity")]
    [InlineData("overage")]
    [InlineData("rate_table")]
    [InlineData("threshold")]
    [InlineData("carry_forward")]
    [InlineData("top_up")]
    [InlineData("lifetime")]
    [InlineData("sub_limit")]
    public async Task An_unlimited_meter_refuses_every_setting_defined_relative_to_an_allowance(string setting)
    {
        var request = RequestWithUnlimitedMeter();
        var meter = request.Meters[0];

        switch (setting)
        {
            case "quantity": meter.IncludedQuantity = 10; break;
            case "overage": meter.OverageAllowed = true; break;
            case "rate_table":
                meter.RateTables =
                [
                    new MeterRateTableRequest
                    {
                        CurrencyCode = "CHF",
                        Tiers = [new MeterTierRequest { UpToQuantity = null, UnitAmountMinor = 10 }]
                    }
                ];
                break;
            case "threshold": meter.ThresholdPercents = [80]; break;
            case "carry_forward":
                meter.ResetPolicy = MeterResetPolicy.CarryForward;
                meter.CarryForwardCap = 10;
                break;
            case "top_up":
                meter.TopUp = new MeterTopUpRequest
                {
                    Enabled = true,
                    UnitPrices = [new MeterTopUpPriceRequest { CurrencyCode = "CHF", UnitAmountMinor = 100 }],
                    MinQuantity = 1,
                    MaxQuantity = 10
                };
                break;
            case "lifetime": meter.ResetPolicy = MeterResetPolicy.Never; break;
            case "sub_limit":
                meter.SubLimits =
                [
                    new PlanMeterSubLimitRequest
                    {
                        Window = UsageWindow.Day,
                        Quantity = 10,
                        Behaviour = MeterSubLimitBehaviour.Throttle
                    }
                ];
                break;
        }

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == $"subscription_unlimited_meter_{setting}_invalid");
    }

    [Fact]
    public async Task A_counted_entitlement_on_an_unlimited_meter_carries_no_limit()
    {
        var request = RequestWithUnlimitedMeter();
        request.Entitlements =
        [
            new PlanEntitlementRequest
            {
                Key = "signing",
                LimitKind = EntitlementLimitKind.Count,
                MeterKey = "signature"
            }
        ];

        (await new PlanDefinitionRequestValidator().ValidateAsync(request)).IsValid.Should().BeTrue();

        request.Entitlements[0].Limit = 100;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_entitlement_limit_invalid");
    }

    [Fact]
    public async Task A_counted_entitlement_on_a_metered_allowance_still_needs_its_limit()
    {
        var request = RequestWithUnlimitedMeter();
        request.Meters[0].Unlimited = false;
        request.Entitlements =
        [
            new PlanEntitlementRequest
            {
                Key = "signing",
                LimitKind = EntitlementLimitKind.Count,
                MeterKey = "signature"
            }
        ];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_entitlement_limit_invalid");
    }

    // ------------------------------------------------------------ included per seat (spec 013)

    [Fact]
    public async Task A_per_seat_meter_on_a_plan_with_one_marked_seat_item_is_valid()
    {
        var result = await new PlanDefinitionRequestValidator().ValidateAsync(RequestWithPerSeatMeter());

        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors.Select(error => error.ErrorMessage)));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(2, 2)]
    public async Task A_per_seat_meter_needs_exactly_one_marked_seat_item(int items, int marked)
    {
        var request = RequestWithPerSeatMeter();
        request.QuantityItems = Enumerable.Range(0, items)
            .Select(index => new PlanQuantityItemRequest
            {
                ItemKey = $"item-{index}",
                UnitLabel = "seat",
                CountsMembers = index < marked
            })
            .ToList();

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_per_seat_meter_seat_item_required",
            "the box must be ticked even on a plan selling one quantity (spec 013, decided 2026-12-08)");
    }

    [Fact]
    public async Task A_per_seat_meter_cannot_be_unlimited()
    {
        var request = RequestWithPerSeatMeter();
        request.Meters[0].Unlimited = true;
        request.Meters[0].IncludedQuantity = 0;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_per_seat_meter_unlimited_invalid");
    }

    [Fact]
    public async Task A_per_seat_meter_cannot_be_a_lifetime_meter()
    {
        var request = RequestWithPerSeatMeter();
        request.Meters[0].ResetPolicy = MeterResetPolicy.Never;

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.Errors.Should().Contain(error =>
            error.ErrorCode == "subscription_per_seat_meter_lifetime_invalid");
    }

    [Fact]
    public async Task Without_the_flag_no_seat_item_is_needed()
    {
        var request = RequestWithPerSeatMeter();
        request.Meters[0].IncludedPerSeat = false;
        request.QuantityItems = [];

        var result = await new PlanDefinitionRequestValidator().ValidateAsync(request);

        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors.Select(error => error.ErrorMessage)));
    }

    private static UpdatePlanRequest RequestWithPerSeatMeter() => new()
    {
        DisplayName = "Signature per seat",
        QuantityItems =
        [
            new PlanQuantityItemRequest { ItemKey = "seat", UnitLabel = "seat", CountsMembers = true }
        ],
        Meters =
        [
            new PlanMeterRequest
            {
                MeterKey = "signature",
                DisplayName = "Signature",
                UnitLabel = "signature",
                IncludedQuantity = 6,
                ResetPolicy = MeterResetPolicy.Periodic,
                IncludedPerSeat = true
            }
        ]
    };

    private static UpdatePlanRequest RequestWithUnlimitedMeter() => new()
    {
        DisplayName = "Enterprise",
        Meters =
        [
            new PlanMeterRequest
            {
                MeterKey = "signature",
                DisplayName = "Signature",
                UnitLabel = "signature",
                Unlimited = true,
                IncludedQuantity = 0,
                OverageAllowed = false
            }
        ]
    };

    private static UpdatePlanRequest RequestWithLifetimeMeter() => new()
    {
        DisplayName = "Storage plan",
        Meters =
        [
            new PlanMeterRequest
            {
                MeterKey = "storage",
                DisplayName = "Storage",
                UnitLabel = "byte",
                IncludedQuantity = 5_368_709_120,
                ResetPolicy = MeterResetPolicy.Never,
                OverageAllowed = false
            }
        ]
    };
}
