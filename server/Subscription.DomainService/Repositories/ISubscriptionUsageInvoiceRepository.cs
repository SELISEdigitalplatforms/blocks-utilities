using Subscription.DomainService.Entities;
using Subscription.DomainService.Enums;

namespace Subscription.DomainService.Repositories;

public interface ISubscriptionUsageInvoiceRepository
{
    Task EnsureIndexesAsync(string tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Inserts an invoice, returning false when one already exists for this subscription and
    /// period — the double-billing guard, enforced by the database rather than a read-then-write.
    /// </summary>
    Task<bool> TryCreateAsync(
        SubscriptionUsageInvoice invoice,
        CancellationToken cancellationToken);

    Task<SubscriptionUsageInvoice?> GetAsync(
        string tenantId,
        string subscriptionId,
        string periodKey,
        CancellationToken cancellationToken);

    Task<SubscriptionUsageInvoice?> GetByIdAsync(
        string tenantId,
        string invoiceId,
        CancellationToken cancellationToken);

    /// <summary>Every usage invoice raised for one subscription, newest period first.</summary>
    Task<IReadOnlyList<SubscriptionUsageInvoice>> ListBySubscriptionAsync(
        string tenantId,
        string subscriptionId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Pending invoices the charge sweep should look at now.</summary>
    Task<IReadOnlyList<SubscriptionUsageInvoice>> ListDueAsync(
        string tenantId,
        DateTime dueAtUtc,
        int limit,
        CancellationToken cancellationToken);

    Task<bool> TryMarkChargedAsync(
        string tenantId,
        string invoiceId,
        string paymentDetailId,
        CancellationToken cancellationToken);

    Task<bool> TryMarkNoChargeAsync(
        string tenantId,
        string invoiceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Settles a pending invoice of an invoice-billed subscription as recorded rather than charged. See
    /// <see cref="Enums.SubscriptionUsageInvoiceState.RecordedOffline"/>.
    /// </summary>
    Task<bool> TryMarkRecordedOfflineAsync(
        string tenantId,
        string invoiceId,
        CancellationToken cancellationToken);

    Task<bool> TryMarkAbandonedAsync(
        string tenantId,
        string invoiceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves a pending invoice whose charge failed into the subscription's outstanding settlement.
    /// See <see cref="Enums.SubscriptionUsageInvoiceState.Outstanding"/>.
    /// </summary>
    Task<bool> TryMarkOutstandingAsync(
        string tenantId,
        string invoiceId,
        string? failureReason,
        CancellationToken cancellationToken);

    /// <summary>
    /// Marks an invoice a paid settlement carried as charged by that payment. Accepts a pending one
    /// too, left so by a worker that died mid-handover. False once it is charged or abandoned.
    /// </summary>
    Task<bool> TryMarkSettledAsync(
        string tenantId,
        string invoiceId,
        string paymentDetailId,
        CancellationToken cancellationToken);

    Task RescheduleAsync(
        string tenantId,
        string invoiceId,
        int attemptCount,
        DateTime nextAttemptAtUtc,
        string? failureReason,
        CancellationToken cancellationToken);
}
