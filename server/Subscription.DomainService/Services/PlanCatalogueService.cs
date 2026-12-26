using System.Globalization;
﻿using FluentValidation;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using Payment.DomainService.Enums;
using Payment.DomainService.Utilities;
using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Requests;
using Subscription.DomainService.Responses;
using Subscription.DomainService.Scheduling;
using Subscription.DomainService.Validators;

namespace Subscription.DomainService.Services;

/// <summary>
/// Authoring and reading what a tenant sells.
/// </summary>
public sealed class PlanCatalogueService : IPlanCatalogueService
{
    private readonly ISubscriptionCatalogueRepository _catalogue;
    private readonly ISubscriptionRepository _subscriptions;
    private readonly ISubscriptionContextResolver _contextResolver;
    private readonly IValidator<CreatePlanRequest> _planValidator;
    private readonly IValidator<UpdatePlanRequest> _planUpdateValidator;
    private readonly IValidator<CreatePriceRequest> _priceValidator;
    private readonly IPlanResponseMapper _mapper;
    private readonly ISubscriptionAuditTrail _auditTrail;
    private readonly ILogger<PlanCatalogueService> _logger;
    private readonly ExistingSubscriberPriceTerms _existingSubscribers;

    public PlanCatalogueService(
        ISubscriptionCatalogueRepository catalogue,
        ISubscriptionRepository subscriptions,
        ISubscriptionContextResolver contextResolver,
        IValidator<CreatePlanRequest> planValidator,
        IValidator<UpdatePlanRequest> planUpdateValidator,
        IValidator<CreatePriceRequest> priceValidator,
        IPlanResponseMapper mapper,
        ISubscriptionAuditTrail auditTrail,
        ILogger<PlanCatalogueService> logger,
        ExistingSubscriberPriceTerms existingSubscribers,
        IMeterCatalogueService? meterCatalogue = null,
        ISubscriptionAuditRepository? auditEvents = null,
        ISubscriptionWorkScheduler? scheduler = null,
        // Pushes "included per seat" inline on a host without the work queue (spec 013).
        ExistingSubscriberIncludedPerSeat? includedPerSeat = null)
    {
        _scheduler = scheduler;
        _includedPerSeat = includedPerSeat;
        _auditEvents = auditEvents;
        _existingSubscribers = existingSubscribers;
        _meterCatalogue = meterCatalogue;
        _catalogue = catalogue;
        _subscriptions = subscriptions;
        _contextResolver = contextResolver;
        _planValidator = planValidator;
        _planUpdateValidator = planUpdateValidator;
        _priceValidator = priceValidator;
        _mapper = mapper;
        _auditTrail = auditTrail;
        _logger = logger;
    }

    /// <summary>Optional so hosts and tests without a catalogue still author plans; see spec 005.</summary>
    private readonly IMeterCatalogueService? _meterCatalogue;

    /// <summary>Optional: absent, a plan's history reads back empty rather than failing.</summary>
    private readonly ISubscriptionAuditRepository? _auditEvents;

    /// <summary>Optional: absent (tests, hosts without a worker), overage rates are pushed inline.</summary>
    private readonly ISubscriptionWorkScheduler? _scheduler;
    private readonly ExistingSubscriberIncludedPerSeat? _includedPerSeat;

