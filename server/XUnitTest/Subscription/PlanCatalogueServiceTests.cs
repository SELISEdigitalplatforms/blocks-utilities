using FluentAssertions;
using FluentValidation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Payment.DomainService.Enums;
using Payment.DomainService.Services;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Outbox;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Requests;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Services;
using Subscription.DomainService.Utilities;
using Subscription.DomainService.Validators;

namespace XUnitTest.Subscription;

/// <summary>
/// Authoring a plan, and the rules that stop an unusable one being sold.
/// </summary>
public sealed class PlanCatalogueServiceTests
{
    private const string TenantId = "tenant-1";
    private const string OrganizationId = "org-1";

    private readonly Mock<ISubscriptionCatalogueRepository> _catalogue = new();
    private readonly Mock<ISubscriptionRepository> _subscriptions = new();
    private readonly Mock<ISubscriptionContextResolver> _contextResolver = new();
    private readonly Mock<ICurrencyMinorUnitResolver> _currencyResolver = new();
    private readonly Mock<ISubscriptionAuditTrail> _auditTrail = new();
    private readonly Mock<ISubscriptionAuditRepository> _auditEvents = new();
    private readonly List<SubscriptionAuditEvent> _audited = [];
    private Plan? _created;
    private Plan? _updated;

    public PlanCatalogueServiceTests()
    {
        _contextResolver
            .Setup(resolver => resolver.ResolveAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionContextResolution.Resolved(
                new SubscriptionContext(TenantId, OrganizationId, "actor-1", "user-1")));

        _catalogue
            .Setup(repository => repository.TryCreatePlanAsync(
                It.IsAny<Plan>(),
                It.IsAny<CancellationToken>()))
            .Callback<Plan, CancellationToken>((plan, _) => _created = plan)
            .ReturnsAsync(true);

        _auditTrail
            .Setup(trail => trail.RecordAsync(
                It.IsAny<SubscriptionAuditEvent>(),
                It.IsAny<CancellationToken>()))
            .Callback<SubscriptionAuditEvent, CancellationToken>((entry, _) => _audited.Add(entry))
            .Returns(Task.CompletedTask);

        // A plan with no prices yet is the ordinary state right after it is authored, and every
        // path that maps a plan to a response reads this.
        _catalogue
            .Setup(repository => repository.ListPricesAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _currencyResolver
            .Setup(resolver => resolver.TryConvertBack(
                It.IsAny<long>(),
                It.IsAny<string>(),
                out It.Ref<decimal>.IsAny))
            .Returns(true);
    }

    /// <summary>
    /// The regression this guards: the price was written and then the plan read back without
    /// naming the organization it belongs to. The console writes under its own fixed
    /// organization, so the read reported the plan as missing — after the price had already
    /// been committed. The caller saw a failure for work that had actually succeeded.
    /// </summary>
    [Fact]
    public async Task Pricing_another_organizations_plan_returns_that_plan_rather_than_missing()
    {
        var plan = StoredPlan();
        plan.OrganizationId = "org-9";

        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(plan);
        _catalogue
            .Setup(repository => repository.TryCreatePriceAsync(
                It.IsAny<Price>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // The console only reaches org-9 by naming it. Resolving without the name leaves it in
        // its own fixed organization, which is exactly what the price path used to do — so the
        // default setup from the constructor stands in for that.
        _contextResolver
            .Setup(resolver => resolver.ResolveAsync(
                It.IsAny<string>(), "org-9", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionContextResolution.Resolved(
                new SubscriptionContext(TenantId, "org-9", "actor-1", "user-1")));

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                OrganizationId = "org-9",
                CurrencyCode = "CHF",
                UnitAmountMinor = 8900,
                QuantityItemKey = "seat"
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(
            "the price was created, so reporting it as missing is a lie about work that landed");
        result.Value!.PlanId.Should().Be("plan-1");
    }

    /// <summary>
    /// The lookup is keyed by tenant and plan alone, so without this any caller in the tenant
    /// could put a price on another organization's plan.
    /// </summary>
    [Fact]
    public async Task Pricing_a_plan_belonging_to_someone_else_is_refused()
    {
        var plan = StoredPlan();
        plan.OrganizationId = "somebody-else";

        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(plan);

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                CurrencyCode = "CHF",
                UnitAmountMinor = 8900,
                QuantityItemKey = "seat"
            },
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.NotFound);
        _catalogue.Verify(
            repository => repository.TryCreatePriceAsync(
                It.IsAny<Price>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a refused price must not reach the store");
    }

    [Fact]
    public async Task A_tenant_wide_plan_can_still_be_priced()
    {
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredPlan());
        _catalogue
            .Setup(repository => repository.TryCreatePriceAsync(
                It.IsAny<Price>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                CurrencyCode = "CHF",
                UnitAmountMinor = 8900,
                QuantityItemKey = "seat"
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task A_price_forwards_its_requested_organization_to_context_resolution()
    {
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredPlan());

        await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                OrganizationId = "org-9",
                CurrencyCode = "CHF",
                UnitAmountMinor = 8900,
                QuantityItemKey = "seat"
            },
            "corr-1",
            CancellationToken.None);

        _contextResolver.Verify(
            resolver => resolver.ResolveAsync("corr-1", "org-9", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "only the console gets to act on this, and that is decided downstream");
    }

    [Fact]
    public async Task A_plan_keeps_the_products_own_vocabulary()
    {
        var request = NewPlan();
        request.QuantityItems[0].UnitLabel = "workspace";
        request.Meters[0].MeterKey = "envelope";
        request.Entitlements[0].MeterKey = "envelope";

        var result = await Service().CreatePlanAsync(
            request,
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _created!.QuantityItems[0].UnitLabel.Should().Be("workspace");
        _created.Meters[0].MeterKey.Should().Be("envelope",
            "the platform stores the product's word and never substitutes its own");
    }

    [Fact]
    public async Task Plan_features_are_stored_verbatim()
    {
        var request = NewPlan();
        request.FeaturesJson = """{"qualified_signature":true,"max_templates":50}""";

        await Service().CreatePlanAsync(request, "corr-1", CancellationToken.None);

        _created!.FeaturesJson.Should().Be(request.FeaturesJson,
            "nothing here interprets a feature, so nothing may reshape one either");
    }

    [Fact]
    public async Task A_plan_scoped_to_no_organization_serves_the_whole_tenant()
    {
        await Service().CreatePlanAsync(NewPlan(), "corr-1", CancellationToken.None);

        _created!.OrganizationId.Should().BeNull();
    }

    [Fact]
    public async Task Creating_an_organization_plan_resolves_the_requested_scope_and_persists_the_answer()
    {
        var request = NewPlan();
        request.OrganizationId = "org-requested";

        _contextResolver
            .Setup(resolver => resolver.ResolveAsync(
                "corr-1", "org-requested", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionContextResolution.Resolved(
                new SubscriptionContext(TenantId, "org-resolved", "actor-1", "user-1")));

        var result = await Service().CreatePlanAsync(request, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _created!.OrganizationId.Should().Be("org-resolved",
            "the organization resolver, not an untrusted request body, owns catalogue scope");
        _contextResolver.Verify(
            resolver => resolver.ResolveAsync(
                "corr-1", "org-requested", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_duplicate_plan_code_is_a_conflict()
    {
        _catalogue
            .Setup(repository => repository.TryCreatePlanAsync(
                It.IsAny<Plan>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await Service().CreatePlanAsync(
            NewPlan(),
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Conflict);
        result.ErrorCode.Should().Be("subscription_plan_exists");
    }

    [Fact]
    public async Task An_entitlement_naming_an_unknown_meter_is_rejected()
    {
        var request = NewPlan();
        request.Entitlements[0].MeterKey = "not-a-meter";

        var result = await Service().CreatePlanAsync(
            request,
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Validation);
        _catalogue.Verify(
            repository => repository.TryCreatePlanAsync(
                It.IsAny<Plan>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "nothing is written when the plan could never work");
    }

    [Fact]
    public async Task Malformed_plan_features_are_rejected()
    {
        var request = NewPlan();
        request.FeaturesJson = "not json";

        var result = await Service().CreatePlanAsync(
            request,
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Validation);
        result.ValidationErrors.Should().NotBeNull();
    }

    [Fact]
    public async Task Overlapping_rate_tiers_are_rejected()
    {
        var request = NewPlan();
        request.Meters[0].RateTables =
        [
            new MeterRateTableRequest
            {
                CurrencyCode = "CHF",
                Tiers =
                [
                    new MeterTierRequest { UpToQuantity = 500, UnitAmountMinor = 100 },
                    new MeterTierRequest { UpToQuantity = 200, UnitAmountMinor = 90 }
                ]
            }
        ];

        var result = await Service().CreatePlanAsync(
            request,
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Validation);
    }

    [Fact]
    public async Task An_unbounded_tier_anywhere_but_last_is_rejected()
    {
        var request = NewPlan();
        request.Meters[0].RateTables =
        [
            new MeterRateTableRequest
            {
                CurrencyCode = "CHF",
                Tiers =
                [
                    new MeterTierRequest { UpToQuantity = null, UnitAmountMinor = 100 },
                    new MeterTierRequest { UpToQuantity = 500, UnitAmountMinor = 90 }
                ]
            }
        ];

        var result = await Service().CreatePlanAsync(
            request,
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Validation);
    }

    [Fact]
    public async Task A_price_in_a_currency_payments_cannot_charge_is_refused()
    {
        _currencyResolver
            .Setup(resolver => resolver.TryConvertBack(
                It.IsAny<long>(),
                It.IsAny<string>(),
                out It.Ref<decimal>.IsAny))
            .Returns(false);

        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId,
                "plan-1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredPlan());

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                CurrencyCode = "XYZ",
                UnitAmountMinor = 8900,
                QuantityItemKey = "seat"
            },
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Validation);
        result.ErrorCode.Should().Be("subscription_price_invalid");
        _catalogue.Verify(
            repository => repository.TryCreatePriceAsync(
                It.IsAny<Price>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "catching this at authoring time is the point — at checkout it reaches a customer");
    }

    [Fact]
    public async Task A_price_for_an_unknown_quantity_item_is_rejected()
    {
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId,
                "plan-1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredPlan());

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                CurrencyCode = "CHF",
                UnitAmountMinor = 8900,
                QuantityItemKey = "not-an-item"
            },
            "corr-1",
            CancellationToken.None);

        result.ErrorCode.Should().Be("subscription_quantity_item_unknown");
    }

    [Fact]
    public async Task An_out_of_range_tax_rate_is_rejected()
    {
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId,
                "plan-1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredPlan());

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                CurrencyCode = "CHF",
                UnitAmountMinor = 8900,
                QuantityItemKey = "seat",
                TaxRateBasisPoints = 10_001
            },
            "corr-1",
            CancellationToken.None);

        result.ErrorCode.Should().Be("subscription_price_invalid");
        _catalogue.Verify(
            repository => repository.TryCreatePriceAsync(
                It.IsAny<Price>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_tax_rate_without_a_mode_is_refused_rather_than_assumed()
    {
        // The one combination that cannot be interpreted. The same "145 at 7.7%" is either CHF 156.17
        // or CHF 145.00 to the customer, so the author answers the question rather than discovering
        // the answer on an invoice.
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredPlan());

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                CurrencyCode = "CHF",
                UnitAmountMinor = 14_500,
                QuantityItemKey = "seat",
                TaxRateBasisPoints = 770
            },
            "corr-1",
            CancellationToken.None);

        result.ErrorCode.Should().Be("subscription_price_invalid");
        _catalogue.Verify(
            repository => repository.TryCreatePriceAsync(
                It.IsAny<Price>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(TaxMode.Exclusive)]
    [InlineData(TaxMode.Inclusive)]
    public async Task A_priced_tax_mode_is_stored_as_authored(TaxMode mode)
    {
        // Stored rather than normalized, because everything downstream — the snapshot a subscriber
        // is sold on, the invoice they download — reads it from here.
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredPlan());

        Price? stored = null;
        _catalogue
            .Setup(repository => repository.TryCreatePriceAsync(
                It.IsAny<Price>(), It.IsAny<CancellationToken>()))
            .Callback((Price price, CancellationToken _) => stored = price)
            .ReturnsAsync(true);

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                CurrencyCode = "CHF",
                UnitAmountMinor = 14_500,
                QuantityItemKey = "seat",
                TaxRateBasisPoints = 770,
                TaxMode = mode
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        stored!.TaxMode.Should().Be(mode);
        stored.TaxRateBasisPoints.Should().Be(770);
    }

    [Fact]
    public async Task An_untaxed_price_needs_no_mode()
    {
        // Asking how to add nothing would make every flat, untaxed price answer a question about
        // tax it does not have.
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredPlan());
        _catalogue
            .Setup(repository => repository.TryCreatePriceAsync(
                It.IsAny<Price>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                CurrencyCode = "CHF",
                UnitAmountMinor = 14_500,
                QuantityItemKey = "seat"
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Existing_price_tax_can_change_without_touching_subscriber_snapshots()
    {
        var plan = StoredPlan();
        var price = new Price
        {
            ItemId = "price-1",
            TenantId = TenantId,
            PlanId = plan.ItemId,
            Status = CatalogueStatus.Active,
            Version = 4
        };
        _catalogue.Setup(repository => repository.GetPriceAsync(
            TenantId, "price-1", It.IsAny<CancellationToken>())).ReturnsAsync(price);
        _catalogue.Setup(repository => repository.GetPlanAsync(
            TenantId, plan.ItemId, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
        _catalogue.Setup(repository => repository.TryUpdatePriceTaxAsync(
            TenantId, "price-1", 4, 770, TaxMode.Inclusive,
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _subscriptions.Setup(repository => repository.AnySubscriberAsync(
            TenantId, plan.ItemId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await Service().UpdatePriceTaxAsync(
            "price-1",
            new UpdatePriceTaxRequest
            {
                TaxRateBasisPoints = 770,
                TaxMode = TaxMode.Inclusive
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _subscriptions.Verify(repository => repository.AnySubscriberAsync(
            TenantId, plan.ItemId, It.IsAny<CancellationToken>()), Times.Once);
        _subscriptions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_meters_rates_can_change_even_with_a_subscriber_on_the_plan()
    {
        var plan = StoredPlan();
        plan.Meters = [new PlanMeter { MeterKey = "screening", DisplayName = "Screening" }];
        _catalogue.Setup(repository => repository.GetPlanAsync(
            TenantId, plan.ItemId, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
        _catalogue.Setup(repository => repository.TryUpdatePlanMeterRatesAsync(
            TenantId, plan.ItemId, "screening", plan.Version,
            It.IsAny<List<MeterRateTable>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        // A subscriber exists — the case UpdatePlanAsync would refuse outright. Nothing here
        // reads AnySubscriberAsync before writing the new rates; the mapper below queries it only
        // to render the response's hasSubscribers flag, after the write already went through.
        _subscriptions.Setup(repository => repository.AnySubscriberAsync(
            TenantId, plan.ItemId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await Service().UpdatePlanMeterRatesAsync(
            plan.ItemId,
            "screening",
            new UpdatePlanMeterRatesRequest
            {
                RateTables =
                [
                    new MeterRateTableRequest
                    {
                        CurrencyCode = "usd",
                        Tiers = [new MeterTierRequest { UnitAmountMinor = 25 }]
                    }
                ]
            },
            "corr-1",
            CancellationToken.None);

        // The point of this test: unlike UpdatePlanAsync, nothing here asks whether the plan has
        // ever been subscribed to, because a subscriber's overage bills from the meter snapshot
        // copied onto it at signup and never reads the catalogue again.
        result.IsSuccess.Should().BeTrue();
        _catalogue.Verify(repository => repository.TryUpdatePlanMeterRatesAsync(
            TenantId, plan.ItemId, "screening", plan.Version,
            It.Is<List<MeterRateTable>>(tables =>
                tables.Count == 1 && tables[0].CurrencyCode == "USD"),
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Overage_rates_for_existing_subscribers_are_queued_not_pushed_in_the_request()
    {
        var plan = StoredPlan();
        plan.Meters = [new PlanMeter { MeterKey = "screening", DisplayName = "Screening" }];
        _catalogue.Setup(repository => repository.GetPlanAsync(
            TenantId, plan.ItemId, It.IsAny<CancellationToken>())).ReturnsAsync(plan);
        _catalogue.Setup(repository => repository.TryUpdatePlanMeterRatesAsync(
            TenantId, plan.ItemId, "screening", plan.Version,
            It.IsAny<List<MeterRateTable>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _scheduler = new Mock<ISubscriptionWorkScheduler>();

        var result = await Service().UpdatePlanMeterRatesAsync(
            plan.ItemId,
            "screening",
            new UpdatePlanMeterRatesRequest
            {
                RateTables =
                [
                    new MeterRateTableRequest
                    {
                        CurrencyCode = "usd",
                        Tiers = [new MeterTierRequest { UnitAmountMinor = 25 }]
                    }
                ],
                ApplyToExistingSubscribers = true
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _scheduler.Verify(scheduler => scheduler.TryScheduleAsync(
            SubscriptionWorkType.PlanMeterRatesPropagation,
            TenantId,
            "plan-meter-rates/plan-1/corr-1/screening",
            It.IsAny<DateTime>(),
            "corr-1",
            plan.ItemId,
            plan.OrganizationId,
            It.IsAny<CancellationToken>()), Times.Once);
        _subscriptions.Verify(repository => repository.ListRenewableOnPlanAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never,
            "one write per subscriber is exactly what must not run inside the request");
    }

    [Fact]
    public async Task Rates_naming_a_meter_the_plan_does_not_define_are_refused()
    {
        var plan = StoredPlan();
        _catalogue.Setup(repository => repository.GetPlanAsync(
            TenantId, plan.ItemId, It.IsAny<CancellationToken>())).ReturnsAsync(plan);

        var result = await Service().UpdatePlanMeterRatesAsync(
            plan.ItemId,
            "unknown-meter",
            new UpdatePlanMeterRatesRequest(),
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.NotFound);
        result.ErrorCode.Should().Be("subscription_meter_not_found");
    }

    [Fact]
    public async Task Out_of_order_rate_tiers_are_refused_before_anything_is_read()
    {
        var result = await Service().UpdatePlanMeterRatesAsync(
            "plan-1",
            "screening",
            new UpdatePlanMeterRatesRequest
            {
                RateTables =
                [
                    new MeterRateTableRequest
                    {
                        CurrencyCode = "USD",
                        Tiers =
                        [
                            new MeterTierRequest { UpToQuantity = null, UnitAmountMinor = 10 },
                            new MeterTierRequest { UpToQuantity = 100, UnitAmountMinor = 5 }
                        ]
                    }
                ]
            },
            "corr-1",
            CancellationToken.None);

        result.ErrorCode.Should().Be("subscription_meter_tiers_invalid");
        _catalogue.Verify(repository => repository.GetPlanAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_existing_price_can_be_given_an_automatic_discount()
    {
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 4);
        _catalogue.Setup(repository => repository.TryUpdatePriceAutomaticDiscountAsync(
            TenantId, "price-1", 4, 800, AutomaticDiscountCombination.Additive,
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await Service().UpdatePriceDiscountAsync(
            "price-1",
            new UpdatePriceDiscountRequest
            {
                AutomaticDiscountBasisPoints = 800,
                QuantityDiscountCombination = AutomaticDiscountCombination.Additive
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _catalogue.Verify(repository => repository.TryUpdatePriceAutomaticDiscountAsync(
            TenantId, "price-1", 4, 800, AutomaticDiscountCombination.Additive,
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_discount_edit_leaves_existing_subscribers_alone_unless_asked()
    {
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 4);
        _catalogue.Setup(repository => repository.TryUpdatePriceAutomaticDiscountAsync(
            TenantId, "price-1", 4, 1500, AutomaticDiscountCombination.BestDiscount,
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await Service().UpdatePriceDiscountAsync(
            "price-1",
            new UpdatePriceDiscountRequest { AutomaticDiscountBasisPoints = 1500 },
            "corr-1",
            CancellationToken.None);

        _subscriptions.Verify(
            repository => repository.ListRenewableOnPriceAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "an operator who did not tick the box was promised nobody already subscribed is repriced");
    }

    [Fact]
    public async Task A_discount_edit_extended_to_existing_subscribers_reaches_them()
    {
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 4);
        _catalogue.Setup(repository => repository.TryUpdatePriceAutomaticDiscountAsync(
            TenantId, "price-1", 4, 1500, AutomaticDiscountCombination.BestDiscount,
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _subscriptions
            .Setup(repository => repository.ListRenewableOnPriceAsync(
                TenantId, "price-1", null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await Service().UpdatePriceDiscountAsync(
            "price-1",
            new UpdatePriceDiscountRequest
            {
                AutomaticDiscountBasisPoints = 1500,
                ApplyToExistingSubscribers = true
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _subscriptions.Verify(
            repository => repository.ListRenewableOnPriceAsync(
                TenantId, "price-1", null, It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "ticking the box is the operator asking for the subscribers on this price to be repriced");
    }

    [Fact]
    public async Task Clearing_an_automatic_discount_clears_its_combination_too()
    {
        // Zero means "no discount", and a price with no discount must not keep a stale answer to how
        // that discount would have combined with a band.
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 2);
        _catalogue.Setup(repository => repository.TryUpdatePriceAutomaticDiscountAsync(
            TenantId, "price-1", 2, null, null,
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await Service().UpdatePriceDiscountAsync(
            "price-1",
            new UpdatePriceDiscountRequest
            {
                AutomaticDiscountBasisPoints = 0,
                QuantityDiscountCombination = AutomaticDiscountCombination.Additive
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _catalogue.Verify(repository => repository.TryUpdatePriceAutomaticDiscountAsync(
            TenantId, "price-1", 2, null, null,
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_discount_without_a_combination_is_stored_as_the_safe_one()
    {
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 1);
        _catalogue.Setup(repository => repository.TryUpdatePriceAutomaticDiscountAsync(
            TenantId, "price-1", 1, 800, AutomaticDiscountCombination.BestDiscount,
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await Service().UpdatePriceDiscountAsync(
            "price-1",
            new UpdatePriceDiscountRequest { AutomaticDiscountBasisPoints = 800 },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10_001)]
    public async Task An_automatic_discount_outside_nought_to_a_hundred_percent_is_refused(
        int basisPoints)
    {
        var result = await Service().UpdatePriceDiscountAsync(
            "price-1",
            new UpdatePriceDiscountRequest { AutomaticDiscountBasisPoints = basisPoints },
            "corr-1",
            CancellationToken.None);

        result.ErrorCode.Should().Be("subscription_price_discount_invalid");
    }

    [Fact]
    public async Task A_price_that_moved_while_being_saved_reports_a_conflict()
    {
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 7);
        _catalogue.Setup(repository => repository.TryUpdatePriceAutomaticDiscountAsync(
            TenantId, "price-1", 7, 800, It.IsAny<AutomaticDiscountCombination?>(),
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var result = await Service().UpdatePriceDiscountAsync(
            "price-1",
            new UpdatePriceDiscountRequest { AutomaticDiscountBasisPoints = 800 },
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Conflict);
        result.ErrorCode.Should().Be("subscription_price_discount_conflict");
    }

    [Fact]
    public async Task A_new_price_can_be_authored_with_an_automatic_discount()
    {
        Price? stored = null;
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredPlan());
        _catalogue
            .Setup(repository => repository.TryCreatePriceAsync(
                It.IsAny<Price>(), It.IsAny<CancellationToken>()))
            .Callback<Price, CancellationToken>((price, _) => stored = price)
            .ReturnsAsync(true);

        var result = await Service().CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = "plan-1",
                CurrencyCode = "CHF",
                UnitAmountMinor = 100_000,
                AutomaticDiscountBasisPoints = 800,
                QuantityDiscountCombination = AutomaticDiscountCombination.Additive
            },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        stored!.AutomaticDiscountBasisPoints.Should().Be(800);
        stored.QuantityDiscountCombination.Should().Be(AutomaticDiscountCombination.Additive);
    }

    /// <summary>
    /// An active price on the plan, wired for the two lookups every price editor performs.
    /// </summary>
    [Fact]
    public async Task A_price_amount_edit_without_the_box_reaches_new_subscriptions_only()
    {
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 3);
        _catalogue.Setup(repository => repository.TryUpdatePriceAmountAsync(
            TenantId, "price-1", 3, 9_900, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await Service().UpdatePriceAmountAsync(
            "price-1", new UpdatePriceAmountRequest { UnitAmountMinor = 9_900 }, "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _subscriptions.Verify(
            repository => repository.ListRenewableOnPriceAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "an operator who did not tick the box was promised nobody already subscribed is repriced");
    }

    [Fact]
    public async Task A_negative_price_amount_is_refused_before_anything_is_written()
    {
        var result = await Service().UpdatePriceAmountAsync(
            "price-1", new UpdatePriceAmountRequest { UnitAmountMinor = -1 }, "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("subscription_price_amount_invalid");
        _catalogue.Verify(repository => repository.TryUpdatePriceAmountAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<long>(),
            It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_price_amount_extended_to_existing_subscribers_starts_at_their_next_renewal()
    {
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 3);
        _catalogue.Setup(repository => repository.TryUpdatePriceAmountAsync(
            TenantId, "price-1", 3, 9_900, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var subscriber = SubscriberOnPrice();
        var written = CaptureScheduledTerms(subscriber);

        var result = await Service().UpdatePriceAmountAsync(
            "price-1",
            new UpdatePriceAmountRequest { UnitAmountMinor = 9_900, ApplyToExistingSubscribers = true },
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        var (pending, announced) = written.Single();
        pending.Terms.UnitAmountMinor.Should().Be(9_900);
        pending.Terms.TaxRateBasisPoints.Should().Be(810, "an amount edit leaves the tax alone");
        pending.EffectiveAtUtc.Should().Be(subscriber.CurrentPeriodEndUtc,
            "the period already paid for keeps its price; the next one is billed at the new amount");
        announced.EventType.Should().Be(SubscriptionConstants.SubscriptionPriceTermsChangeScheduled,
            "the subscriber is emailed in the same write that schedules the change");
    }

    [Fact]
    public async Task A_tax_edit_keeps_an_amount_change_already_scheduled()
    {
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 3);
        _catalogue.Setup(repository => repository.TryUpdatePriceTaxAsync(
            TenantId, "price-1", 3, 770, TaxMode.Exclusive, It.IsAny<DateTime>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var subscriber = SubscriberOnPrice();
        subscriber.PendingPriceTerms = new PendingPriceTerms
        {
            PriceId = "price-1",
            Terms = new PriceTerms { UnitAmountMinor = 9_900, TaxRateBasisPoints = 810, TaxMode = TaxMode.Exclusive },
            EffectiveAtUtc = subscriber.CurrentPeriodEndUtc
        };
        var written = CaptureScheduledTerms(subscriber);

        await Service().UpdatePriceTaxAsync(
            "price-1",
            new UpdatePriceTaxRequest
            {
                TaxRateBasisPoints = 770,
                TaxMode = TaxMode.Exclusive,
                ApplyToExistingSubscribers = true
            },
            "corr-1",
            CancellationToken.None);

        var terms = written.Single().Pending.Terms;
        terms.TaxRateBasisPoints.Should().Be(770);
        terms.UnitAmountMinor.Should().Be(9_900,
            "the price rise the subscriber was already told about must not be undone by a tax edit");
    }

    /// <summary>A monthly subscriber on price-1 at 89.00 + 8.1% tax, paid for three more weeks.</summary>
    private static SubscriptionDetail SubscriberOnPrice()
    {
        var periodEnd = DateTime.UtcNow.Date.AddDays(21);

        return new SubscriptionDetail
        {
            ItemId = "sub-1",
            TenantId = TenantId,
            OrganizationId = OrganizationId,
            Status = SubscriptionStatus.Active,
            Version = 5,
            CurrencyCode = "CHF",
            Plan = new PlanSnapshot { PlanId = "plan-1", Code = "professional" },
            Price = new PriceSnapshot
            {
                PriceId = "price-1",
                CurrencyCode = "CHF",
                UnitAmountMinor = 8_900,
                TaxRateBasisPoints = 810,
                TaxMode = TaxMode.Exclusive
            },
            CurrentPeriodEndUtc = periodEnd,
            FeeSchedule = new BillingSchedule
            {
                Interval = BillingInterval.Month,
                IntervalCount = 1,
                AnchorInstantUtc = periodEnd.AddMonths(-1),
                TimeZoneId = "UTC",
                AnchorDayOfMonth = periodEnd.Day
            }
        };
    }

    private List<(PendingPriceTerms Pending, SubscriptionOutboxEvent Event)> CaptureScheduledTerms(
        SubscriptionDetail subscriber)
    {
        var written = new List<(PendingPriceTerms, SubscriptionOutboxEvent)>();
        _subscriptions
            .Setup(repository => repository.ListRenewableOnPriceAsync(
                TenantId, "price-1", null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([subscriber]);
        _subscriptions
            .Setup(repository => repository.TrySetPendingPriceTermsAsync(
                TenantId, subscriber.ItemId, subscriber.Version, It.IsAny<PendingPriceTerms>(),
                It.IsAny<SubscriptionOutboxEvent>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, int, PendingPriceTerms, SubscriptionOutboxEvent, CancellationToken>(
                (_, _, _, pending, outboxEvent, _) => written.Add((pending, outboxEvent)))
            .ReturnsAsync(true);

        return written;
    }

    [Fact]
    public async Task A_price_amount_edit_is_recorded_against_its_plan_with_both_amounts()
    {
        var plan = StoredPlan();
        var price = StoredPriceFor(plan, version: 3);
        price.UnitAmountMinor = 8_900;
        price.CurrencyCode = "CHF";
        _catalogue.Setup(repository => repository.TryUpdatePriceAmountAsync(
            TenantId, "price-1", 3, 9_900, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Service().UpdatePriceAmountAsync(
            "price-1", new UpdatePriceAmountRequest { UnitAmountMinor = 9_900 }, "corr-1",
            CancellationToken.None);

        _auditTrail.Verify(trail => trail.RecordAsync(
            It.Is<SubscriptionAuditEvent>(recorded =>
                recorded.Operation == "PriceAmountUpdate" &&
                recorded.AggregateType == "Plan" &&
                recorded.AggregateId == "plan-1" &&
                recorded.TargetPriceId == "price-1" &&
                recorded.AmountMinor == 9_900 &&
                recorded.Detail == "Amount 8900 CHF (minor units) → 9900 CHF (minor units)"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_refused_price_edit_records_nothing()
    {
        var plan = StoredPlan();
        StoredPriceFor(plan, version: 3);
        _catalogue.Setup(repository => repository.TryUpdatePriceAmountAsync(
            TenantId, "price-1", 3, 9_900, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        await Service().UpdatePriceAmountAsync(
            "price-1", new UpdatePriceAmountRequest { UnitAmountMinor = 9_900 }, "corr-1",
            CancellationToken.None);

        _auditTrail.Verify(trail => trail.RecordAsync(
            It.Is<SubscriptionAuditEvent>(recorded => recorded.Operation == "PriceAmountUpdate"),
            It.IsAny<CancellationToken>()), Times.Never,
            "the trail records what happened, and a lost compare-and-set changed nothing");
    }

    [Fact]
    public async Task A_plans_history_is_read_back_newest_first_without_actor_ids()
    {
        var plan = StoredPlan();
        _catalogue.Setup(repository => repository.GetPlanAsync(TenantId, plan.ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(plan);
        _auditEvents.Setup(repository => repository.ListForAggregateAsync(
                TenantId, "Plan", plan.ItemId, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SubscriptionAuditEvent
                {
                    Operation = "PriceTaxUpdate",
                    TargetPriceId = "price-1",
                    Detail = "Tax 8.1% Exclusive → 7.7% Exclusive",
                    ActorId = "actor-1"
                }
            ]);

        var result = await Service().GetPlanAuditAsync(plan.ItemId, null, 0, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        var entry = result.Value!.Single();
        entry.Operation.Should().Be("PriceTaxUpdate");
        entry.PriceId.Should().Be("price-1");
        entry.Detail.Should().Be("Tax 8.1% Exclusive → 7.7% Exclusive");
    }

    [Fact]
    public async Task Another_organizations_plan_history_reports_as_missing()
    {
        var plan = StoredPlan();
        plan.OrganizationId = "org-9";
        _catalogue.Setup(repository => repository.GetPlanAsync(TenantId, plan.ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(plan);

        var result = await Service().GetPlanAuditAsync(plan.ItemId, null, 0, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("subscription_plan_not_found");
        _auditEvents.Verify(repository => repository.ListForAggregateAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private Price StoredPriceFor(Plan plan, int version)
    {
        var price = new Price
        {
            ItemId = "price-1",
            TenantId = TenantId,
            PlanId = plan.ItemId,
            Status = CatalogueStatus.Active,
            Version = version
        };

        _catalogue.Setup(repository => repository.GetPriceAsync(
            TenantId, "price-1", It.IsAny<CancellationToken>())).ReturnsAsync(price);
        _catalogue.Setup(repository => repository.GetPlanAsync(
            TenantId, plan.ItemId, It.IsAny<CancellationToken>())).ReturnsAsync(plan);

        return price;
    }

    [Fact]
    public async Task Another_organizations_plan_reports_as_missing()
    {
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId,
                "plan-2",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Plan
            {
                ItemId = "plan-2",
                TenantId = TenantId,
                OrganizationId = "somebody-else"
            });

        var result = await Service().GetPlanAsync(
            "plan-2",
            null,
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.NotFound,
            "a forbidden response would confirm the identifier exists somewhere else");
    }

    [Fact]
    public async Task A_caller_without_an_organization_is_refused()
    {
        _contextResolver
            .Setup(resolver => resolver.ResolveAsync(
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionContextResolution.Unresolved(
                PaymentFailureKind.Unavailable,
                "subscription_organization_missing",
                "An organization is required."));

        var result = await Service().ListPlansAsync(null, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("subscription_organization_missing");
    }

    [Fact]
    public async Task A_requested_organization_on_list_plans_is_forwarded_to_context_resolution()
    {
        _catalogue
            .Setup(repository => repository.ListPlansAsync(
                It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<PlanCatalogueFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Plan>());

        await Service().ListPlansAsync("org-9", "corr-1", CancellationToken.None);

        _contextResolver.Verify(
            resolver => resolver.ResolveAsync("corr-1", "org-9", It.IsAny<CancellationToken>()),
            Times.Once,
            "only the console gets to act on this, and that is decided downstream in " +
            "SubscriptionContextResolver — this only proves the value reaches it");
    }

    [Fact]
    public async Task A_requested_organization_on_get_plan_is_forwarded_to_context_resolution()
    {
        await Service().GetPlanAsync("plan-1", "org-9", "corr-1", CancellationToken.None);

        _contextResolver.Verify(
            resolver => resolver.ResolveAsync("corr-1", "org-9", It.IsAny<CancellationToken>()),
            Times.Once,
            "only the console gets to act on this, and that is decided downstream in " +
            "SubscriptionContextResolver — this only proves the value reaches it");
    }

    [Fact]
    public async Task A_plan_nobody_has_subscribed_to_can_be_rewritten()
    {
        StorePlan(StoredPlan());
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                TenantId, "plan-1", 1, It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, int, Plan, CancellationToken>(
                (_, _, _, plan, _) => _updated = plan)
            .ReturnsAsync(true);

        var result = await Service().UpdatePlanAsync(
            "plan-1",
            EditedPlan(),
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _updated!.DisplayName.Should().Be("Professional plus");
        _updated.Entitlements[0].Limit.Should().Be(500);
    }

    [Fact]
    public async Task Editing_keeps_the_code_and_scope_the_request_cannot_name()
    {
        var stored = StoredPlan();
        stored.OrganizationId = "org-1";
        StorePlan(stored);
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, int, Plan, CancellationToken>(
                (_, _, _, plan, _) => _updated = plan)
            .ReturnsAsync(true);

        await Service().UpdatePlanAsync("plan-1", EditedPlan(), "corr-1", CancellationToken.None);

        _updated!.Code.Should().Be("professional",
            "configuration points at the code, so an edit may not move it");
        _updated.OrganizationId.Should().Be("org-1",
            "changing the scope would move the plan out from under whoever can see it");
    }

    /// <summary>
    /// Subscribing copies the plan's terms onto the subscription and bills from that copy, so an
    /// edit to a sold plan is the next version for new subscribers and reaches nobody already on
    /// it. Refusing it forced a whole new plan just to fix a mistyped entitlement.
    /// </summary>
    [Fact]
    public async Task A_plan_that_has_been_subscribed_to_can_still_be_edited()
    {
        StorePlan(StoredPlan());
        _subscriptions
            .Setup(repository => repository.AnySubscriberAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                TenantId, "plan-1", 1, It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, int, Plan, CancellationToken>(
                (_, _, _, plan, _) => _updated = plan)
            .ReturnsAsync(true);

        var result = await Service().UpdatePlanAsync(
            "plan-1",
            EditedPlan(),
            "corr-1",
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(
            "existing subscribers bill from their own snapshot, so the edit cannot reprice them");
        _updated!.Entitlements[0].Limit.Should().Be(500);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_credit_price_change_is_recorded_and_pushed_only_when_asked(bool apply, int scheduled)
    {
        var stored = StoredPlan();
        stored.Meters =
        [
            new PlanMeter
            {
                MeterKey = "screening",
                TopUp = new MeterTopUpTerms
                {
                    Enabled = true,
                    UnitPrices = [new MeterTopUpPrice { CurrencyCode = "CHF", UnitAmountMinor = 125 }],
                    MinQuantity = 50,
                    MaxQuantity = 500
                }
            }
        ];
        StorePlan(stored);
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                TenantId, "plan-1", 1, It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _scheduler = new Mock<ISubscriptionWorkScheduler>();
        var edited = EditedPlan();
        edited.Meters[0].TopUp = new MeterTopUpRequest
        {
            Enabled = true,
            UnitPrices = [new MeterTopUpPriceRequest { CurrencyCode = "chf", UnitAmountMinor = 150 }],
            MinQuantity = 50,
            MaxQuantity = 500
        };
        edited.ApplyCreditTermsToExistingSubscribers = apply;

        var result = await Service().UpdatePlanAsync("plan-1", edited, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _auditTrail.Verify(trail => trail.RecordAsync(
            It.Is<SubscriptionAuditEvent>(recorded =>
                recorded.Operation == "PlanCreditTermsUpdate" &&
                recorded.AggregateId == "plan-1" &&
                recorded.Detail!.Contains("CHF 125") && recorded.Detail.Contains("CHF 150")),
            It.IsAny<CancellationToken>()), Times.Once,
            "a credit price change is recorded whether or not it is pushed");
        _scheduler.Verify(scheduler => scheduler.TryScheduleAsync(
            SubscriptionWorkType.PlanCreditTermsPropagation,
            TenantId,
            "plan-credit-terms/plan-1/corr-1/screening",
            It.IsAny<DateTime>(),
            "corr-1",
            "plan-1",
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Exactly(scheduled));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Switching_included_per_seat_on_is_recorded_and_pushed_only_when_asked(bool apply, int scheduled)
    {
        StorePlan(StoredPlan());
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                TenantId, "plan-1", 1, It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _scheduler = new Mock<ISubscriptionWorkScheduler>();
        var edited = EditedPlan();
        edited.QuantityItems = [new PlanQuantityItemRequest { ItemKey = "seat", UnitLabel = "seat", CountsMembers = true }];
        edited.Meters[0].IncludedPerSeat = true;
        edited.ApplyIncludedPerSeatToExistingSubscribers = apply;

        var result = await Service().UpdatePlanAsync("plan-1", edited, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _auditTrail.Verify(trail => trail.RecordAsync(
            It.Is<SubscriptionAuditEvent>(recorded =>
                recorded.Operation == "PlanIncludedPerSeatUpdate" && recorded.AggregateId == "plan-1"),
            It.IsAny<CancellationToken>()), Times.Once);
        _scheduler.Verify(work => work.TryScheduleAsync(
            SubscriptionWorkType.PlanIncludedPerSeatPropagation,
            TenantId,
            "plan-included-per-seat/plan-1/corr-1/screening",
            It.IsAny<DateTime>(),
            "corr-1",
            "plan-1",
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Exactly(scheduled));
    }

    /// <summary>
    /// The case the option exists for: terms changed before it existed, so the plan already holds
    /// them and only the subscribers are behind. Re-saving with the box ticked must reach them even
    /// though nothing changes in that save.
    /// </summary>
    [Fact]
    public async Task Re_saving_unchanged_credit_terms_with_the_box_pushes_the_current_terms()
    {
        StorePlan(StoredPlanSellingCredits(unitAmountMinor: 80));
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                TenantId, "plan-1", 1, It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _scheduler = new Mock<ISubscriptionWorkScheduler>();
        var edited = EditedPlanSellingCredits(unitAmountMinor: 80);
        edited.ApplyCreditTermsToExistingSubscribers = true;

        await Service().UpdatePlanAsync("plan-1", edited, "corr-1", CancellationToken.None);

        _scheduler.Verify(scheduler => scheduler.TryScheduleAsync(
            SubscriptionWorkType.PlanCreditTermsPropagation,
            TenantId,
            "plan-credit-terms/plan-1/corr-1/screening",
            It.IsAny<DateTime>(),
            "corr-1",
            "plan-1",
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once,
            "subscribers still on the old terms are brought in step without changing the plan");
        _auditTrail.Verify(trail => trail.RecordAsync(
            It.Is<SubscriptionAuditEvent>(recorded => recorded.Operation == "PlanCreditTermsReapply"),
            It.IsAny<CancellationToken>()), Times.Once,
            "a push can reprice and email subscribers, so who asked for it is recorded");
        _auditTrail.Verify(trail => trail.RecordAsync(
            It.Is<SubscriptionAuditEvent>(recorded => recorded.Operation == "PlanCreditTermsUpdate"),
            It.IsAny<CancellationToken>()), Times.Never,
            "nothing about the terms changed in this save");
    }

    [Fact]
    public async Task Re_saving_unchanged_credit_terms_without_the_box_pushes_and_records_nothing()
    {
        StorePlan(StoredPlanSellingCredits(unitAmountMinor: 80));
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                TenantId, "plan-1", 1, It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _scheduler = new Mock<ISubscriptionWorkScheduler>();

        await Service().UpdatePlanAsync(
            "plan-1", EditedPlanSellingCredits(unitAmountMinor: 80), "corr-1", CancellationToken.None);

        _scheduler.VerifyNoOtherCalls();
        _auditTrail.Verify(trail => trail.RecordAsync(
            It.Is<SubscriptionAuditEvent>(recorded => recorded.Operation.StartsWith("PlanCreditTerms")),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Plan StoredPlanSellingCredits(long unitAmountMinor)
    {
        var stored = StoredPlan();
        stored.Meters =
        [
            new PlanMeter
            {
                MeterKey = "screening",
                TopUp = new MeterTopUpTerms
                {
                    Enabled = true,
                    UnitPrices = [new MeterTopUpPrice { CurrencyCode = "CHF", UnitAmountMinor = unitAmountMinor }],
                    MinQuantity = 50,
                    MaxQuantity = 500
                }
            }
        ];

        return stored;
    }

    private static UpdatePlanRequest EditedPlanSellingCredits(long unitAmountMinor)
    {
        var edited = EditedPlan();
        edited.Meters[0].TopUp = new MeterTopUpRequest
        {
            Enabled = true,
            UnitPrices = [new MeterTopUpPriceRequest { CurrencyCode = "chf", UnitAmountMinor = unitAmountMinor }],
            MinQuantity = 50,
            MaxQuantity = 500
        };

        return edited;
    }

    /// <summary>
    /// Starting to sell credits on a sold plan reaches the subscribers already on it. Without this
    /// an existing customer is told the credits are "not for sale" while a newer one beside them
    /// can buy, and nothing short of a plan change or a data patch can fix it.
    /// </summary>
    [Fact]
    public async Task An_edit_that_starts_selling_credits_offers_them_to_existing_subscribers()
    {
        StorePlan(StoredPlan());
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                TenantId, "plan-1", 1, It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var edited = EditedPlan();
        edited.Meters[0].TopUp = new MeterTopUpRequest
        {
            Enabled = true,
            UnitPrices = [new MeterTopUpPriceRequest { CurrencyCode = "chf", UnitAmountMinor = 125 }],
            MinQuantity = 50,
            MaxQuantity = 500
        };

        var result = await Service().UpdatePlanAsync("plan-1", edited, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _subscriptions.Verify(
            repository => repository.AdoptMeterTopUpAsync(
                TenantId,
                "plan-1",
                "screening",
                It.Is<MeterTopUpTerms>(terms =>
                    terms.Enabled && terms.MaxQuantity == 500 && terms.UnitPrices[0].CurrencyCode == "CHF"),
                It.IsAny<CancellationToken>()),
            Times.Once,
            "the stored plan's id and the normalized terms are what existing snapshots must adopt");
    }

    [Fact]
    public async Task An_edit_that_sells_no_credits_touches_no_subscriber()
    {
        StorePlan(StoredPlan());
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                TenantId, "plan-1", 1, It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Service().UpdatePlanAsync("plan-1", EditedPlan(), "corr-1", CancellationToken.None);

        _subscriptions.Verify(
            repository => repository.AdoptMeterTopUpAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<MeterTopUpTerms>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "an edit with nothing new to offer must not reach into subscriptions at all");
    }

    [Fact]
    public async Task A_refused_edit_offers_nothing_to_subscribers()
    {
        StorePlan(StoredPlan());
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                TenantId, "plan-1", 1, It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var edited = EditedPlan();
        edited.Meters[0].TopUp = new MeterTopUpRequest
        {
            Enabled = true,
            UnitPrices = [new MeterTopUpPriceRequest { CurrencyCode = "CHF", UnitAmountMinor = 125 }],
            MinQuantity = 50,
            MaxQuantity = 500
        };

        var result = await Service().UpdatePlanAsync("plan-1", edited, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        _subscriptions.Verify(
            repository => repository.AdoptMeterTopUpAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<MeterTopUpTerms>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "terms the catalogue refused to record must not be offered to anyone");
    }

    /// <summary>
    /// The replaced version is kept before the write that replaces it. The other order would let
    /// a crash between the two erase a version some subscriber is still billed from.
    /// </summary>
    [Fact]
    public async Task An_edit_keeps_the_version_it_replaces_before_writing_the_next()
    {
        var stored = StoredPlan();
        StorePlan(stored);
        var calls = new List<string>();
        Plan? recorded = null;
        _catalogue
            .Setup(repository => repository.RecordPlanVersionAsync(
                It.IsAny<Plan>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<Plan, DateTime, CancellationToken>((plan, _, _) =>
            {
                recorded = plan;
                calls.Add("record");
            })
            .Returns(Task.CompletedTask);
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("update"))
            .ReturnsAsync(true);

        await Service().UpdatePlanAsync("plan-1", EditedPlan(), "corr-1", CancellationToken.None);

        calls.Should().Equal(["record", "update"],
            "recording after the write would lose the old version on a crash in between");
        recorded.Should().BeSameAs(stored,
            "the history must hold the version as it was read, not the edit being applied");
    }

    [Fact]
    public async Task Archiving_keeps_the_active_version_it_ends()
    {
        var stored = ActivePlan();
        StorePlan(stored);
        _catalogue
            .Setup(repository => repository.TryArchivePlanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Service().ArchivePlanAsync("plan-1", null, "corr-1", CancellationToken.None);

        _catalogue.Verify(
            repository => repository.RecordPlanVersionAsync(
                stored, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "archiving moves the version on, and a gap in the history would have nothing to explain it");
    }

    [Fact]
    public async Task A_plans_history_lists_its_superseded_versions_newest_first()
    {
        StorePlan(StoredPlan());
        var v1 = StoredPlan();
        v1.DisplayName = "Professional (launch)";
        _catalogue
            .Setup(repository => repository.ListPlanVersionsAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PlanVersionRecord
                {
                    ItemId = PlanVersionRecord.IdOf("plan-1", 1),
                    TenantId = TenantId,
                    PlanId = "plan-1",
                    Version = 1,
                    SupersededAtUtc = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
                    Plan = v1
                }
            ]);

        var result = await Service().ListPlanVersionsAsync(
            "plan-1", null, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().ContainSingle();
        result.Value![0].Version.Should().Be(1);
        result.Value[0].Plan.DisplayName.Should().Be("Professional (launch)",
            "a support question about what v1 sold is answered from this, not from today's plan");
    }

    [Fact]
    public async Task Another_organizations_plan_history_reads_as_missing()
    {
        var stored = StoredPlan();
        stored.OrganizationId = "somebody-else";
        StorePlan(stored);

        var result = await Service().ListPlanVersionsAsync(
            "plan-1", null, "corr-1", CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.NotFound,
            "a plan's history must not reveal a plan its organization cannot see");
        _catalogue.Verify(
            repository => repository.ListPlanVersionsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Another_organizations_plan_reads_as_missing_rather_than_editable()
    {
        var stored = StoredPlan();
        stored.OrganizationId = "somebody-else";
        StorePlan(stored);

        var result = await Service().UpdatePlanAsync(
            "plan-1",
            EditedPlan(),
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.NotFound);
    }

    [Fact]
    public async Task An_edit_that_lost_the_version_race_is_refused_rather_than_overwriting()
    {
        StorePlan(StoredPlan());
        _catalogue
            .Setup(repository => repository.TryUpdatePlanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<Plan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await Service().UpdatePlanAsync(
            "plan-1",
            EditedPlan(),
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Conflict);
        result.ErrorCode.Should().Be("subscription_plan_changed");
    }

    [Fact]
    public async Task An_edit_is_held_to_the_same_rules_as_authoring()
    {
        StorePlan(StoredPlan());
        var request = EditedPlan();
        request.Entitlements[0].MeterKey = "not-a-meter";

        var result = await Service().UpdatePlanAsync(
            "plan-1",
            request,
            "corr-1",
            CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Validation);
        result.ValidationErrors.Should().NotBeNull();
        _catalogue.Verify(
            repository => repository.TryUpdatePlanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<Plan>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "an edit that stored something a create would have refused would be a hole");
    }

    [Fact]
    public async Task A_requested_organization_on_update_is_forwarded_to_context_resolution()
    {
        StorePlan(StoredPlan());
        var request = EditedPlan();
        request.OrganizationId = "org-9";

        await Service().UpdatePlanAsync("plan-1", request, "corr-1", CancellationToken.None);

        _contextResolver.Verify(
            resolver => resolver.ResolveAsync("corr-1", "org-9", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task A_plan_that_has_been_subscribed_to_says_so_when_read()
    {
        StorePlan(StoredPlan());
        _subscriptions
            .Setup(repository => repository.AnySubscriberAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await Service().GetPlanAsync(
            "plan-1",
            null,
            "corr-1",
            CancellationToken.None);

        result.Value!.HasSubscribers.Should().BeTrue(
            "the portal has to be able to say why editing is closed before offering it");
    }

    /// <summary>
    /// Purely a label: naming a predecessor neither migrates anyone nor touches either plan's
    /// editability or purchasability, so this only checks that the link and its resolved name
    /// come back — not that anything about the plans themselves changed.
    /// </summary>
    [Fact]
    public async Task A_plan_can_name_a_predecessor_for_display()
    {
        var predecessor = StoredPlan();
        predecessor.ItemId = "plan-0";
        predecessor.DisplayName = "Legacy professional";
        StorePlan(predecessor);

        var request = NewPlan();
        request.PredecessorPlanId = "plan-0";

        var result = await Service().CreatePlanAsync(request, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _created!.PredecessorPlanId.Should().Be("plan-0");
        result.Value!.PredecessorDisplayName.Should().Be("Legacy professional",
            "the caller should not need a second lookup to render a link");
    }

    [Fact]
    public async Task An_organization_scoped_plan_can_be_duplicated_as_its_successor()
    {
        var predecessor = StoredPlan();
        predecessor.ItemId = "plan-0";
        predecessor.OrganizationId = "org-9";
        predecessor.DisplayName = "Legacy professional";
        StorePlan(predecessor);

        _contextResolver
            .Setup(resolver => resolver.ResolveAsync(
                "corr-1", "org-9", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubscriptionContextResolution.Resolved(
                new SubscriptionContext(TenantId, "org-9", "actor-1", "user-1")));

        var request = NewPlan();
        request.OrganizationId = "org-9";
        request.PredecessorPlanId = "plan-0";

        var result = await Service().CreatePlanAsync(request, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _created!.OrganizationId.Should().Be("org-9");
        _created.PredecessorPlanId.Should().Be("plan-0");
        result.Value!.PredecessorDisplayName.Should().Be("Legacy professional");
    }

    [Fact]
    public async Task A_predecessor_that_does_not_exist_is_refused()
    {
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "missing", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Plan?)null);

        var request = NewPlan();
        request.PredecessorPlanId = "missing";

        var result = await Service().CreatePlanAsync(request, "corr-1", CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Validation);
        result.ErrorCode.Should().Be("subscription_plan_predecessor_not_found");
        _catalogue.Verify(
            repository => repository.TryCreatePlanAsync(It.IsAny<Plan>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a stray or foreign id must never be stored, even as a label");
    }

    [Fact]
    public async Task A_predecessor_scoped_to_another_organization_is_refused()
    {
        var predecessor = StoredPlan();
        predecessor.ItemId = "plan-9";
        predecessor.OrganizationId = "org-9";
        StorePlan(predecessor);

        var request = NewPlan();
        request.PredecessorPlanId = "plan-9";

        var result = await Service().CreatePlanAsync(request, "corr-1", CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.Validation);
        result.ErrorCode.Should().Be("subscription_plan_predecessor_not_found",
            "not found and not visible are reported the same way, so an organization boundary " +
            "cannot be discovered through what error comes back");
    }

    [Fact]
    public async Task A_plan_reports_the_successor_that_named_it_as_a_predecessor()
    {
        var stored = StoredPlan();
        StorePlan(stored);

        var successor = StoredPlan();
        successor.ItemId = "plan-2";
        successor.DisplayName = "Professional (2026)";
        successor.PredecessorPlanId = stored.ItemId;

        _catalogue
            .Setup(repository => repository.FindSuccessorPlanAsync(
                TenantId, stored.ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(successor);

        var result = await Service().GetPlanAsync(stored.ItemId, null, "corr-1", CancellationToken.None);

        result.Value!.SuccessorPlanId.Should().Be("plan-2");
        result.Value.SuccessorDisplayName.Should().Be("Professional (2026)");
    }

    [Fact]
    public async Task A_plan_with_no_successor_reports_none()
    {
        StorePlan(StoredPlan());
        _catalogue
            .Setup(repository => repository.FindSuccessorPlanAsync(
                TenantId, "plan-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Plan?)null);

        var result = await Service().GetPlanAsync("plan-1", null, "corr-1", CancellationToken.None);

        result.Value!.SuccessorPlanId.Should().BeNull();
        result.Value.SuccessorDisplayName.Should().BeNull();
    }

    [Fact]
    public async Task Archiving_a_price_takes_it_off_the_menu()
    {
        StorePlan(StoredPlan());
        _catalogue
            .Setup(repository => repository.GetPriceAsync(
                TenantId, "price-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Price { ItemId = "price-1", TenantId = TenantId, PlanId = "plan-1" });
        _catalogue
            .Setup(repository => repository.TryArchivePriceAsync(
                TenantId, "price-1", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await Service().ArchivePriceAsync(
            "price-1", null, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _catalogue.Verify(
            repository => repository.TryArchivePriceAsync(
                TenantId, "price-1", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Archiving_a_price_that_is_already_off_the_menu_is_a_conflict()
    {
        // Reported rather than treated as success, so a second click does not read as having
        // retired something a moment ago.
        StorePlan(StoredPlan());
        _catalogue
            .Setup(repository => repository.GetPriceAsync(
                TenantId, "price-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Price { ItemId = "price-1", TenantId = TenantId, PlanId = "plan-1" });
        _catalogue
            .Setup(repository => repository.TryArchivePriceAsync(
                TenantId, "price-1", It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await Service().ArchivePriceAsync(
            "price-1", null, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(PaymentFailureKind.Conflict);
        result.ErrorCode.Should().Be("subscription_price_not_active");
    }

    [Fact]
    public async Task Another_organizations_price_cannot_be_archived()
    {
        // The price lookup is keyed only by tenant, so without the plan's visibility check any
        // caller in the tenant could retire another organization's price.
        var plan = StoredPlan();
        plan.OrganizationId = "org-9";
        StorePlan(plan);
        _catalogue
            .Setup(repository => repository.GetPriceAsync(
                TenantId, "price-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Price { ItemId = "price-1", TenantId = TenantId, PlanId = "plan-1" });

        var result = await Service().ArchivePriceAsync(
            "price-1", null, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.FailureKind.Should().Be(PaymentFailureKind.NotFound);
        _catalogue.Verify(
            repository => repository.TryArchivePriceAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_price_that_does_not_exist_is_not_found()
    {
        _catalogue
            .Setup(repository => repository.GetPriceAsync(
                TenantId, "price-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Price?)null);

        var result = await Service().ArchivePriceAsync(
            "price-1", null, "corr-1", CancellationToken.None);

        result.FailureKind.Should().Be(PaymentFailureKind.NotFound);
    }

    private void StorePlan(Plan plan) =>
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, plan.ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(plan);

    // ---- archiving a plan --------------------------------------------------

    /// <summary>An active plan, which is the only state this operation accepts.</summary>
    private static Plan ActivePlan()
    {
        var plan = StoredPlan();
        plan.Status = CatalogueStatus.Active;

        return plan;
    }

    private void GivenPlan(Plan plan) =>
        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId,
                plan.ItemId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(plan);

    /// <summary>
    /// The write is conditional on the plan still being active and still at the version just
    /// read, so an archive can never be applied to terms the caller did not see.
    /// </summary>
    [Fact]
    public async Task Archiving_an_active_plan_writes_once_against_the_version_it_read()
    {
        var plan = ActivePlan();
        GivenPlan(plan);
        _catalogue
            .Setup(repository => repository.TryArchivePlanAsync(
                TenantId,
                plan.ItemId,
                plan.Version,
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await Service().ArchivePlanAsync(
            plan.ItemId, OrganizationId, "correlation-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _catalogue.Verify(
            repository => repository.TryArchivePlanAsync(
                TenantId, plan.ItemId, plan.Version, It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// A retried request — a double-clicked button, a client that never saw the first response —
    /// has one sensible answer, and it is not an error about work that has already happened.
    /// </summary>
    [Fact]
    public async Task Archiving_an_already_archived_plan_succeeds_without_writing_again()
    {
        var plan = StoredPlan();
        plan.Status = CatalogueStatus.Archived;
        GivenPlan(plan);

        var result = await Service().ArchivePlanAsync(
            plan.ItemId, OrganizationId, "correlation-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _catalogue.Verify(
            repository => repository.TryArchivePlanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        _audited.Should().ContainSingle(entry => entry.Outcome == "AlreadyArchived");
    }

    /// <summary>
    /// Two archive requests racing. The loser is told it succeeded, because the state both asked
    /// for is the state the plan is now in.
    /// </summary>
    [Fact]
    public async Task Losing_a_race_to_another_archive_still_reports_success()
    {
        var plan = ActivePlan();
        var archived = StoredPlan();
        archived.Status = CatalogueStatus.Archived;
        archived.Version = plan.Version + 1;

        _catalogue
            .SetupSequence(repository => repository.GetPlanAsync(
                TenantId, plan.ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(plan)
            .ReturnsAsync(archived)
            .ReturnsAsync(archived);

        _catalogue
            .Setup(repository => repository.TryArchivePlanAsync(
                TenantId, plan.ItemId, plan.Version, It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await Service().ArchivePlanAsync(
            plan.ItemId, OrganizationId, "correlation-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _audited.Should().ContainSingle(entry => entry.Outcome == "AlreadyArchived");
    }

    /// <summary>
    /// An unrelated edit landing in between is a different matter: the plan the caller decided to
    /// archive is not the plan on disk any more, so the decision is sent back rather than applied.
    /// </summary>
    [Fact]
    public async Task An_unrelated_edit_landing_first_refuses_the_archive_as_a_conflict()
    {
        var plan = ActivePlan();
        var edited = ActivePlan();
        edited.Version = plan.Version + 1;
        edited.DisplayName = "Renamed by somebody else";

        _catalogue
            .SetupSequence(repository => repository.GetPlanAsync(
                TenantId, plan.ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(plan)
            .ReturnsAsync(edited);

        _catalogue
            .Setup(repository => repository.TryArchivePlanAsync(
                TenantId, plan.ItemId, plan.Version, It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await Service().ArchivePlanAsync(
            plan.ItemId, OrganizationId, "correlation-1", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("subscription_plan_changed");
        _audited.Should().ContainSingle(entry => entry.Outcome == "Conflict");
    }

    /// <summary>
    /// A draft appears in no catalogue view, so there is nothing to take off a menu, and archiving
    /// is permanent: honouring this would strand the plan in a state it could never be sold from.
    /// </summary>
    [Fact]
    public async Task A_draft_plan_cannot_be_archived()
    {
        var plan = StoredPlan();
        plan.Status = CatalogueStatus.Draft;
        GivenPlan(plan);

        var result = await Service().ArchivePlanAsync(
            plan.ItemId, OrganizationId, "correlation-1", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        _catalogue.Verify(
            repository => repository.TryArchivePlanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Another organization's plan must answer exactly as an absent one does. A different message
    /// for a plan that exists elsewhere would let one organization enumerate another's catalogue.
    /// </summary>
    [Fact]
    public async Task Archiving_another_organizations_plan_is_indistinguishable_from_not_found()
    {
        var plan = ActivePlan();
        plan.OrganizationId = "org-9";
        GivenPlan(plan);

        var invisible = await Service().ArchivePlanAsync(
            plan.ItemId, OrganizationId, "correlation-1", CancellationToken.None);

        _catalogue
            .Setup(repository => repository.GetPlanAsync(
                TenantId, "plan-absent", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Plan?)null);

        var absent = await Service().ArchivePlanAsync(
            "plan-absent", OrganizationId, "correlation-1", CancellationToken.None);

        invisible.IsSuccess.Should().BeFalse();
        absent.IsSuccess.Should().BeFalse();
        invisible.ErrorCode.Should().Be(absent.ErrorCode);
        invisible.ErrorMessage.Should().Be(absent.ErrorMessage);
        _catalogue.Verify(
            repository => repository.TryArchivePlanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// Everything the trail is read for later: which plan, under whose scope, by whom, from what
    /// to what, and tied to the request that did it.
    /// </summary>
    [Fact]
    public async Task A_successful_archive_records_the_plan_the_actor_and_the_transition()
    {
        var plan = ActivePlan();
        GivenPlan(plan);
        _catalogue
            .Setup(repository => repository.TryArchivePlanAsync(
                TenantId, plan.ItemId, plan.Version, It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Service().ArchivePlanAsync(
            plan.ItemId, OrganizationId, "correlation-7", CancellationToken.None);

        var entry = _audited.Should().ContainSingle().Subject;
        entry.Operation.Should().Be("PlanArchive");
        entry.Outcome.Should().Be("Changed");
        entry.AggregateType.Should().Be("Plan");
        entry.AggregateId.Should().Be(plan.ItemId);
        entry.AggregateCode.Should().Be(plan.Code);
        entry.FromStatus.Should().Be("Active");
        entry.ToStatus.Should().Be("Archived");
        entry.TenantId.Should().Be(TenantId);
        entry.OrganizationId.Should().Be(OrganizationId);
        entry.ActorId.Should().Be("actor-1");
        entry.CorrelationId.Should().Be("correlation-7");

        // Left null on purpose: this is a catalogue change, and the subscribers holding a snapshot
        // of the plan are precisely the ones it does not touch.
        entry.SubscriptionId.Should().BeNull();
    }

    /// <summary>
    /// An audit write that fails must not turn a plan that really was archived into an error the
    /// caller retries against a plan already in the state they asked for.
    /// </summary>
    [Fact]
    public async Task A_failing_audit_write_does_not_fail_the_archive()
    {
        var plan = ActivePlan();
        GivenPlan(plan);
        _catalogue
            .Setup(repository => repository.TryArchivePlanAsync(
                TenantId, plan.ItemId, plan.Version, It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _auditTrail
            .Setup(trail => trail.RecordAsync(
                It.IsAny<SubscriptionAuditEvent>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("audit store unreachable"));

        var result = await Service().ArchivePlanAsync(
            plan.ItemId, OrganizationId, "correlation-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
    }

    /// <summary>
    /// Every catalogue mutation, refused on an archived plan. Named individually rather than
    /// checked once on the guard, because it is the set that matters: each of these exists only to
    /// change what a future subscriber pays, and an archived plan has no future subscriber.
    /// </summary>
    [Fact]
    public async Task Every_catalogue_mutation_refuses_an_archived_plan()
    {
        var plan = StoredPlan();
        plan.Status = CatalogueStatus.Archived;
        GivenPlan(plan);

        var price = new Price
        {
            ItemId = "price-1",
            TenantId = TenantId,
            PlanId = plan.ItemId,
            CurrencyCode = "CHF",
            Status = CatalogueStatus.Active,
            Version = 1
        };

        _catalogue
            .Setup(repository => repository.GetPriceAsync(
                TenantId, price.ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(price);

        var service = Service();

        var update = await service.UpdatePlanAsync(
            plan.ItemId, EditedPlan(), "correlation-1", CancellationToken.None);

        var newPrice = await service.CreatePriceAsync(
            new CreatePriceRequest
            {
                PlanId = plan.ItemId,
                CurrencyCode = "CHF",
                UnitAmountMinor = 1_000,
                Interval = BillingInterval.Month,
                IntervalCount = 1
            },
            "correlation-1",
            CancellationToken.None);

        var tax = await service.UpdatePriceTaxAsync(
            price.ItemId,
            new UpdatePriceTaxRequest { TaxRateBasisPoints = 810, TaxMode = TaxMode.Exclusive },
            "correlation-1",
            CancellationToken.None);

        var discount = await service.UpdatePriceDiscountAsync(
            price.ItemId,
            new UpdatePriceDiscountRequest { AutomaticDiscountBasisPoints = 500 },
            "correlation-1",
            CancellationToken.None);

        var retire = await service.ArchivePriceAsync(
            price.ItemId, OrganizationId, "correlation-1", CancellationToken.None);

        foreach (var refused in new[] { update, newPrice, tax, discount, retire })
        {
            refused.IsSuccess.Should().BeFalse();
            refused.ErrorCode.Should().Be("subscription_plan_archived");
        }
    }

    /// <summary>
    /// Reading is deliberately still open. Inspecting an archived plan is what the Archived filter
    /// is for, and duplicating one is how a replacement gets made.
    /// </summary>
    [Fact]
    public async Task An_archived_plan_can_still_be_read()
    {
        var plan = StoredPlan();
        plan.Status = CatalogueStatus.Archived;
        GivenPlan(plan);

        var result = await Service().GetPlanAsync(
            plan.ItemId, OrganizationId, "correlation-1", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be("Archived");
    }

    /// <summary>
    /// The default is what every subscriber-facing caller sends by omitting the parameter, and it
    /// is what keeps archived plans out of subscribe and change-plan selectors without those
    /// screens filtering anything themselves.
    /// </summary>
    [Fact]
    public async Task Listing_without_a_filter_asks_the_repository_for_active_plans_only()
    {
        _catalogue
            .Setup(repository => repository.ListPlansAsync(
                TenantId,
                OrganizationId,
                It.IsAny<PlanCatalogueFilter>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await Service().ListPlansAsync(OrganizationId, "correlation-1", CancellationToken.None);

        _catalogue.Verify(
            repository => repository.ListPlansAsync(
                TenantId, OrganizationId, PlanCatalogueFilter.Active,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(PlanCatalogueFilter.Archived)]
    [InlineData(PlanCatalogueFilter.All)]
    public async Task An_administrative_filter_reaches_the_repository_unchanged(
        PlanCatalogueFilter filter)
    {
        _catalogue
            .Setup(repository => repository.ListPlansAsync(
                TenantId,
                OrganizationId,
                It.IsAny<PlanCatalogueFilter>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await Service().ListPlansAsync(
            OrganizationId, "correlation-1", CancellationToken.None, filter);

        _catalogue.Verify(
            repository => repository.ListPlansAsync(
                TenantId, OrganizationId, filter, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// A requested family reaches the repository as given.
    /// </summary>
    /// <remarks>
    /// Verified rather than assumed because the parameter is optional: a service that simply forgot
    /// to forward it would compile, list every family, and look correct on a tenant that only has
    /// one.
    /// </remarks>
    [Fact]
    public async Task A_requested_family_reaches_the_repository_unchanged()
    {
        _catalogue
            .Setup(repository => repository.ListPlansAsync(
                TenantId,
                OrganizationId,
                It.IsAny<PlanCatalogueFilter>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>()))
            .ReturnsAsync([]);

        await Service().ListPlansAsync(
            OrganizationId,
            "correlation-1",
            CancellationToken.None,
            PlanCatalogueFilter.Active,
            "growth");

        _catalogue.Verify(
            repository => repository.ListPlansAsync(
                TenantId,
                OrganizationId,
                PlanCatalogueFilter.Active,
                It.IsAny<CancellationToken>(),
                "growth"),
            Times.Once);
    }

    /// <summary>
    /// Omitting the family asks the repository for every family, which is what every caller before
    /// this did and still does.
    /// </summary>
    [Fact]
    public async Task Omitting_the_family_asks_for_every_family()
    {
        _catalogue
            .Setup(repository => repository.ListPlansAsync(
                TenantId,
                OrganizationId,
                It.IsAny<PlanCatalogueFilter>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<string?>()))
            .ReturnsAsync([]);

        await Service().ListPlansAsync(OrganizationId, "correlation-1", CancellationToken.None);

        _catalogue.Verify(
            repository => repository.ListPlansAsync(
                TenantId,
                OrganizationId,
                PlanCatalogueFilter.Active,
                It.IsAny<CancellationToken>(),
                null),
            Times.Once);
    }

    private PlanCatalogueService Service() => new(
        _catalogue.Object,
        _subscriptions.Object,
        _contextResolver.Object,
        new CreatePlanRequestValidator(),
        new UpdatePlanRequestValidator(),
        new CreatePriceRequestValidator(_currencyResolver.Object),
        new PlanResponseMapper(),
        _auditTrail.Object,
        NullLogger<PlanCatalogueService>.Instance,
        new ExistingSubscriberPriceTerms(
            _subscriptions.Object,
            new SubscriptionOutboxEventFactory(),
            Mock.Of<IOptionsMonitor<SubscriptionOptions>>(
                options => options.CurrentValue == new SubscriptionOptions()),
            TimeProvider.System,
            NullLogger<ExistingSubscriberPriceTerms>.Instance),
        auditEvents: _auditEvents.Object,
        scheduler: _scheduler?.Object);

    private Mock<ISubscriptionWorkScheduler>? _scheduler;

    private static Plan StoredPlan() => new()
    {
        ItemId = "plan-1",
        TenantId = TenantId,
        Code = "professional",
        Version = 1,
        QuantityItems = [new PlanQuantityItem { ItemKey = "seat", UnitLabel = "seat" }]
    };

    /// <summary>The same plan as <see cref="NewPlan"/>, renamed — an edit names no code.</summary>
    private static UpdatePlanRequest EditedPlan()
    {
        var authored = NewPlan();

        return new UpdatePlanRequest
        {
            DisplayName = "Professional plus",
            QuantityItems = authored.QuantityItems,
            Meters = authored.Meters,
            Entitlements = authored.Entitlements,
            TrialGrants = authored.TrialGrants
        };
    }

    /// <summary>
    /// A meter's declared scale reaches the stored plan.
    /// </summary>
    /// <remarks>
    /// Without this the catalogue would hold a fractional allowance on a meter that reports itself
    /// as counting whole units, and every quantity recorded against it would then be refused.
    /// </remarks>
    [Fact]
    public async Task A_meters_quantity_scale_is_persisted()
    {
        var request = NewPlan();
        request.Meters[0].QuantityScale = 3;
        request.Meters[0].IncludedQuantity = 512.5m;

        await Service().CreatePlanAsync(request, "corr-1", CancellationToken.None);

        _created!.Meters[0].QuantityScale.Should().Be(3);
        _created!.Meters[0].IncludedQuantity.Should().Be(512.5m);
    }

    /// <summary>
    /// A carry-forward meter's cap reaches the stored plan.
    /// </summary>
    /// <remarks>
    /// It did not before. The cap was validated as mandatory, reported as null by three responses,
    /// and read as "no cap at all" by <c>MeterAllowance.CarriedIn</c> — so a dormant subscription
    /// banked allowance forever, which is the outcome the validator's own message says requiring
    /// the cap prevents. Every existing test set the field directly on a snapshot, so nothing
    /// exercised the path from the request that authored it.
    /// </remarks>
    [Fact]
    public async Task Included_per_seat_is_persisted()
    {
        var request = NewPlan();
        request.QuantityItems[0].CountsMembers = true;
        request.Meters[0].IncludedPerSeat = true;

        await Service().CreatePlanAsync(request, "corr-1", CancellationToken.None);

        _created!.Meters[0].IncludedPerSeat.Should().BeTrue();
    }

    [Fact]
    public async Task A_stored_user_wise_plan_cannot_be_edited_to_a_per_seat_meter()
    {
        var stored = StoredPlan();
        stored.SubscriberScope = SubscriberScope.User;
        StorePlan(stored);
        var edited = EditedPlan();
        edited.QuantityItems = [new PlanQuantityItemRequest { ItemKey = "seat", UnitLabel = "seat", CountsMembers = true }];
        edited.Meters = [new PlanMeterRequest
        {
            MeterKey = "screening",
            DisplayName = "Screenings",
            UnitLabel = "screening",
            IncludedQuantity = 500,
            ThresholdPercents = [80, 100],
            IncludedPerSeat = true
        }];

        var result = await Service().UpdatePlanAsync("plan-1", edited, "corr-1", CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("subscription_per_seat_meter_user_plan_invalid");
        _catalogue.Verify(
            repository => repository.TryUpdatePlanAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<Plan>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task A_carry_forward_cap_is_persisted()
    {
        var request = NewPlan();
        request.Meters[0].ResetPolicy = MeterResetPolicy.CarryForward;
        request.Meters[0].CarryForwardCap = 250;

        await Service().CreatePlanAsync(request, "corr-1", CancellationToken.None);

        _created!.Meters[0].CarryForwardCap.Should().Be(250);
    }

    /// <summary>A meter nobody opted in stores zero, which is whole units only.</summary>
    [Fact]
    public async Task A_meter_that_declares_no_scale_is_stored_as_whole_units()
    {
        await Service().CreatePlanAsync(NewPlan(), "corr-1", CancellationToken.None);

        _created!.Meters[0].QuantityScale.Should().Be(0);
    }

    private static CreatePlanRequest NewPlan() => new()
    {
        Code = "professional",
        DisplayName = "Professional",
        QuantityItems =
        [
            new PlanQuantityItemRequest { ItemKey = "seat", UnitLabel = "seat" }
        ],
        Meters =
        [
            new PlanMeterRequest
            {
                MeterKey = "screening",
                DisplayName = "Screenings",
                UnitLabel = "screening",
                IncludedQuantity = 500,
                ThresholdPercents = [80, 100]
            }
        ],
        Entitlements =
        [
            new PlanEntitlementRequest
            {
                Key = "pep_screening",
                LimitKind = EntitlementLimitKind.Count,
                Limit = 500,
                MeterKey = "screening"
            }
        ]
    };
}
