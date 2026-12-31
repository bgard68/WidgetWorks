using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Orders;

namespace WidgetWorks.UnitTests.Fakes;

/// <summary>
/// Give it the carts when the test uses them too: some writes to an order delete the cart it came from.
/// </summary>
public sealed class InMemoryOrderRepository : IOrderRepository, IPaymentFollowUpRepository
{
    private readonly InMemoryWidgetRepository _widgets;
    private readonly InMemoryCartRepository? _carts;

    public InMemoryOrderRepository(InMemoryWidgetRepository widgets, InMemoryCartRepository? carts = null)
    {
        _widgets = widgets;
        _carts = carts;
        if (carts is not null)
        {
            carts.HasLiveOrder = cartId => LiveOrder(cartId) is not null;
        }
    }

    public readonly List<Order> Orders = new();

    /// <summary>Mirrors ux_orders_live_cart.</summary>
    private Order? LiveOrder(Guid? cartId)
        => cartId is null ? null : Orders.SingleOrDefault(o =>
            o.CartId == cartId && (AwaitingSettlement(o.Status) || o.Status == OrderStatus.Paid));

    /// <summary>Mirrors OrderRows.TakingTheCart.</summary>
    private void TakeCart(Order order)
    {
        if (order.CartId is { } cartId)
        {
            _carts?.Store.Remove(cartId);
        }
    }

    public Task<string?> GetLiveOrderNumberAsync(Guid cartId, CancellationToken ct) => Task.FromResult(LiveOrder(cartId)?.OrderNumber);

    public Task<bool> TryPlaceAsync(Order order, CancellationToken ct)
    {
        // Mirrors the primary key and the index on carts: neither the same order nor a second live one
        // for the same cart can be placed. Nor can one for a cart that has gone.
        if (Orders.Any(o => o.Id == order.Id) || LiveOrder(order.CartId) is not null
            || (_carts is not null && order.CartId is { } cart && !_carts.Store.ContainsKey(cart)))
        {
            return Task.FromResult(false);
        }

        foreach (var item in order.Items)
        {
            // Mirrors ReserveSql: a widget taken off sale reserves nothing, whatever is on the shelf.
            if (!_widgets.Store.TryGetValue(item.WidgetId, out var w)
                || (w.QuantityOnHand - w.QuantityReserved) < item.Quantity
                || !w.IsActive
                || w.IsArchived)
            {
                return Task.FromResult(false);
            }
        }

        foreach (var item in order.Items)
        {
            _widgets.Store[item.WidgetId].QuantityReserved += item.Quantity;
        }

        Orders.Add(order);
        return Task.FromResult(true);
    }

    public Task<bool> MarkAwaitingPaymentAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct)
    {
        var order = Orders.First(o => o.Id == orderId);
        if (order.Status != OrderStatus.Pending)
        {
            return Task.FromResult(false);
        }

        order.Status = OrderStatus.AwaitingPayment;
        order.PaymentProvider = provider;
        order.PaymentReference = reference;
        order.PaymentUnconfirmedAt = null;
        order.UpdatedAt = now;
        return Task.FromResult(true);
    }

    public Task<InterruptedCharges> MarkInterruptedUnconfirmedAsync(DateTimeOffset startedBefore, DateTimeOffset now, CancellationToken ct)
    {
        var interrupted = Orders.Where(o => o is { Status: OrderStatus.Pending, PaymentProvider: not null }).ToList();
        var due = interrupted.Where(o => o.UpdatedAt < startedBefore).ToList();
        foreach (var order in due)
        {
            order.Status = OrderStatus.AwaitingPayment;
            order.PaymentUnconfirmedAt = now;
            order.UpdatedAt = now;
            TakeCart(order);
        }

        return Task.FromResult(new InterruptedCharges(due.Count, interrupted.Count - due.Count));
    }

    public Task<bool> MarkPaymentUnconfirmedAsync(Guid orderId, string provider, DateTimeOffset now, CancellationToken ct)
    {
        var order = Orders.First(o => o.Id == orderId);
        if (!AwaitingSettlement(order.Status))
        {
            return Task.FromResult(false);
        }

        order.Status = OrderStatus.AwaitingPayment;
        order.PaymentProvider = provider;
        order.PaymentUnconfirmedAt = now;
        order.UpdatedAt = now;
        TakeCart(order);
        return Task.FromResult(true);
    }

    public Task<bool> RecordPaymentReferenceAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct)
    {
        var order = Orders.First(o => o.Id == orderId);
        if (order.Status != OrderStatus.AwaitingPayment)
        {
            return Task.FromResult(false);
        }

        order.PaymentProvider = provider;
        order.PaymentReference = reference;
        order.PaymentUnconfirmedAt = null;
        order.UpdatedAt = now;
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<Order>> GetUnconfirmedPaymentsAsync(int limit, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Order>>(Orders
            .Where(o => o.PaymentUnconfirmedAt is not null)
            .OrderBy(o => o.PaymentUnconfirmedAt)
            .Take(limit)
            .ToList());

    /// <summary>In a fixed order within each group, where the real one picks at random.</summary>
    public Task<IReadOnlyList<Order>> PickUnconfirmedToProbeAsync(DateTimeOffset escalateBefore, int limit, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Order>>(Orders
            .Where(o => o.PaymentUnconfirmedAt is not null)
            .OrderBy(o => o.PaymentUnconfirmedAt < escalateBefore)
            .ThenBy(o => o.PaymentUnconfirmedAt)
            .Take(limit)
            .ToList());

    public Task<bool> MarkPaidAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct)
    {
        var order = Orders.First(o => o.Id == orderId);
        if (!AwaitingSettlement(order.Status))
        {
            return Task.FromResult(false);
        }

        order.Status = OrderStatus.Paid;
        order.PaymentProvider = provider;
        order.PaymentReference = reference;

        // Mirrors the repository: settling an order is what clears the unconfirmed mark, so a
        // reconciled order stops being picked up by the next pass.
        order.PaymentUnconfirmedAt = null;
        order.UpdatedAt = now;

        TakeCart(order);

        return Task.FromResult(true);
    }

    public Task<bool> RecordLatePaymentAsync(Guid orderId, DateTimeOffset now, CancellationToken ct)
    {
        var order = Orders.First(o => o.Id == orderId);
        if (order.Status != OrderStatus.PaymentFailed || order.LatePaymentAt is not null)
        {
            return Task.FromResult(false);
        }

        order.LatePaymentAt = now;
        order.UpdatedAt = now;
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<Order>> GetLatePaymentsAsync(int limit, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Order>>(Orders
            .Where(o => o.LatePaymentAt is not null && o.Status == OrderStatus.PaymentFailed)
            .OrderBy(o => o.LatePaymentAt)
            .Take(limit)
            .ToList());

    public Task<bool> MarkPaymentFailedAsync(Order order, string reason, DateTimeOffset now, CancellationToken ct)
    {
        var stored = Orders.First(o => o.Id == order.Id);

        // Mirrors the repository's compare-and-set: a second delivery of the same failure is
        // declined, so the reservation is released exactly once.
        if (!AwaitingSettlement(stored.Status))
        {
            return Task.FromResult(false);
        }

        stored.Status = OrderStatus.PaymentFailed;
        stored.PaymentUnconfirmedAt = null;
        stored.UpdatedAt = now;
        foreach (var item in order.Items)
        {
            if (_widgets.Store.TryGetValue(item.WidgetId, out var w))
            {
                w.QuantityReserved -= item.Quantity;
            }
        }

        return Task.FromResult(true);
    }

    private static bool AwaitingSettlement(string status)
        => status is OrderStatus.Pending or OrderStatus.AwaitingPayment;

    private readonly HashSet<Guid> _held = [];

    public Task<IDisposable?> TryHoldForRefundAsync(Guid orderId, CancellationToken ct)
        => Task.FromResult<IDisposable?>(_held.Add(orderId) ? new Hold(_held, orderId) : null);

    private sealed class Hold(HashSet<Guid> held, Guid orderId) : IDisposable
    {
        public void Dispose() => held.Remove(orderId);
    }

    public Task<bool> UpdateStatusAsync(Order order, string from, DateTimeOffset now, CancellationToken ct)
    {
        var stored = Orders.First(o => o.Id == order.Id);

        // Mirrors the repository's compare-and-set. GetByIdAsync hands out the stored instance itself,
        // so a caller's own TransitionTo has already moved it; only another instance can be out of date.
        if (_held.Contains(order.Id) || (!ReferenceEquals(stored, order) && stored.Status != from))
        {
            return Task.FromResult(false);
        }

        stored.Status = order.Status;
        stored.TrackingNumber = order.TrackingNumber;
        stored.UpdatedAt = now;

        // Mirrors OrderRepository: shipping converts the reservation into a real
        // decrement, cancelling or refunding hands it back, delivery moves nothing.
        foreach (var item in order.Items)
        {
            if (!_widgets.Store.TryGetValue(item.WidgetId, out var w))
            {
                continue;
            }

            if (order.Status == OrderStatus.Shipped)
            {
                w.QuantityOnHand -= item.Quantity;
                w.QuantityReserved -= item.Quantity;
            }
            else if (order.Status is OrderStatus.Cancelled or OrderStatus.Refunded)
            {
                w.QuantityReserved -= item.Quantity;
            }
        }

        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<Order>> GetStaleAwaitingPaymentAsync(DateTimeOffset cutoff, int limit, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Order>>(Orders
            // Mirrors the repository's exemption: an order whose charge was never confirmed must not
            // be failed on a timer, because the money may already have been taken.
            .Where(o => AwaitingSettlement(o.Status) && o.UpdatedAt < cutoff && o.PaymentUnconfirmedAt is null)
            .OrderBy(o => o.UpdatedAt)
            .Take(limit)
            .ToList());

    public Task<bool> RecordRefundAsync(Guid orderId, string from, decimal previousTotal, decimal refundedTotal, bool fullyRefunded, DateTimeOffset now, CancellationToken ct)
    {
        var order = Orders.First(o => o.Id == orderId);

        // Mirrors the repository's guard: status as read, and the running total exactly as read. Two
        // refunds racing cannot both apply, which is the whole reason the real one is a compare-and-set.
        if (order.Status != from || order.RefundedTotal != previousTotal)
        {
            return Task.FromResult(false);
        }

        order.RefundedTotal = refundedTotal;
        order.Status = fullyRefunded ? OrderStatus.Refunded : from;
        order.UpdatedAt = now;

        // Only a fully refunded order hands its stock back; a part refund still owes goods, and a
        // cancelled or failed order already handed it back.
        if (fullyRefunded && from == OrderStatus.Paid)
        {
            foreach (var item in order.Items)
            {
                if (_widgets.Store.TryGetValue(item.WidgetId, out var w))
                {
                    w.QuantityReserved -= item.Quantity;
                }
            }
        }

        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<Order>> GetPossibleDuplicatesAsync(TimeSpan window, int limit, CancellationToken ct)
    {
        // Mirrors the SQL: same customer, same total, inside the window, neither side already written
        // off. A retry after a decline is the system working, so failed and cancelled orders are out.
        static bool Live(Order o) => o.Status is not (OrderStatus.PaymentFailed or OrderStatus.Cancelled);

        return Task.FromResult<IReadOnlyList<Order>>(Orders
            .Where(o => Live(o) && Orders.Any(d =>
                d.Id != o.Id &&
                Live(d) &&
                d.Email == o.Email &&
                d.Total == o.Total &&
                (d.CreatedAt - o.CreatedAt).Duration() <= window))
            .OrderBy(o => o.Email)
            .ThenByDescending(o => o.CreatedAt)
            .Take(limit)
            .ToList());
    }

    public Task<Order?> GetByIdAsync(Guid id, CancellationToken ct)
        => Task.FromResult(Orders.FirstOrDefault(o => o.Id == id));

    public Task<Order?> GetByPaymentReferenceAsync(string provider, string reference, CancellationToken ct)
        => Task.FromResult(Orders.FirstOrDefault(o => o.PaymentProvider == provider && o.PaymentReference == reference));

    public Task<Order?> GetByNumberAndEmailAsync(string orderNumber, string email, CancellationToken ct)
        => Task.FromResult(Orders.FirstOrDefault(o =>
            o.OrderNumber == orderNumber && string.Equals(o.Email, email, StringComparison.OrdinalIgnoreCase)));

    public Task<IReadOnlyList<Order>> GetForUserAsync(Guid userId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Order>>(Orders.Where(o => o.UserId == userId).OrderByDescending(o => o.CreatedAt).ToList());

    public Task<IReadOnlyList<Order>> SearchAsync(string term, int limit, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Order>>(Orders
            .Where(o => o.OrderNumber.StartsWith(term, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(o.Email, term, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(o => o.CreatedAt)
            .Take(limit)
            .ToList());

    public Task<IReadOnlyList<Order>> GetRecentAsync(int limit, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Order>>(Orders.OrderByDescending(o => o.CreatedAt).Take(limit).ToList());
}