    public async Task<SubscriptionOperationResult<PlanResponse>> CreatePlanAsync(
        CreatePlanRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var invalid = await SubscriptionValidation.CheckAsync<CreatePlanRequest, PlanResponse>(
            _planValidator,
            request,
            "subscription_plan_invalid",
            "The plan is invalid.",
            correlationId,
            cancellationToken);

        if (invalid is not null)
        {
            return invalid;
        }

        var context = resolution.Context!;
        var plan = BuildPlan(request, context.TenantId);

        plan.Code = request.Code;
        plan.SubscriberScope = request.SubscriberScope;
        // Null is the tenant-wide catalogue scope and must remain null. For an organization-scoped
        // plan, persist the resolver's answer rather than the caller's request: only the console may
        // name another organization, while every other caller is kept in the organization carried
        // by its authenticated context. Using the raw request here would let an untrusted caller
        // write a plan into somebody else's catalogue.
        plan.OrganizationId = string.IsNullOrWhiteSpace(request.OrganizationId)
            ? null
            : context.OrganizationId;

        string? predecessorDisplayName = null;

        if (!string.IsNullOrWhiteSpace(request.PredecessorPlanId))
        {
            var predecessor = await _catalogue.GetPlanAsync(
                context.TenantId,
                request.PredecessorPlanId,
                cancellationToken);

            // Checked once, here, so a stray or foreign id can never be stored — this is the
            // only validation the link ever gets. Not found and not visible are reported the
            // same way, for the same reason a plan lookup is elsewhere in this file: an
            // organization boundary must not be discoverable through what error comes back.
            if (predecessor is null || !IsVisibleTo(predecessor, context.OrganizationId))
            {
                return SubscriptionOperationResult<PlanResponse>.Failure(
                    PaymentFailureKind.Validation,
                    "subscription_plan_predecessor_not_found",
                    "The plan named as a predecessor does not exist, or is not visible here.",
                    correlationId);
            }

            plan.PredecessorPlanId = predecessor.ItemId;
            predecessorDisplayName = predecessor.DisplayName;
        }

        if (!await _catalogue.TryCreatePlanAsync(plan, cancellationToken))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_plan_exists",
                "A plan with this code already exists at this scope.",
                correlationId);
        }

        _logger.LogInformation(
            "Subscription plan created TenantId={TenantId} PlanHash={PlanHash} Code={Code} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(plan.ItemId),
            PaymentLogValue.Label(plan.Code),
            correlationId);

        await RecordCatalogueChangeAsync(
            context, plan, "PlanCreate", correlationId, cancellationToken,
            detail: $"Plan {plan.Code} created");

        // A meter authored inside a plan joins the catalogue, so a later plan or a credit offer
        // can pick it (spec 005). After the save: the plan is the product, the catalogue follows it.
        if (_meterCatalogue is not null)
        {
            await _meterCatalogue.EnsureEntriesAsync(
                context.TenantId, plan.OrganizationId, plan.Meters, cancellationToken);
        }

        return SubscriptionOperationResult<PlanResponse>.Success(
            _mapper.ToResponse(plan, [], predecessorDisplayName: predecessorDisplayName),
            correlationId);
    }

    public async Task<SubscriptionOperationResult<PlanResponse>> UpdatePlanAsync(
        string planId,
        UpdatePlanRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var invalid = await SubscriptionValidation.CheckAsync<UpdatePlanRequest, PlanResponse>(
            _planUpdateValidator,
            request,
            "subscription_plan_invalid",
            "The plan is invalid.",
            correlationId,
            cancellationToken);

        if (invalid is not null)
        {
            return invalid;
        }

        var context = resolution.Context!;
        var plan = await _catalogue.GetPlanAsync(
            context.TenantId,
            planId,
            cancellationToken);

        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return NotFound(correlationId);
        }

        var archivedRefusal = RefuseIfArchived(plan, correlationId);

        if (archivedRefusal is not null)
        {
            return archivedRefusal;
        }

        if (plan.SubscriberScope == SubscriberScope.User &&
            request.Meters.Any(meter => meter.IncludedPerSeat))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Validation,
                CreatePlanRequestValidator.UserPlanPerSeatCode,
                CreatePlanRequestValidator.UserPlanPerSeatMessage,
                correlationId);
        }

        // Allowed with subscribers on it. Each of them bills from the snapshot copied at signup, so
        // this edit becomes the next version for whoever subscribes next and reaches nobody
        // already on the plan. The version being replaced is kept first, read-only.

        // The plan's own identity survives: only what it sells is rewritten. Code and
        // organization come from the stored plan rather than the request, which cannot name them.
        var edited = BuildPlan(request, context.TenantId);
        edited.Code = plan.Code;
        edited.OrganizationId = plan.OrganizationId;
        edited.SubscriberScope = plan.SubscriberScope;

        await _catalogue.RecordPlanVersionAsync(plan, DateTime.UtcNow, cancellationToken);

        // Guarded by the version just read: a second edit landing in between moves it on, and
        // this one is refused rather than overwriting what it never saw.
        if (!await _catalogue.TryUpdatePlanAsync(
                context.TenantId,
                plan.ItemId,
                plan.Version,
                edited,
                cancellationToken))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_plan_changed",
                "This plan changed while you were editing it. Reload it and apply your changes " +
                "again.",
                correlationId);
        }

        _logger.LogInformation(
            "Subscription plan updated TenantId={TenantId} PlanHash={PlanHash} Code={Code} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(plan.ItemId),
            PaymentLogValue.Label(plan.Code),
            correlationId);

        await RecordCatalogueChangeAsync(
            context, plan, "PlanUpdate", correlationId, cancellationToken,
            detail: $"Plan {plan.Code} edited");

        await AdoptNewCreditTermsAsync(context.TenantId, plan.ItemId, edited, correlationId, cancellationToken);

        await RecordCreditTermsChangesAsync(
            context, plan, edited, request.ApplyCreditTermsToExistingSubscribers, correlationId, cancellationToken);

        await RecordIncludedPerSeatChangesAsync(
            context, plan, edited, request.ApplyIncludedPerSeatToExistingSubscribers, correlationId, cancellationToken);

        if (_meterCatalogue is not null)
        {
            await _meterCatalogue.EnsureEntriesAsync(
                context.TenantId, edited.OrganizationId, edited.Meters, cancellationToken);
        }

        return await GetPlanAsync(
            plan.ItemId,
            context.OrganizationId,
            correlationId,
            cancellationToken);
    }

    public async Task<SubscriptionOperationResult<PlanResponse>> ArchivePlanAsync(
        string planId,
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            organizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var context = resolution.Context!;
        var plan = await _catalogue.GetPlanAsync(
            context.TenantId,
            planId,
            cancellationToken);

        // Invisible and absent answer identically. An organization must not be able to learn that
        // another organization holds a plan by the difference between two error messages.
        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            await RecordArchiveAsync(
                context, planId, code: null, outcome: "NotFound", from: null, correlationId,
                cancellationToken);

            return NotFound(correlationId);
        }

        // Already done. Reported as success without a second write, so a retried request — a
        // double-clicked button, a client that did not see the first response — converges instead
        // of failing on work that has already happened.
        if (plan.Status == CatalogueStatus.Archived)
        {
            await RecordArchiveAsync(
                context, plan.ItemId, plan.Code, outcome: "AlreadyArchived",
                from: CatalogueStatus.Archived.ToString(), correlationId, cancellationToken);

            return await GetPlanAsync(
                plan.ItemId,
                context.OrganizationId,
                correlationId,
                cancellationToken);
        }

        // A draft was never on a menu, so there is nothing to take off one, and archiving is
        // permanent: it would strand the plan in a state it could never be sold from. Answered as
        // not found because that is what a draft is to every catalogue view.
        if (plan.Status != CatalogueStatus.Active)
        {
            await RecordArchiveAsync(
                context, plan.ItemId, plan.Code, outcome: "NotFound",
                from: plan.Status.ToString(), correlationId, cancellationToken);

            return NotFound(correlationId);
        }

        // Archiving moves the version on like any other write, so the active version it ends is
        // kept too; otherwise the history would skip a number with nothing to say why.
        await _catalogue.RecordPlanVersionAsync(plan, DateTime.UtcNow, cancellationToken);

        if (!await _catalogue.TryArchivePlanAsync(
                context.TenantId,
                plan.ItemId,
                plan.Version,
                DateTime.UtcNow,
                cancellationToken))
        {
            // The write was refused, and three different things cause that: somebody else archived
            // it, an unrelated edit moved the version on, or it is gone. Re-read to find out which,
            // because they need different answers and the write result cannot tell them apart.
            var current = await _catalogue.GetPlanAsync(
                context.TenantId,
                plan.ItemId,
                cancellationToken);

            if (current is null || !IsVisibleTo(current, context.OrganizationId))
            {
                await RecordArchiveAsync(
                    context, plan.ItemId, plan.Code, outcome: "NotFound",
                    from: plan.Status.ToString(), correlationId, cancellationToken);

                return NotFound(correlationId);
            }

            // Two archive requests raced and the other one won. Both callers wanted the same
            // end state and it is the state the plan is now in, so both are told it succeeded.
            if (current.Status == CatalogueStatus.Archived)
            {
                await RecordArchiveAsync(
                    context, plan.ItemId, plan.Code, outcome: "AlreadyArchived",
                    from: plan.Status.ToString(), correlationId, cancellationToken);

                return await GetPlanAsync(
                    plan.ItemId,
                    context.OrganizationId,
                    correlationId,
                    cancellationToken);
            }

            await RecordArchiveAsync(
                context, plan.ItemId, plan.Code, outcome: "Conflict",
                from: plan.Status.ToString(), correlationId, cancellationToken);

            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_plan_changed",
                "This plan changed while you were archiving it. Reload it and try again.",
                correlationId);
        }

        await RecordArchiveAsync(
            context, plan.ItemId, plan.Code, outcome: "Changed",
            from: CatalogueStatus.Active.ToString(), correlationId, cancellationToken);

        _logger.LogInformation(
            "Subscription plan archived TenantId={TenantId} OrganizationHash={OrganizationHash} " +
            "PlanHash={PlanHash} Code={Code} Actor={Actor} Outcome={Outcome} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(context.OrganizationId),
            PaymentLogValue.Hash(plan.ItemId),
            PaymentLogValue.Label(plan.Code),
            PaymentLogValue.Hash(context.ActorId),
            "Changed",
            correlationId);

        return await GetPlanAsync(
            plan.ItemId,
            context.OrganizationId,
            correlationId,
            cancellationToken);
    }

    /// <summary>
    /// Records one archive attempt, whatever came of it.
    /// </summary>
    /// <remarks>
    /// Every outcome is written, including the ones that changed nothing. A refused or repeated
    /// attempt is exactly what somebody reading the trail later needs to see: it is the difference
    /// between a plan that was archived once and a client that has been retrying against a plan it
    /// cannot see.
    /// <para>
    /// The aggregate fields carry the plan rather than <c>SubscriptionId</c>, which stays null.
    /// Archiving a plan is the first audited decision with no subscription in it, and the
    /// subscribers holding a snapshot of that plan are precisely the ones it does not touch.
    /// </para>
    /// <para>
    /// Never allowed to fail the operation it describes. An audit write that throws must not turn
    /// a plan that really was archived into an error the caller retries, so the failure is logged
    /// and swallowed — the log line beside it carries the same facts.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Records a catalogue edit against the plan it belongs to, so one plan's history
    /// (<see cref="GetPlanAuditAsync"/>) covers its prices and meters too.
    /// </summary>
    /// <remarks>
    /// After the write, and only for one that landed. The audit trail never fails the edit it
    /// describes: a failed write is logged as <c>SUBSCRIPTION_AUDIT_WRITE_FAILED</c> and swallowed.
    /// </remarks>
    private Task RecordCatalogueChangeAsync(
        SubscriptionContext context,
        Plan plan,
        string operation,
        string correlationId,
        CancellationToken cancellationToken,
        string? priceId = null,
        long? amountMinor = null,
        string? currencyCode = null,
        string? detail = null) =>
        _auditTrail.RecordAsync(
            new SubscriptionAuditEvent
            {
                TenantId = context.TenantId,
                OrganizationId = context.OrganizationId,
                AggregateType = PlanAggregateType,
                AggregateId = plan.ItemId,
                AggregateCode = plan.Code,
                OperationId = correlationId,
                CorrelationId = correlationId,
                Operation = operation,
                Stage = "Catalogue",
                Outcome = "Changed",
                Source = "Api",
                ActorId = context.ActorId,
                UserId = context.UserId,
                TargetPriceId = priceId,
                AmountMinor = amountMinor,
                CurrencyCode = currencyCode,
                Detail = detail,
                OccurredAtUtc = DateTime.UtcNow
            },
            cancellationToken);

    private const string PlanAggregateType = "Plan";

    private static string ExtendedNote(bool applyToExistingSubscribers) =>
        applyToExistingSubscribers ? "; extended to existing subscribers" : string.Empty;

    internal static string Percent(int? basisPoints) =>
        string.Create(CultureInfo.InvariantCulture, $"{(basisPoints ?? 0) / 100m:0.##}%");

    internal static string DescribeTax(int? basisPoints, TaxMode? mode) =>
        basisPoints > 0 ? $"{Percent(basisPoints)} {mode ?? TaxMode.Exclusive}" : "none";

    /// <summary>Minor units, so the record never depends on a currency being resolvable.</summary>
    internal static string DescribeAmount(long amountMinor, string currencyCode) =>
        string.Create(CultureInfo.InvariantCulture, $"{amountMinor} {currencyCode} (minor units)");

    /// <summary><c>CHF 200; EUR 150/90</c>: each currency's per-unit bands, in minor units.</summary>
    private static string DescribeRates(List<MeterRateTable>? tables) =>
        tables is null or { Count: 0 }
            ? "none"
            : string.Join("; ", tables.Select(table =>
                $"{table.CurrencyCode} {string.Join("/", table.Tiers.Select(tier => tier.UnitAmountMinor))}"));

    private async Task RecordArchiveAsync(
        SubscriptionContext context,
        string planId,
        string? code,
        string outcome,
        string? from,
        string correlationId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _auditTrail.RecordAsync(
                new SubscriptionAuditEvent
                {
                    TenantId = context.TenantId,
                    OrganizationId = context.OrganizationId,
                    AggregateType = PlanAggregateType,
                    AggregateId = planId,
                    AggregateCode = code,
                    OperationId = correlationId,
                    CorrelationId = correlationId,
                    Operation = "PlanArchive",
                    Stage = "Catalogue",
                    Outcome = outcome,
                    Source = "Api",
                    ActorId = context.ActorId,
                    UserId = context.UserId,
                    FromStatus = from,
                    ToStatus = outcome is "Changed" or "AlreadyArchived"
                        ? CatalogueStatus.Archived.ToString()
                        : null,
                    OccurredAtUtc = DateTime.UtcNow
                },
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(
                exception,
                "Subscription plan archive audit write failed TenantId={TenantId} " +
                "PlanHash={PlanHash} Outcome={Outcome} CorrelationId={CorrelationId}",
                PaymentLogValue.Id(context.TenantId),
                PaymentLogValue.Hash(planId),
                outcome,
                correlationId);
        }
    }

    public async Task<SubscriptionOperationResult<PlanResponse>> CreatePriceAsync(
        CreatePriceRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var priceInvalid = await SubscriptionValidation.CheckAsync<CreatePriceRequest, PlanResponse>(
            _priceValidator,
            request,
            "subscription_price_invalid",
            "The price is invalid.",
            correlationId,
            cancellationToken);

        if (priceInvalid is not null)
        {
            return priceInvalid;
        }

        var context = resolution.Context!;
        var plan = await _catalogue.GetPlanAsync(
            context.TenantId,
            request.PlanId,
            cancellationToken);

        // Visibility is checked here as it is on a read: the lookup above is keyed only by
        // tenant and plan, so without this any caller in the tenant could put a price on
        // another organization's plan.
        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return NotFound(correlationId);
        }

        var archivedRefusal = RefuseIfArchived(plan, correlationId);

        if (archivedRefusal is not null)
        {
            return archivedRefusal;
        }

        if (!QuantityItemExists(plan, request.QuantityItemKey))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Validation,
                "subscription_quantity_item_unknown",
                "The price charges for a quantity item the plan does not define.",
                correlationId);
        }

        var stubBasis = await ResolveStubBasisAsync(
            request, plan, context, correlationId, cancellationToken);

        if (!stubBasis.IsSuccess)
        {
            return stubBasis.ToFailure<PlanResponse>();
        }

        var stubBasePrice = stubBasis.Value;

        var price = new Price
        {
            TenantId = context.TenantId,
            PlanId = plan.ItemId,
            CurrencyCode = request.CurrencyCode.ToUpperInvariant(),
            // Authored, never derived. The linked monthly price prices the opening stub; what a
            // year costs is a separate commercial decision, and an annual plan is usually not
            // twelve monthly ones.
            UnitAmountMinor = request.UnitAmountMinor,
            Interval = request.Interval,
            IntervalCount = request.IntervalCount,
            BillingAlignment = request.BillingAlignment,
            DisplayPriceNote = request.DisplayPriceNote,
            QuantityItemKey = request.QuantityItemKey,
            TaxRateBasisPoints = request.TaxRateBasisPoints,
            TaxMode = request.TaxMode,
            AutomaticDiscountBasisPoints = request.AutomaticDiscountBasisPoints > 0
                ? request.AutomaticDiscountBasisPoints
                : null,
            QuantityDiscountCombination = request.AutomaticDiscountBasisPoints > 0
                ? request.QuantityDiscountCombination
                    ?? AutomaticDiscountCombination.BestDiscount
                : null,
            CalendarStubBasePriceId = stubBasePrice?.ItemId,
            // Copied, not referenced. Repricing or retiring the monthly price afterwards must not
            // change what this annual price is derived from, nor what a stub already sold on it
            // costs.
            CalendarStubBaseUnitAmountMinor = stubBasePrice?.UnitAmountMinor,
            CalendarAnnualChargeTiming = stubBasePrice is null
                ? CalendarAnnualChargeTiming.AtBoundary
                : request.CalendarAnnualChargeTiming ?? CalendarAnnualChargeTiming.AtBoundary,
            MaxPrepaidPeriods = request.MaxPrepaidPeriods > 1 ? request.MaxPrepaidPeriods : null,
            Status = CatalogueStatus.Active
        };

        if (!await _catalogue.TryCreatePriceAsync(price, cancellationToken))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_price_exists",
                "A price with these terms already exists for this plan.",
                correlationId);
        }

        _logger.LogInformation(
            "Subscription price created TenantId={TenantId} PlanHash={PlanHash} Currency={Currency} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(plan.ItemId),
            PaymentLogValue.Label(price.CurrencyCode),
            correlationId);

        await RecordCatalogueChangeAsync(
            context, plan, "PriceCreate", correlationId, cancellationToken,
            priceId: price.ItemId, amountMinor: price.UnitAmountMinor, currencyCode: price.CurrencyCode,
            detail: $"Price created: {DescribeAmount(price.UnitAmountMinor, price.CurrencyCode)} " +
                $"every {price.IntervalCount} {price.Interval}");

        // The resolved organization, which is the plan's own once the request named it. Reading
        // back under the caller's unresolved scope reported the plan as missing — after the
        // price had already been committed, so the caller saw a failure for work that landed.
        return await GetPlanAsync(
            plan.ItemId,
            context.OrganizationId,
            correlationId,
            cancellationToken);
    }

    /// <summary>
    /// Finds and vets the monthly price a calendar-aligned yearly price is charged from.
    /// </summary>
    /// <remarks>
    /// Every check here exists because the stub is charged from this price's amount while the annual
    /// period is charged from the yearly price's own. A link to something on another plan, in
    /// another currency, or charging for a different quantity item would produce two figures a
    /// subscriber could not reconcile, and would only be discovered on an invoice.
    /// <para>
    /// Returns null, successfully, for every price that does not need one. The validator has
    /// already refused a link on a price that may not carry one.
    /// </para>
    /// </remarks>
    private async Task<SubscriptionOperationResult<Price?>> ResolveStubBasisAsync(
        CreatePriceRequest request,
        Plan plan,
        SubscriptionContext context,
        string correlationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.CalendarStubBasePriceId))
        {
            return SubscriptionOperationResult<Price?>.Success(null, correlationId);
        }

        var basis = await _catalogue.GetPriceAsync(
            context.TenantId,
            request.CalendarStubBasePriceId,
            cancellationToken);

        SubscriptionOperationResult<Price?> Invalid(string message) =>
            SubscriptionOperationResult<Price?>.Failure(
                PaymentFailureKind.Validation,
                "subscription_calendar_stub_base_price_invalid",
                message,
                correlationId);

        if (basis is null ||
            !string.Equals(basis.PlanId, plan.ItemId, StringComparison.Ordinal))
        {
            return Invalid("The monthly price does not exist on this plan.");
        }

        if (basis.Status != CatalogueStatus.Active)
        {
            return Invalid("The monthly price is retired and cannot be charged from.");
        }

        if (basis.Interval != BillingInterval.Month || basis.IntervalCount != 1)
        {
            return Invalid("An annual price can only be charged from a price billed every month.");
        }

        if (!string.Equals(
                basis.CurrencyCode,
                request.CurrencyCode.ToUpperInvariant(),
                StringComparison.Ordinal))
        {
            return Invalid(
                "The monthly price is in another currency, and a subscription is billed in one.");
        }

        if (!string.Equals(
                basis.QuantityItemKey ?? string.Empty,
                request.QuantityItemKey ?? string.Empty,
                StringComparison.Ordinal))
        {
            return Invalid(
                "The monthly price charges for a different quantity item, so the two would " +
                "multiply by different things.");
        }

        // Tax has to agree in both rate and reading. A stub quoted inclusive and an annual period
        // quoted exclusive are two different prices to the customer for one subscription.
        if (basis.TaxRateBasisPoints != request.TaxRateBasisPoints ||
            (basis.TaxRateBasisPoints > 0 &&
             (basis.TaxMode ?? TaxMode.Exclusive) != (request.TaxMode ?? TaxMode.Exclusive)))
        {
            return Invalid("The monthly price is taxed differently from this one.");
        }

        return SubscriptionOperationResult<Price?>.Success(basis, correlationId);
    }

    public async Task<SubscriptionOperationResult<PlanResponse>> ArchivePriceAsync(
        string priceId,
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            organizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var context = resolution.Context!;
        var price = await _catalogue.GetPriceAsync(
            context.TenantId,
            priceId,
            cancellationToken);

        if (price is null)
        {
            return NotFound(correlationId);
        }

        var plan = await _catalogue.GetPlanAsync(
            context.TenantId,
            price.PlanId,
            cancellationToken);

        // The same visibility check creating a price makes, and for the same reason: the price
        // lookup above is keyed only by tenant, so without this any caller in the tenant could
        // retire a price on another organization's plan.
        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return NotFound(correlationId);
        }

        var archivedRefusal = RefuseIfArchived(plan, correlationId);

        if (archivedRefusal is not null)
        {
            return archivedRefusal;
        }

        if (!await _catalogue.TryArchivePriceAsync(
                context.TenantId,
                priceId,
                DateTime.UtcNow,
                cancellationToken))
        {
            // Already archived, or never active. Reported rather than treated as success, so a
            // second click does not read as having retired something a moment ago.
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_price_not_active",
                "This price is not on the menu, so it cannot be taken off it.",
                correlationId);
        }

        _logger.LogInformation(
            "Subscription price archived TenantId={TenantId} PlanHash={PlanHash} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(plan.ItemId),
            correlationId);

        await RecordCatalogueChangeAsync(
            context, plan, "PriceArchive", correlationId, cancellationToken,
            priceId: priceId, amountMinor: price.UnitAmountMinor, currencyCode: price.CurrencyCode,
            detail: $"Price archived: {DescribeAmount(price.UnitAmountMinor, price.CurrencyCode)}");

        return await GetPlanAsync(
            plan.ItemId,
            context.OrganizationId,
            correlationId,
            cancellationToken);
    }

    public async Task<SubscriptionOperationResult<PlanResponse>> UpdatePriceDiscountAsync(
        string priceId,
        UpdatePriceDiscountRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.AutomaticDiscountBasisPoints is < 0 or > 10_000 ||
            request.QuantityDiscountCombination is { } combination &&
            !Enum.IsDefined(combination))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Validation,
                "subscription_price_discount_invalid",
                "An automatic discount must be between 0% and 100%, "
                    + "and combine with a volume band in a way this module knows.",
                correlationId);
        }

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken);
        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var context = resolution.Context!;
        var price = await _catalogue.GetPriceAsync(context.TenantId, priceId, cancellationToken);
        if (price is null)
        {
            return NotFound(correlationId);
        }

        var plan = await _catalogue.GetPlanAsync(context.TenantId, price.PlanId, cancellationToken);
        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return NotFound(correlationId);
        }

        var archivedRefusal = RefuseIfArchived(plan, correlationId);

        if (archivedRefusal is not null)
        {
            return archivedRefusal;
        }

        // Zero and null are the same instruction — no automatic discount — and are stored the same
        // way, so a cleared discount reads back as absent rather than as a discount of nothing.
        var basisPoints = request.AutomaticDiscountBasisPoints > 0
            ? request.AutomaticDiscountBasisPoints
            : null;

        if (!await _catalogue.TryUpdatePriceAutomaticDiscountAsync(
                context.TenantId,
                priceId,
                price.Version,
                basisPoints,
                basisPoints > 0
                    ? request.QuantityDiscountCombination
                        ?? AutomaticDiscountCombination.BestDiscount
                    : null,
                DateTime.UtcNow,
                cancellationToken))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_price_discount_conflict",
                "The price changed while its automatic discount was being saved.",
                correlationId);
        }

        _logger.LogInformation(
            "Subscription price automatic discount updated TenantId={TenantId} "
                + "PriceHash={PriceHash} BasisPoints={BasisPoints} Combination={Combination} "
                + "CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(priceId),
            basisPoints ?? 0,
            PaymentLogValue.Label(
                (basisPoints > 0
                    ? request.QuantityDiscountCombination
                        ?? AutomaticDiscountCombination.BestDiscount
                    : AutomaticDiscountCombination.BestDiscount).ToString()),
            correlationId);

        await RecordCatalogueChangeAsync(
            context, plan, "PriceDiscountUpdate", correlationId, cancellationToken,
            priceId: priceId, currencyCode: price.CurrencyCode,
            detail: $"Automatic discount {Percent(price.AutomaticDiscountBasisPoints)} → {Percent(basisPoints)}" +
                ExtendedNote(request.ApplyToExistingSubscribers));

        if (request.ApplyToExistingSubscribers)
        {
            var combinationToStore = basisPoints > 0
                ? request.QuantityDiscountCombination ?? AutomaticDiscountCombination.BestDiscount
                : (AutomaticDiscountCombination?)null;

            // After the catalogue write, so a refused edit is never announced to anybody. A run
            // that fails part-way leaves the catalogue edited and some subscribers untold, which
            // the operator repairs by saving the same edit again.
            await _existingSubscribers.ExtendAsync(
                context.TenantId,
                priceId,
                terms => new PriceTerms
                {
                    UnitAmountMinor = terms.UnitAmountMinor,
                    AutomaticDiscountBasisPoints = basisPoints,
                    QuantityDiscountCombination = combinationToStore,
                    TaxRateBasisPoints = terms.TaxRateBasisPoints,
                    TaxMode = terms.TaxMode
                },
                context.ActorName,
                context.ActorId,
                context.UserId,
                correlationId,
                cancellationToken);
        }

        return await GetPlanAsync(
            plan.ItemId,
            context.OrganizationId,
            correlationId,
            cancellationToken);
    }

    public async Task<SubscriptionOperationResult<PlanResponse>> UpdatePriceTaxAsync(
        string priceId,
        UpdatePriceTaxRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TaxRateBasisPoints is < 0 or > 10_000 ||
            request.TaxRateBasisPoints > 0 && request.TaxMode is null ||
            request.TaxMode is { } mode && !Enum.IsDefined(mode))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Validation,
                "subscription_price_tax_invalid",
                "Tax must be between 0% and 100%, with an inclusive or exclusive mode.",
                correlationId);
        }

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken);
        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var context = resolution.Context!;
        var price = await _catalogue.GetPriceAsync(context.TenantId, priceId, cancellationToken);
        if (price is null)
        {
            return NotFound(correlationId);
        }

        var plan = await _catalogue.GetPlanAsync(context.TenantId, price.PlanId, cancellationToken);
        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return NotFound(correlationId);
        }

        var archivedRefusal = RefuseIfArchived(plan, correlationId);

        if (archivedRefusal is not null)
        {
            return archivedRefusal;
        }

        var rate = request.TaxRateBasisPoints > 0 ? request.TaxRateBasisPoints : null;
        var modeToStore = rate > 0 ? request.TaxMode : null;
        if (!await _catalogue.TryUpdatePriceTaxAsync(
                context.TenantId,
                priceId,
                price.Version,
                rate,
                modeToStore,
                DateTime.UtcNow,
                cancellationToken))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_price_tax_conflict",
                "The price changed while its tax configuration was being saved.",
                correlationId);
        }

        await RecordCatalogueChangeAsync(
            context, plan, "PriceTaxUpdate", correlationId, cancellationToken,
            priceId: priceId, currencyCode: price.CurrencyCode,
            detail: $"Tax {DescribeTax(price.TaxRateBasisPoints, price.TaxMode)} → {DescribeTax(rate, modeToStore)}" +
                ExtendedNote(request.ApplyToExistingSubscribers));

        if (request.ApplyToExistingSubscribers)
        {
            // See the discount edit above for why this follows the catalogue write.
            await _existingSubscribers.ExtendAsync(
                context.TenantId,
                priceId,
                terms => new PriceTerms
                {
                    UnitAmountMinor = terms.UnitAmountMinor,
                    AutomaticDiscountBasisPoints = terms.AutomaticDiscountBasisPoints,
                    QuantityDiscountCombination = terms.QuantityDiscountCombination,
                    TaxRateBasisPoints = rate,
                    TaxMode = modeToStore
                },
                context.ActorName,
                context.ActorId,
                context.UserId,
                correlationId,
                cancellationToken);
        }

        return await GetPlanAsync(
            plan.ItemId,
            context.OrganizationId,
            correlationId,
            cancellationToken);
    }

    public async Task<SubscriptionOperationResult<PlanResponse>> UpdatePriceAmountAsync(
        string priceId,
        UpdatePriceAmountRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.UnitAmountMinor < 0)
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Validation,
                "subscription_price_amount_invalid",
                "The amount cannot be negative.",
                correlationId);
        }

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken);
        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var context = resolution.Context!;
        var price = await _catalogue.GetPriceAsync(context.TenantId, priceId, cancellationToken);
        if (price is null)
        {
            return NotFound(correlationId);
        }

        var plan = await _catalogue.GetPlanAsync(context.TenantId, price.PlanId, cancellationToken);
        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return NotFound(correlationId);
        }

        var archivedRefusal = RefuseIfArchived(plan, correlationId);

        if (archivedRefusal is not null)
        {
            return archivedRefusal;
        }

        if (!await _catalogue.TryUpdatePriceAmountAsync(
                context.TenantId,
                priceId,
                price.Version,
                request.UnitAmountMinor,
                DateTime.UtcNow,
                cancellationToken))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_price_amount_conflict",
                "The price changed while its amount was being saved.",
                correlationId);
        }

        _logger.LogInformation(
            "Subscription price amount updated TenantId={TenantId} PriceHash={PriceHash} " +
                "CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(priceId),
            correlationId);

        await RecordCatalogueChangeAsync(
            context, plan, "PriceAmountUpdate", correlationId, cancellationToken,
            priceId: priceId, amountMinor: request.UnitAmountMinor, currencyCode: price.CurrencyCode,
            detail: $"Amount {DescribeAmount(price.UnitAmountMinor, price.CurrencyCode)} → " +
                $"{DescribeAmount(request.UnitAmountMinor, price.CurrencyCode)}" +
                ExtendedNote(request.ApplyToExistingSubscribers));

        if (request.ApplyToExistingSubscribers)
        {
            // See the discount edit above for why this follows the catalogue write.
            await _existingSubscribers.ExtendAsync(
                context.TenantId,
                priceId,
                terms => new PriceTerms
                {
                    UnitAmountMinor = request.UnitAmountMinor,
                    AutomaticDiscountBasisPoints = terms.AutomaticDiscountBasisPoints,
                    QuantityDiscountCombination = terms.QuantityDiscountCombination,
                    TaxRateBasisPoints = terms.TaxRateBasisPoints,
                    TaxMode = terms.TaxMode
                },
                context.ActorName,
                context.ActorId,
                context.UserId,
                correlationId,
                cancellationToken);
        }

        return await GetPlanAsync(
            plan.ItemId,
            context.OrganizationId,
            correlationId,
            cancellationToken);
    }

    public async Task<SubscriptionOperationResult<PlanResponse>> UpdatePlanMeterRatesAsync(
        string planId,
        string meterKey,
        UpdatePlanMeterRatesRequest request,
        string correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!PlanDefinitionRequestValidator.HaveWellOrderedTiers(request.RateTables))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Validation,
                "subscription_meter_tiers_invalid",
                "Rate tiers must ascend, and only the last may be unbounded — otherwise a " +
                    "quantity falls into two bands and the bill depends on which is read first.",
                correlationId);
        }

        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            request.OrganizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var context = resolution.Context!;
        var plan = await _catalogue.GetPlanAsync(context.TenantId, planId, cancellationToken);

        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return NotFound(correlationId);
        }

        var archivedRefusal = RefuseIfArchived(plan, correlationId);

        if (archivedRefusal is not null)
        {
            return archivedRefusal;
        }

        if (!plan.Meters.Exists(meter =>
                string.Equals(meter.MeterKey, meterKey, StringComparison.Ordinal)))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.NotFound,
                "subscription_meter_not_found",
                "This plan does not define that meter.",
                correlationId);
        }

        var rateTables = request.RateTables
            .Select(table => new MeterRateTable
            {
                CurrencyCode = table.CurrencyCode.ToUpperInvariant(),
                Tiers = table.Tiers
                    .Select(tier => new MeterTier
                    {
                        UpToQuantity = tier.UpToQuantity,
                        UnitAmountMinor = tier.UnitAmountMinor
                    })
                    .ToList()
            })
            .ToList();

        await _catalogue.RecordPlanVersionAsync(plan, DateTime.UtcNow, cancellationToken);

        if (!await _catalogue.TryUpdatePlanMeterRatesAsync(
                context.TenantId,
                plan.ItemId,
                meterKey,
                plan.Version,
                rateTables,
                DateTime.UtcNow,
                cancellationToken))
        {
            return SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_plan_changed",
                "This plan changed while its overage rates were being saved. Reload it and " +
                    "try again.",
                correlationId);
        }

        _logger.LogInformation(
            "Subscription plan meter rates updated TenantId={TenantId} PlanHash={PlanHash} " +
                "MeterKey={MeterKey} CorrelationId={CorrelationId}",
            PaymentLogValue.Id(context.TenantId),
            PaymentLogValue.Hash(plan.ItemId),
            PaymentLogValue.Label(meterKey),
            correlationId);

        await RecordCatalogueChangeAsync(
            context, plan, "PlanMeterRatesUpdate", correlationId, cancellationToken,
            detail: $"Overage rates for {meterKey}: " +
                $"{DescribeRates(plan.Meters.Find(meter => meter.MeterKey == meterKey)?.RateTables)} → " +
                $"{DescribeRates(rateTables)}" +
                (request.ApplyToExistingSubscribers ? "; applied to existing subscribers now" : string.Empty));

        if (request.ApplyToExistingSubscribers && _scheduler is not null)
        {
            // Queued rather than run here: it writes once per subscriber, and a large plan would
            // time the request out part-way. Scheduled after the catalogue write, so a refused edit
            // reaches nobody; the worker reads the rates back from the catalogue.
            await _scheduler.TryScheduleAsync(
                SubscriptionWorkType.PlanMeterRatesPropagation,
                context.TenantId,
                PlanMeterRatesPropagationWorkHandler.KeyFor(plan.ItemId, correlationId, meterKey),
                DateTime.UtcNow,
                correlationId,
                plan.ItemId,
                plan.OrganizationId,
                cancellationToken);
        }
        else if (request.ApplyToExistingSubscribers)
        {
            await _existingSubscribers.ApplyMeterRatesAsync(
                context.TenantId,
                plan.ItemId,
                meterKey,
                rateTables,
                context.ActorName,
                context.ActorId,
                context.UserId,
                correlationId,
                cancellationToken);
        }

        return await GetPlanAsync(
            plan.ItemId,
            context.OrganizationId,
            correlationId,
            cancellationToken);
    }

    public async Task<SubscriptionOperationResult<IReadOnlyList<PlanResponse>>> ListPlansAsync(
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken,
        PlanCatalogueFilter filter = PlanCatalogueFilter.Active,
        string? familyCode = null)
    {
        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            organizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<IReadOnlyList<PlanResponse>>(correlationId);
        }

        var context = resolution.Context!;
        var plans = await _catalogue.ListPlansAsync(
            context.TenantId,
            context.OrganizationId,
            filter,
            cancellationToken,
            familyCode);

        var responses = new List<PlanResponse>(plans.Count);

        foreach (var plan in plans)
        {
            var prices = await _catalogue.ListPricesAsync(
                context.TenantId,
                plan.ItemId,
                cancellationToken);

            var hasSubscribers = await _subscriptions.AnySubscriberAsync(
                context.TenantId,
                plan.ItemId,
                cancellationToken);

            var predecessorName = await ResolvePredecessorDisplayNameAsync(
                context.TenantId, plan.PredecessorPlanId, cancellationToken);

            // The reverse link is deliberately not resolved here: it would mean one extra
            // lookup per row just to render a list, for a fact each plan's own detail page
            // already reports.
            responses.Add(_mapper.ToResponse(
                plan, prices, hasSubscribers, predecessorDisplayName: predecessorName));
        }

        return SubscriptionOperationResult<IReadOnlyList<PlanResponse>>.Success(
            responses,
            correlationId);
    }

    public async Task<SubscriptionOperationResult<PlanResponse>> GetPlanAsync(
        string planId,
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            organizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<PlanResponse>(correlationId);
        }

        var context = resolution.Context!;
        var plan = await _catalogue.GetPlanAsync(
            context.TenantId,
            planId,
            cancellationToken);

        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return NotFound(correlationId);
        }

        var prices = await _catalogue.ListPricesAsync(
            context.TenantId,
            plan.ItemId,
            cancellationToken);

        var hasSubscribers = await _subscriptions.AnySubscriberAsync(
            context.TenantId,
            plan.ItemId,
            cancellationToken);

        var predecessorName = await ResolvePredecessorDisplayNameAsync(
            context.TenantId, plan.PredecessorPlanId, cancellationToken);

        var successor = await _catalogue.FindSuccessorPlanAsync(
            context.TenantId, plan.ItemId, cancellationToken);

        return SubscriptionOperationResult<PlanResponse>.Success(
            _mapper.ToResponse(
                plan,
                prices,
                hasSubscribers,
                predecessorDisplayName: predecessorName,
                successorPlanId: successor?.ItemId,
                successorDisplayName: successor?.DisplayName),
            correlationId);
    }

    public async Task<SubscriptionOperationResult<IReadOnlyList<SubscriptionAuditEventResponse>>> GetPlanAuditAsync(
        string planId,
        string? organizationId,
        int limit,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            organizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<IReadOnlyList<SubscriptionAuditEventResponse>>(correlationId);
        }

        var context = resolution.Context!;
        var plan = await _catalogue.GetPlanAsync(context.TenantId, planId, cancellationToken);

        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return NotFound(correlationId).ToFailure<IReadOnlyList<SubscriptionAuditEventResponse>>();
        }

        var events = _auditEvents is null
            ? []
            : await _auditEvents.ListForAggregateAsync(
                context.TenantId,
                PlanAggregateType,
                plan.ItemId,
                limit <= 0 ? 100 : limit,
                cancellationToken);

        return SubscriptionOperationResult<IReadOnlyList<SubscriptionAuditEventResponse>>.Success(
            events.Select(SubscriptionAuditEventResponse.From).ToList(),
            correlationId);
    }

    public async Task<SubscriptionOperationResult<IReadOnlyList<PlanVersionResponse>>> ListPlanVersionsAsync(
        string planId,
        string? organizationId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var resolution = await _contextResolver.ResolveAsync(
            correlationId,
            organizationId,
            cancellationToken);

        if (!resolution.IsSuccess)
        {
            return resolution.ToFailure<IReadOnlyList<PlanVersionResponse>>(correlationId);
        }

        var context = resolution.Context!;

        // Visibility is the live plan's: a version is never visible to anyone the plan itself
        // is not, and scope cannot change across versions.
        var plan = await _catalogue.GetPlanAsync(context.TenantId, planId, cancellationToken);

        if (plan is null || !IsVisibleTo(plan, context.OrganizationId))
        {
            return SubscriptionOperationResult<IReadOnlyList<PlanVersionResponse>>.Failure(
                PaymentFailureKind.NotFound,
                "subscription_plan_not_found",
                "The plan does not exist.",
                correlationId);
        }

        var records = await _catalogue.ListPlanVersionsAsync(
            context.TenantId,
            plan.ItemId,
            cancellationToken);

        return SubscriptionOperationResult<IReadOnlyList<PlanVersionResponse>>.Success(
            records
                .Select(record => new PlanVersionResponse
                {
                    Version = record.Version,
                    SupersededAtUtc = record.SupersededAtUtc,
                    Plan = _mapper.ToResponse(record.Plan, [])
                })
                .ToList(),
            correlationId);
    }

    /// <summary>
    /// Looks up a predecessor purely for display. No visibility check: the link was already
    /// validated as visible when it was created, and a predecessor's organization scope cannot
    /// change afterward, so re-checking here would only ever refuse something that was fine.
    /// </summary>
    private async Task<string?> ResolvePredecessorDisplayNameAsync(
        string tenantId, string? predecessorPlanId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(predecessorPlanId))
        {
            return null;
        }

        var predecessor = await _catalogue.GetPlanAsync(
            tenantId, predecessorPlanId, cancellationToken);

        return predecessor?.DisplayName;
    }

    /// <summary>
    /// A plan scoped to another organization reports as missing rather than forbidden, so a
    /// response cannot be used to confirm that an identifier exists somewhere else.
    /// </summary>
    /// <summary>
    /// Offers the plan's purchasable credits to subscribers whose snapshot was taken before the
    /// meter sold any.
    /// </summary>
    /// <remarks>
    /// The one additive exception to "an edit reaches nobody already on the plan": credit terms
    /// change nothing a subscriber already pays, so starting to sell them is an offer to everyone
    /// on the plan, not just the next signup. Only a snapshot with no terms for the meter is
    /// written — see <see cref="ISubscriptionRepository.AdoptMeterTopUpAsync"/> — so a later
    /// change or withdrawal of those terms still reaches new subscribers only, and calling this
    /// on every edit is a no-op once everyone holds a copy.
    /// <para>
    /// Runs after the plan write and outside its compare-and-set, as one idempotent server-side
    /// update per meter. A failure here leaves the catalogue correct and the next edit of the
    /// plan fills whoever was missed, so it is logged rather than failing the edit.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Records each meter whose credit terms the edit changed, and — when asked — pushes every meter's
    /// current credit terms to the subscribers already on the plan.
    /// </summary>
    /// <remarks>
    /// Recording compares against the plan as it stood before the save, so only terms that really
    /// moved are recorded as a change. Pushing does not: when the operator asks, every meter's current
    /// terms are pushed, changed in this save or not. Subscribers fall behind the catalogue whenever
    /// terms were changed without asking — including every change made before this option existed —
    /// and re-saving with the box ticked is how they are brought back in step. Pushing is safe to
    /// repeat: a subscriber whose copy already matches is skipped, with no write and no email. The
    /// push runs on the work queue for the reason overage rates do; a host without one pushes inline.
    /// </remarks>
    private async Task RecordCreditTermsChangesAsync(
        SubscriptionContext context,
        Plan before,
        Plan after,
        bool applyToExistingSubscribers,
        string correlationId,
        CancellationToken cancellationToken)
    {
        foreach (var meter in after.Meters)
        {
            var previous = before.Meters.Find(candidate =>
                string.Equals(candidate.MeterKey, meter.MeterKey, StringComparison.Ordinal))?.TopUp;

            var changed = !MeterTopUpTerms.Same(previous, meter.TopUp);

            if (changed)
            {
                await RecordCatalogueChangeAsync(
                    context, before, "PlanCreditTermsUpdate",
                    correlationId, cancellationToken,
                    detail: $"Credit terms for {meter.MeterKey}: {DescribeCreditTerms(previous)} → " +
                        DescribeCreditTerms(meter.TopUp) +
                        (applyToExistingSubscribers ? "; applied to existing subscribers now" : string.Empty));
            }

            if (!applyToExistingSubscribers)
            {
                continue;
            }

            if (!changed)
            {
                // Not a change, but a decision that can reprice subscribers and email them, so who
                // made it is still recorded.
                await RecordCatalogueChangeAsync(
                    context, before, "PlanCreditTermsReapply",
                    correlationId, cancellationToken,
                    detail: $"Current credit terms for {meter.MeterKey} ({DescribeCreditTerms(meter.TopUp)}) " +
                        "re-applied to existing subscribers");
            }

            if (_scheduler is not null)
            {
                await _scheduler.TryScheduleAsync(
                    SubscriptionWorkType.PlanCreditTermsPropagation,
                    context.TenantId,
                    PlanCreditTermsPropagationWorkHandler.KeyFor(before.ItemId, correlationId, meter.MeterKey),
                    DateTime.UtcNow,
                    correlationId,
                    before.ItemId,
                    before.OrganizationId,
                    cancellationToken);
            }
            else
            {
                await _existingSubscribers.ApplyCreditTermsAsync(
                    context.TenantId,
                    before.ItemId,
                    meter.MeterKey,
                    meter.TopUp,
                    context.ActorName,
                    context.ActorId,
                    context.UserId,
                    correlationId,
                    cancellationToken);
            }
        }
    }

    /// <summary>
    /// Records each meter whose "included per seat" setting the edit changed and, when asked, pushes
    /// every meter's current setting to the subscribers already on the plan (spec 013).
    /// </summary>
    /// <remarks>
    /// The credit terms pattern: compared against the plan before the save for the record, pushed
    /// for every meter when asked so a re-save brings earlier subscribers in step, safe to repeat.
    /// </remarks>
    private async Task RecordIncludedPerSeatChangesAsync(
        SubscriptionContext context,
        Plan before,
        Plan after,
        bool applyToExistingSubscribers,
        string correlationId,
        CancellationToken cancellationToken)
    {
        foreach (var meter in after.Meters)
        {
            var previous = before.Meters.Find(candidate =>
                string.Equals(candidate.MeterKey, meter.MeterKey, StringComparison.Ordinal))?.IncludedPerSeat ?? false;

            if (previous != meter.IncludedPerSeat)
            {
                await RecordCatalogueChangeAsync(
                    context, before, "PlanIncludedPerSeatUpdate",
                    correlationId, cancellationToken,
                    detail: $"Included per seat for {meter.MeterKey}: {(previous ? "on" : "off")} → " +
                        (meter.IncludedPerSeat ? "on" : "off") +
                        (applyToExistingSubscribers ? "; applied to existing subscribers from their next usage window" : string.Empty));
            }

            if (!applyToExistingSubscribers)
            {
                continue;
            }

            if (_scheduler is not null)
            {
                await _scheduler.TryScheduleAsync(
                    SubscriptionWorkType.PlanIncludedPerSeatPropagation,
                    context.TenantId,
                    PlanIncludedPerSeatPropagationWorkHandler.KeyFor(before.ItemId, correlationId, meter.MeterKey),
                    DateTime.UtcNow,
                    correlationId,
                    before.ItemId,
                    before.OrganizationId,
                    cancellationToken);
            }
            else if (_includedPerSeat is not null)
            {
                after.ItemId = before.ItemId;
                after.TenantId = context.TenantId;
                await _includedPerSeat.ApplyAsync(
                    after, meter.MeterKey, context.ActorId, context.UserId, correlationId, cancellationToken);
            }
        }
    }

    /// <summary><c>on sale: CHF 150, EUR 140 (minor units)</c>, <c>paused: …</c>, or <c>not sold</c>.</summary>
    private static string DescribeCreditTerms(MeterTopUpTerms? terms) =>
        terms is null
            ? "not sold"
            : $"{(terms.Enabled ? "on sale" : "paused")}: " +
                string.Join(", ", terms.UnitPrices.Select(price => string.Create(
                    CultureInfo.InvariantCulture, $"{price.CurrencyCode} {price.UnitAmountMinor}"))) +
                " (minor units)";

    private async Task AdoptNewCreditTermsAsync(
        string tenantId,
        string planId,
        Plan edited,
        string correlationId,
        CancellationToken cancellationToken)
    {
        foreach (var meter in edited.Meters.Where(meter => meter.TopUp is not null))
        {
            try
            {
                var adopted = await _subscriptions.AdoptMeterTopUpAsync(
                    tenantId, planId, meter.MeterKey, meter.TopUp!, cancellationToken);

                if (adopted > 0)
                {
                    _logger.LogInformation(
                        "Credit terms adopted by existing subscribers TenantId={TenantId} PlanHash={PlanHash} MeterKey={MeterKey} Count={Count} CorrelationId={CorrelationId}",
                        PaymentLogValue.Id(tenantId),
                        PaymentLogValue.Hash(planId),
                        PaymentLogValue.Label(meter.MeterKey),
                        adopted,
                        correlationId);
                }
            }
            catch (MongoException exception)
            {
                _logger.LogError(
                    exception,
                    "Credit terms could not be offered to existing subscribers TenantId={TenantId} PlanHash={PlanHash} MeterKey={MeterKey} CorrelationId={CorrelationId}",
                    PaymentLogValue.Id(tenantId),
                    PaymentLogValue.Hash(planId),
                    PaymentLogValue.Label(meter.MeterKey),
                    correlationId);
            }
        }
    }

    /// <summary>
    /// Refuses any catalogue change to an archived plan, or null when the plan is still open.
    /// </summary>
    /// <remarks>
    /// One helper rather than the same three lines in five methods, because the set of operations
    /// this closes is the point: a plan that can no longer be sold must not be able to acquire a
    /// new price, a different tax rate or a fresh automatic discount either, since all three exist
    /// only to change what a future subscriber is charged and there will be no future subscriber.
    /// <para>
    /// Deliberately not applied to reading. Archived plans stay fully inspectable — that is what
    /// the Archived filter is for, and a plan somebody is deciding whether to duplicate is one
    /// they need to be able to open.
    /// </para>
    /// <para>
    /// Checked before the has-subscribers refusal in <c>UpdatePlanAsync</c>, and not after it:
    /// "create a new plan and move subscribers to it" is sound advice for a live plan and
    /// misleading for an archived one, where the answer is to duplicate it instead.
    /// </para>
    /// </remarks>
    private static SubscriptionOperationResult<PlanResponse>? RefuseIfArchived(
        Plan plan,
        string correlationId) =>
        plan.Status == CatalogueStatus.Archived
            ? SubscriptionOperationResult<PlanResponse>.Failure(
                PaymentFailureKind.Conflict,
                "subscription_plan_archived",
                "This plan is archived and can no longer be sold or changed.",
                correlationId)
            : null;

    private static bool IsVisibleTo(Plan plan, string organizationId) =>
        plan.OrganizationId is null ||
        string.Equals(plan.OrganizationId, organizationId, StringComparison.Ordinal);

    private static bool QuantityItemExists(Plan plan, string? quantityItemKey) =>
        string.IsNullOrWhiteSpace(quantityItemKey) ||
        plan.QuantityItems.Exists(item =>
            string.Equals(item.ItemKey, quantityItemKey, StringComparison.Ordinal));

    private static SubscriptionOperationResult<PlanResponse> NotFound(string correlationId) =>
        SubscriptionOperationResult<PlanResponse>.Failure(
            PaymentFailureKind.NotFound,
            "subscription_plan_not_found",
            "The plan does not exist.",
            correlationId);

    /// <summary>
    /// The parts of a plan that come from the request. Creating fills in the code and scope
    /// afterwards; editing copies them off the stored plan, which is what keeps an edit from
    /// moving a plan out from under the organization that can see it.
    /// </summary>
    private static Plan BuildPlan(PlanDefinitionRequest request, string tenantId) => new()
    {
        TenantId = tenantId,
        DisplayName = request.DisplayName,
        Description = request.Description,
        FamilyCode = request.FamilyCode,
        FamilyRank = request.FamilyRank,
        UsageInterval = request.UsageInterval,
        UsageIntervalCount = request.UsageIntervalCount,
        QuantityDiscountCombinationPolicy = request.QuantityDiscountCombinationPolicy,
        FeaturesJson = request.FeaturesJson,
        Status = CatalogueStatus.Active,
        TrialDays = request.TrialDays,
        // The validator refuses a request naming both, so exactly one of these two paths ever
        // has anything in it: TrialDays alone (legacy), or Kind/Count alone (current).
        TrialDurationKind = request.TrialDurationKind ?? TrialDurationKind.Days,
        TrialDurationCount = request.TrialDurationCount,
        TrialRequiresPaymentMethod = request.TrialRequiresPaymentMethod,
        OneTrialPerPlan = request.OneTrialPerPlan,
        RequirePaymentMethodUpfront = request.RequirePaymentMethodUpfront,
        QuantityItems = request.QuantityItems
            .Select(item => new PlanQuantityItem
            {
                ItemKey = item.ItemKey,
                UnitLabel = item.UnitLabel,
                CountsMembers = item.CountsMembers,
                MinQuantity = item.MinQuantity,
                MaxQuantity = item.MaxQuantity,
                DefaultQuantity = item.DefaultQuantity,
                TrialMaxQuantity = item.TrialMaxQuantity,
                QuantityDiscountTiers = item.QuantityDiscountTiers
                    .OrderBy(tier => tier.MinimumQuantity)
                    .Select(tier => new QuantityDiscountTier
                    {
                        MinimumQuantity = tier.MinimumQuantity,
                        MaximumQuantity = tier.MaximumQuantity,
                        DiscountBasisPoints = tier.DiscountBasisPoints
                    })
                    .ToList()
            })
            .ToList(),
        Meters = request.Meters
            .Select(meter => new PlanMeter
            {
                MeterKey = meter.MeterKey,
                DisplayName = meter.DisplayName,
                UnitLabel = meter.UnitLabel,
                Aggregation = meter.Aggregation,
                ResetPolicy = meter.ResetPolicy,
                QuantityScale = meter.QuantityScale,
                IncludedQuantity = meter.IncludedQuantity,
                // Was never copied here, so a carry-forward meter's cap was validated as
                // mandatory, reported by three responses as null, and read as "no cap" by
                // MeterAllowance.CarriedIn — the unbounded roll the validator's own message says
                // it prevents. Unrelated to fractional quantities; fixed here because this is the
                // initializer the scale had to be added to.
                CarryForwardCap = meter.CarryForwardCap,
                OverageAllowed = meter.OverageAllowed,
                Unlimited = meter.Unlimited,
                IncludedPerSeat = meter.IncludedPerSeat,
                // Written to the list only. The single legacy fields are left empty, so a plan
                // saved from here on never carries two versions of its pace.
                SubLimits = meter.SubLimits
                    .Select(limit => new PlanMeterSubLimit
                    {
                        Window = limit.Window,
                        WindowCount = limit.WindowCount,
                        Rolling = limit.Rolling,
                        Quantity = limit.Quantity,
                        Behaviour = limit.Behaviour
                    })
                    .ToList(),
                ThresholdPercents = meter.ThresholdPercents.Distinct().Order().ToList(),
                RateTables = meter.RateTables
                    .Select(table => new MeterRateTable
                    {
                        CurrencyCode = table.CurrencyCode.ToUpperInvariant(),
                        Tiers = table.Tiers
                            .Select(tier => new MeterTier
                            {
                                UpToQuantity = tier.UpToQuantity,
                                UnitAmountMinor = tier.UnitAmountMinor
                            })
                            .ToList()
                    })
                    .ToList(),
                TopUp = meter.TopUp is { } topUp
                    ? new MeterTopUpTerms
                    {
                        Enabled = topUp.Enabled,
                        UnitPrices = topUp.UnitPrices
                            .Select(price => new MeterTopUpPrice
                            {
                                CurrencyCode = price.CurrencyCode.Trim().ToUpperInvariant(),
                                UnitAmountMinor = price.UnitAmountMinor
                            })
                            .ToList(),
                        MinQuantity = topUp.MinQuantity,
                        MaxQuantity = topUp.MaxQuantity,
                        ExpiryPolicy = topUp.ExpiryPolicy,
                        ExpiresAfter = topUp.ExpiresAfter is { } lifetime
                            ? new CreditExpiryDuration { Count = lifetime.Count, Unit = lifetime.Unit }
                            : null,
                        // Zero and absent both mean untaxed, so a mode is only kept beside a rate.
                        TaxRateBasisPoints = topUp.TaxRateBasisPoints,
                        TaxMode = topUp.TaxRateBasisPoints > 0 ? topUp.TaxMode : null
                    }
                    : null
            })
            .ToList(),
        Entitlements = request.Entitlements
            .Select(entitlement => new PlanEntitlement
            {
                Key = entitlement.Key,
                LimitKind = entitlement.LimitKind,
                Limit = entitlement.Limit,
                MeterKey = entitlement.MeterKey,
                UnitLabel = entitlement.UnitLabel
            })
            .ToList(),
        TrialGrants = request.TrialGrants
            .Select(grant => new TrialMeterGrant
            {
                MeterKey = grant.MeterKey,
                IncludedQuantity = grant.IncludedQuantity
            })
            .ToList()
    };
}
