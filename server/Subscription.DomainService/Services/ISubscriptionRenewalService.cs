using Payment.DomainService.Entities;
using Subscription.DomainService.Entities;

namespace Subscription.DomainService.Services;

/// <summary>Charges one subscription's renewal, or its next dunning retry.</summary>
public interface ISubscriptionRenewalService
{
    /// <returns>
    /// False only when another run holds the subscription's charge lease or changed it since it was
    /// read (spec 009 Amendment 2): nothing was charged, and the caller should try again later
    /// from a fresh read.
    /// </returns>
    Task<bool> RenewAsync(SubscriptionDetail subscription, CancellationToken cancellationToken);

    /// <summary>
    /// Charges the overdue first period of a trial that went Unpaid for want of a card, now that
    /// one has been supplied.
    /// </summary>
    /// <remarks>
    /// Only ever called for a subscription already Unpaid — anything else reaches this by caller
    /// error, and charging a live subscription through a path meant for one that lost access would
    /// be worse than refusing. On success the subscription moves straight to Active, the same
    /// compare-and-set a renewal uses; on decline it stays exactly where it was rather than
    /// entering the dunning schedule, which is a live status.
    /// </remarks>
    /// <returns>As <see cref="RenewAsync"/>: false means try again later.</returns>
    Task<bool> RecoverAsync(SubscriptionDetail subscription, CancellationToken cancellationToken);

    /// <summary>
    /// Records that an applied charge's payment failed after acceptance (spec 009): the amount
    /// becomes an <see cref="OutstandingSettlement"/> and the subscription enters dunning, which
    /// charges it again in place of the period fee.
    /// </summary>
    Task RecordLateChargeFailureAsync(
        SubscriptionDetail subscription,
        PaymentDetail payment,
        CancellationToken cancellationToken);

    /// <summary>
    /// Spec 009 Amendment 1: adds a usage invoice whose charge failed to the subscription's outstanding
    /// settlement and moves the subscription into dunning — PastDue, or Unpaid straight away when it
    /// has no card. The caller marks the invoice to match the outcome.
    /// </summary>
    Task<UsageChargeFailureOutcome> RecordUsageChargeFailureAsync(
        SubscriptionDetail subscription,
        SubscriptionUsageInvoice invoice,
        bool hasPaymentMethod,
        CancellationToken cancellationToken);
}

/// <summary>What became of a usage invoice whose charge failed.</summary>
public enum UsageChargeFailureOutcome
{
    /// <summary>The amount is in the subscription's outstanding settlement.</summary>
    HandedOver,

    /// <summary>Not now: a trial, or the write lost a race. Charge the invoice again later.</summary>
    Retry,

    /// <summary>The subscription is no longer live, so there is nothing to collect against.</summary>
    NotCollectable
}
