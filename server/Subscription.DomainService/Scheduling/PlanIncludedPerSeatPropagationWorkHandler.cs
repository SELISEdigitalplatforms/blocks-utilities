using Subscription.DomainService.Enums;
using Subscription.DomainService.Repositories;
using Subscription.DomainService.Services;

namespace Subscription.DomainService.Scheduling;

/// <summary>Carries out <see cref="SubscriptionWorkType.PlanIncludedPerSeatPropagation"/>.</summary>
public sealed class PlanIncludedPerSeatPropagationWorkHandler : ISubscriptionWorkHandler
{
    private const string KeyPrefix = "plan-included-per-seat";

    private readonly ISubscriptionCatalogueRepository _catalogue;
    private readonly ExistingSubscriberIncludedPerSeat _existingSubscribers;

    public PlanIncludedPerSeatPropagationWorkHandler(
        ISubscriptionCatalogueRepository catalogue,
        ExistingSubscriberIncludedPerSeat existingSubscribers)
    {
        _catalogue = catalogue;
        _existingSubscribers = existingSubscribers;
    }

    public SubscriptionWorkType WorkType => SubscriptionWorkType.PlanIncludedPerSeatPropagation;

    /// <summary><c>plan-included-per-seat/{planId}/{correlationId}/{meterKey}</c>; see <see cref="PlanMeterWorkKey"/>.</summary>
    public static string KeyFor(string planId, string correlationId, string meterKey) =>
        PlanMeterWorkKey.For(KeyPrefix, planId, correlationId, meterKey);

    public async Task<SubscriptionWorkOutcome> ExecuteAsync(
        SubscriptionBackgroundWork work,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);

        if (PlanMeterWorkKey.MeterKeyOf(KeyPrefix, work.WorkKey) is not { } meterKey)
        {
            return SubscriptionWorkOutcome.Permanent(
                "plan_included_per_seat_key_invalid", "The work key does not name a meter.");
        }

        var plan = await _catalogue.GetPlanAsync(work.TenantId, work.AggregateId, cancellationToken);

        if (plan?.Meters.Exists(candidate =>
                string.Equals(candidate.MeterKey, meterKey, StringComparison.Ordinal)) is not true)
        {
            return SubscriptionWorkOutcome.Permanent(
                "plan_meter_not_found", "The plan or its meter no longer exists.");
        }

        // The setting as the catalogue holds it now, so two saves in a row push the latest.
        var extension = await _existingSubscribers.ApplyAsync(
            plan, meterKey, actorId: null, userId: null, work.CorrelationId, cancellationToken);

        return extension.Failed > 0
            ? SubscriptionWorkOutcome.Retry(
                "plan_included_per_seat_partial",
                $"{extension.Failed} subscriber(s) could not be updated on this attempt.")
            : SubscriptionWorkOutcome.Completed();
    }
}
