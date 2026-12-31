using WidgetWorks.Domain.Orders;

namespace WidgetWorks.Application.Abstractions;

public interface IOrderRepository
{
    /// <summary>
    /// Atomically inserts the order and reserves stock. Returns false, having changed nothing, if any
    /// line is short, an order with this id already exists, the cart already has a live order, or the
    /// cart is gone; <see cref="GetByIdAsync"/>, <see cref="GetLiveOrderNumberAsync"/> and the cart tell them apart.
    /// </summary>
    Task<bool> TryPlaceAsync(Order order, CancellationToken ct);

    /// <summary>
    /// The number of the order made from this cart that is waiting for its payment or has been paid, or
    /// null. While there is one, <see cref="TryPlaceAsync"/> refuses another.
    /// </summary>
    Task<string?> GetLiveOrderNumberAsync(Guid cartId, CancellationToken ct);

    /// <summary>
    /// Records the provider + reference and parks the order in AwaitingPayment (async settlement).
    /// Returns false when the order had already moved on, so the write was declined.
    /// </summary>
    Task<bool> MarkAwaitingPaymentAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Parks the order in AwaitingPayment and records that the provider never said what became of the
    /// charge. Keeps the stock reservation and exempts the order from the stale-reservation sweep,
    /// because failing a charge that may have succeeded is the outcome this exists to avoid. An order
    /// already in AwaitingPayment keeps its payment reference, so a webhook can still settle it. Its cart
    /// is deleted with it: left there, goods that may have been paid for could be bought again.
    /// Returns false when the order had already moved on.
    /// </summary>
    Task<bool> MarkPaymentUnconfirmedAsync(Guid orderId, string provider, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Records a provider reference discovered after the fact and clears the unconfirmed mark, leaving
    /// the order in AwaitingPayment.
    ///
    /// Separate from <see cref="MarkAwaitingPaymentAsync"/> because that one guards on Pending — it is
    /// the checkout path, and an order may only be parked once. This is the reconciliation path, where
    /// the order is already parked and the new fact is the reference: knowing it puts the order back
    /// on the ordinary webhook route, and clearing the mark returns it to the expiry sweep so it
    /// cannot hold stock for ever. Returns false if the order has since been settled.
    /// </summary>
    Task<bool> RecordPaymentReferenceAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Orders whose charge outcome is still unknown, oldest first, items loaded so a reconciled
    /// failure can release their reservations.
    /// </summary>
    Task<IReadOnlyList<Order>> GetUnconfirmedPaymentsAsync(int limit, CancellationToken ct);

    /// <summary>
    /// A batch of the same orders to ask the provider about. Those unconfirmed since
    /// <paramref name="escalateBefore"/> or later come first, and within each group the pick is random.
    /// Oldest first would ask about the same ones for ever: an order the provider has no record of never
    /// leaves the front, and a full batch of them would keep every other order from being asked about.
    /// </summary>
    Task<IReadOnlyList<Order>> PickUnconfirmedToProbeAsync(DateTimeOffset escalateBefore, int limit, CancellationToken ct);

    /// <summary>
    /// Settles the order. Returns false when it was no longer awaiting settlement — a duplicate or
    /// out-of-order provider event, which must not overwrite a decided order.
    ///
    /// The cart the order was made from is deleted in the same statement, whichever route settled it, so
    /// goods that have been paid for are never left in a basket to be bought again.
    /// </summary>
    Task<bool> MarkPaidAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Marks the order failed and releases its inventory reservations, atomically. Returns false
    /// when the order had already moved on; the caller must treat that as "someone else handled it"
    /// rather than retrying, because the stock has already been dealt with.
    /// </summary>
    Task<bool> MarkPaymentFailedAsync(Order order, string reason, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Persists a fulfilment transition together with the inventory movement it implies, in one
    /// transaction: shipping converts the reservation into a real stock decrement, cancelling
    /// releases it back. Pass the order after <see cref="Order.TransitionTo"/> has run - the new
    /// status on it decides the movement - and <paramref name="from"/> as the status it was read in.
    /// Returns false, having changed nothing, when the order is no longer in that status or a refund
    /// is in progress on it: someone else got there first, and the stock is theirs to have moved.
    /// </summary>
    Task<bool> UpdateStatusAsync(Order order, string from, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Orders unsettled since before <paramref name="cutoff"/>, items loaded so their reservations
    /// can be released: AwaitingPayment, where the settlement webhook never arrived, and Pending,
    /// where the server stopped between placing the order and recording its payment. Either would
    /// otherwise hold that stock forever.
    /// </summary>
    /// <param name="limit">Caps one sweep, so a large backlog is worked through over several passes
    /// rather than in one long transaction.</param>
    Task<IReadOnlyList<Order>> GetStaleAwaitingPaymentAsync(DateTimeOffset cutoff, int limit, CancellationToken ct);

    /// <summary>
    /// Claims the order for one refund, until the result is disposed. While it is held no other refund
    /// can start and <see cref="UpdateStatusAsync"/> declines, so nothing can ship or pay twice in the
    /// time the provider takes to answer. Returns null at once, rather than waiting, when someone else
    /// is already changing the order. Read the order after this, not before.
    /// </summary>
    Task<IDisposable?> TryHoldForRefundAsync(Guid orderId, CancellationToken ct);

    /// <summary>
    /// Records money given back. <paramref name="refundedTotal"/> is the new cumulative figure, and the
    /// write is guarded on both the order still being in <paramref name="from"/> and the stored total
    /// still being exactly <paramref name="previousTotal"/>, the one it was worked out from — so no other
    /// refund's amount can be overwritten. The order becomes Refunded, and its stock is released, only
    /// when <paramref name="fullyRefunded"/>; a part refund leaves its status and its units alone. Only an
    /// order refunded from Paid has any to release: cancelling or failing already did it. Returns false when
    /// the guard declined, which the caller must treat as "someone else got there".
    /// </summary>
    Task<bool> RecordRefundAsync(Guid orderId, string from, decimal previousTotal, decimal refundedTotal, bool fullyRefunded, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Groups of orders that look like the same purchase made twice — same customer, same total, close
    /// together in time, neither one already failed or cancelled. Prevention is never perfect, so a
    /// shop needs somewhere a human can see what slipped through; this is the query behind that list.
    /// </summary>
    Task<IReadOnlyList<Order>> GetPossibleDuplicatesAsync(TimeSpan window, int limit, CancellationToken ct);

    Task<Order?> GetByIdAsync(Guid id, CancellationToken ct);

    /// <summary>Finds an order by the payment provider + reference stored at authorization time (webhook correlation).</summary>
    Task<Order?> GetByPaymentReferenceAsync(string provider, string reference, CancellationToken ct);

    Task<Order?> GetByNumberAndEmailAsync(string orderNumber, string email, CancellationToken ct);

    Task<IReadOnlyList<Order>> GetForUserAsync(Guid userId, CancellationToken ct);

    /// <summary>
    /// Staff order search by order number or customer email.
    ///
    /// Distinct from <see cref="GetByNumberAndEmailAsync"/>, which demands both because it answers an
    /// anonymous request — knowing an order number must not be enough to read a stranger's address.
    /// Staff are already authorised, so requiring the email as well would only mean they cannot help
    /// a customer who has one piece of information and not the other.
    /// </summary>
    Task<IReadOnlyList<Order>> SearchAsync(string term, int limit, CancellationToken ct);

    /// <summary>Most recent orders across all customers — the staff view. Capped, not paged:
    /// staff want "what came in lately", and an unbounded scan is the wrong default.</summary>
    Task<IReadOnlyList<Order>> GetRecentAsync(int limit, CancellationToken ct);
}
