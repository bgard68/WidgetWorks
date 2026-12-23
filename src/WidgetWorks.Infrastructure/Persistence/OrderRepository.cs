using System.Data;
using Dapper;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Orders;

namespace WidgetWorks.Infrastructure.Persistence;

public sealed class OrderRepository(IDbConnectionFactory factory) : IOrderRepository
{
    private const string OrderColumns =
        "id, order_number, user_id, email, ship_name, ship_line1, ship_line2, ship_city, ship_state, ship_postal_code, ship_country, subtotal, shipping_method, shipping, tax_state, tax_rate, tax, total, status, payment_provider, payment_reference, tracking_number, payment_unconfirmed_at, refunded_total, is_protected, created_at, updated_at";

    /// <summary>
    /// What a list of orders needs. It leaves out the address, tax state and shipping method: no list
    /// shows them, and a shopper typed them, so their size is not ours. A hundred orders carrying
    /// megabytes each would otherwise be held in memory at once.
    /// </summary>
    private const string ListColumns =
        "id, order_number, user_id, email, subtotal, shipping, tax_rate, tax, total, status, payment_provider, payment_reference, tracking_number, payment_unconfirmed_at, refunded_total, is_protected, created_at, updated_at";

    /// <summary>
    /// What the stale sweep needs to release a hold, and nothing else. It takes the oldest orders first,
    /// so one it cannot load would be met again on every later pass.
    /// </summary>
    private const string StaleColumns = "id, order_number, status, payment_provider, created_at, updated_at";

    private const string StaleItemColumns = "id, order_id, widget_id, sku, quantity";

    private const string ItemColumns =
        "id, order_id, widget_id, sku, name, unit_price, quantity, line_subtotal";

    /// <summary>
    /// Inserts nothing when the order already exists. The conflict names no column on purpose: the
    /// order number is made from the id and has its own unique index, so with "on conflict (id)" two
    /// simultaneous copies can still collide on the number, and that throws.
    /// </summary>
    private const string InsertOrderSql =
        @"insert into orders (id, order_number, user_id, email, ship_name, ship_line1, ship_line2, ship_city, ship_state, ship_postal_code, ship_country, subtotal, shipping_method, shipping, tax_state, tax_rate, tax, total, status, payment_provider, payment_reference, created_at, updated_at)
          values (@Id, @OrderNumber, @UserId, @Email, @ShipName, @ShipLine1, @ShipLine2, @ShipCity, @ShipState, @ShipPostalCode, @ShipCountry, @Subtotal, @ShippingMethod, @Shipping, @TaxState, @TaxRate, @Tax, @Total, @Status, @PaymentProvider, @PaymentReference, @CreatedAt, @UpdatedAt)
          on conflict do nothing";

    private const string InsertItemSql =
        @"insert into order_items (id, order_id, widget_id, sku, name, unit_price, quantity, line_subtotal)
          values (@Id, @OrderId, @WidgetId, @Sku, @Name, @UnitPrice, @Quantity, @LineSubtotal)";

    /// <summary>
    /// Takes stock for an order. Being on sale is checked here, in the same statement as the count,
    /// because a cart can hold a widget that was hidden or archived after it was added.
    /// </summary>
    private const string ReserveSql =
        @"update widgets set quantity_reserved = quantity_reserved + @Quantity, updated_at = @Now
          where id = @WidgetId and (quantity_on_hand - quantity_reserved) >= @Quantity
            and is_active and archived_at is null";

    /// <summary>Hands a reservation back: the goods never left, so only the hold is undone.</summary>
    private const string ReleaseSql =
        @"update widgets set quantity_reserved = quantity_reserved - @Quantity, updated_at = @Now
          where id = @WidgetId and quantity_reserved >= @Quantity";

    /// <summary>
    /// Turns a reservation into a real decrement when the parcel leaves. Both columns fall by the
    /// same amount, so availability (on_hand - reserved) is unchanged and the on-hand figure starts
    /// telling the truth about what is on the shelf. The guards keep either column off negative.
    /// </summary>
    private const string ShipSql =
        @"update widgets set quantity_on_hand = quantity_on_hand - @Quantity,
                             quantity_reserved = quantity_reserved - @Quantity,
                             updated_at = @Now
          where id = @WidgetId and quantity_reserved >= @Quantity and quantity_on_hand >= @Quantity";

    /// <summary>
    /// The order every stock movement visits widgets in. Each update locks its row until the
    /// transaction ends, so two orders holding the same widgets in opposite order would otherwise
    /// each wait for the other until PostgreSQL killed one of them as a deadlock.
    /// </summary>
    private static IEnumerable<OrderItem> InLockOrder(IEnumerable<OrderItem> items) => items.OrderBy(i => i.WidgetId);

    public async Task<bool> TryPlaceAsync(Order order, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();
        try
        {
            var inserted = await db.ExecuteAsync(new CommandDefinition(InsertOrderSql, order, tx, cancellationToken: ct));
            if (inserted != 1)
            {
                tx.Rollback();
                return false;
            }

            foreach (var item in order.Items)
            {
                var itemParam = new { item.Id, OrderId = order.Id, item.WidgetId, item.Sku, item.Name, item.UnitPrice, item.Quantity, item.LineSubtotal };
                await db.ExecuteAsync(new CommandDefinition(InsertItemSql, itemParam, tx, cancellationToken: ct));
            }

            foreach (var item in InLockOrder(order.Items))
            {
                var reserveParam = new { item.WidgetId, item.Quantity, Now = order.CreatedAt };
                var affected = await db.ExecuteAsync(new CommandDefinition(ReserveSql, reserveParam, tx, cancellationToken: ct));
                if (affected != 1)
                {
                    tx.Rollback();
                    return false;
                }
            }

            tx.Commit();
            return true;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    /// <summary>
    /// The statuses a settlement outcome may still be applied from. Anything else means the order
    /// has already moved on and a late or repeated event must not touch it.
    /// </summary>
    private static readonly string[] AwaitingSettlement = [OrderStatus.Pending, OrderStatus.AwaitingPayment];

    public async Task<bool> MarkAwaitingPaymentAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var affected = await db.ExecuteAsync(new CommandDefinition(
            @"update orders set status = @Status, payment_provider = @Provider, payment_reference = @Reference, updated_at = @Now
              where id = @Id and status = @Expected",
            new { Id = orderId, Status = OrderStatus.AwaitingPayment, Provider = provider, Reference = reference, Now = now, Expected = OrderStatus.Pending },
            cancellationToken: ct));
        return affected == 1;
    }

    public async Task<bool> MarkPaymentUnconfirmedAsync(Guid orderId, string provider, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // No payment_reference is written because there is none to write — the whole point is that we
        // never learned the provider's id for this charge. Reconciliation fills it in once it finds out.
        var affected = await db.ExecuteAsync(new CommandDefinition(
            @"update orders set status = @Status, payment_provider = @Provider, payment_unconfirmed_at = @Now, updated_at = @Now
              where id = @Id and status = @Expected",
            new { Id = orderId, Status = OrderStatus.AwaitingPayment, Provider = provider, Now = now, Expected = OrderStatus.Pending },
            cancellationToken: ct));
        return affected == 1;
    }

    public async Task<bool> RecordPaymentReferenceAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var affected = await db.ExecuteAsync(new CommandDefinition(
            @"update orders set payment_provider = @Provider, payment_reference = @Reference,
                     payment_unconfirmed_at = null, updated_at = @Now
              where id = @Id and status = @Expected",
            new { Id = orderId, Provider = provider, Reference = reference, Now = now, Expected = OrderStatus.AwaitingPayment },
            cancellationToken: ct));
        return affected == 1;
    }

    public async Task<IReadOnlyList<Order>> GetUnconfirmedPaymentsAsync(int limit, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var orders = (await db.QueryAsync<Order>(new CommandDefinition(
            $@"select {ListColumns} from orders
               where payment_unconfirmed_at is not null
               order by payment_unconfirmed_at
               limit @Limit",
            new { Limit = limit },
            cancellationToken: ct))).ToList();

        await LoadItemsAsync(db, orders, ct);
        return orders;
    }

    public async Task<IReadOnlyList<Order>> PickUnconfirmedToProbeAsync(DateTimeOffset escalateBefore, int limit, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var orders = (await db.QueryAsync<Order>(new CommandDefinition(
            $@"select {ListColumns} from orders
               where payment_unconfirmed_at is not null
               order by payment_unconfirmed_at < @EscalateBefore, random()
               limit @Limit",
            new { EscalateBefore = escalateBefore, Limit = limit },
            cancellationToken: ct))).ToList();

        await LoadItemsAsync(db, orders, ct);
        return orders;
    }

    public async Task<bool> MarkPaidAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var affected = await db.ExecuteAsync(new CommandDefinition(
            @"update orders set status = @Status, payment_provider = @Provider, payment_reference = @Reference,
                     payment_unconfirmed_at = null, updated_at = @Now
              where id = @Id and status = any(@Expected)",
            new { Id = orderId, Status = OrderStatus.Paid, Provider = provider, Reference = reference, Now = now, Expected = AwaitingSettlement },
            cancellationToken: ct));
        return affected == 1;
    }

    public async Task<bool> MarkPaymentFailedAsync(Order order, string reason, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();
        try
        {
            // Compare-and-set inside the transaction, so the row decides who wins rather than the
            // caller. Two concurrent deliveries of the same failure both pass an application-level
            // status check; only one can win this update, and only the winner releases the
            // reservation. Without it a redelivered webhook decrements quantity_reserved a second
            // time and eats stock still held by a different order.
            var applied = await db.ExecuteAsync(new CommandDefinition(
                @"update orders set status = @Status, payment_unconfirmed_at = null, updated_at = @Now
                  where id = @Id and status = any(@Expected)",
                new { Id = order.Id, Status = OrderStatus.PaymentFailed, Now = now, Expected = AwaitingSettlement },
                tx, cancellationToken: ct));

            if (applied != 1)
            {
                tx.Rollback();
                return false;
            }

            foreach (var item in InLockOrder(order.Items))
            {
                await db.ExecuteAsync(new CommandDefinition(
                    ReleaseSql, new { item.WidgetId, item.Quantity, Now = now }, tx, cancellationToken: ct));
            }

            tx.Commit();
            return true;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    /// <summary>
    /// The claim that stops an order shipping, or being refunded again, while a refund is with the
    /// provider. An advisory lock rather than a row lock because the refund itself has to be recorded
    /// on a second connection, and transaction-scoped so it cannot outlive its holder: a crash releases
    /// it, and it works through a connection pooler.
    /// </summary>
    private const string TryHoldSql = "select pg_try_advisory_xact_lock(hashtextextended('order:' || @Id, 0))";

    private static Task<bool> TryHoldAsync(IDbConnection db, IDbTransaction tx, Guid orderId, CancellationToken ct)
        => db.ExecuteScalarAsync<bool>(new CommandDefinition(
            TryHoldSql, new { Id = orderId.ToString() }, tx, cancellationToken: ct));

    public async Task<IDisposable?> TryHoldForRefundAsync(Guid orderId, CancellationToken ct)
    {
        var db = await factory.OpenAsync(ct);
        IDbTransaction? tx = null;
        var held = false;
        try
        {
            tx = db.BeginTransaction();
            held = await TryHoldAsync(db, tx, orderId, ct);
            return held ? new Hold(db, tx) : null;
        }
        finally
        {
            if (!held)
            {
                tx?.Dispose();
                db.Dispose();
            }
        }
    }

    /// <summary>The open transaction is the claim; ending it is what lets go.</summary>
    private sealed class Hold(IDbConnection db, IDbTransaction tx) : IDisposable
    {
        public void Dispose()
        {
            tx.Dispose();
            db.Dispose();
        }
    }

    public async Task<bool> UpdateStatusAsync(Order order, string from, DateTimeOffset now, CancellationToken ct)
    {
        // Status and stock move together or not at all. Splitting them would let a crash between
        // the two leave a shipped order whose goods are still reserved, which is exactly the drift
        // this method exists to stop.
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();
        try
        {
            // Compare-and-set, like every other status write here: two requests can both have read the
            // order as Paid, and only the one that still finds it so may move it and its stock.
            var applied = await TryHoldAsync(db, tx, order.Id, ct)
                ? await db.ExecuteAsync(new CommandDefinition(
                    @"update orders set status = @Status, tracking_number = @Tracking, updated_at = @Now
                      where id = @Id and status = @From",
                    new { Id = order.Id, Status = order.Status, Tracking = order.TrackingNumber, Now = now, From = from },
                    tx, cancellationToken: ct))
                : 0;

            if (applied != 1)
            {
                tx.Rollback();
                return false;
            }

            // Shipping turns a reservation into a real decrement; cancelling hands it back.
            // Delivered moves no stock - shipping already did.
            // Explicit string? rather than var: a switch expression mixing string arms with a
            // null arm has no best common type to infer.
            string? sql = order.Status switch
            {
                OrderStatus.Shipped => ShipSql,

                // Both hand the hold back. A refund is only reachable from Paid — before anything
                // ships — so the goods are still on the shelf and the units go back on sale.
                OrderStatus.Cancelled or OrderStatus.Refunded => ReleaseSql,
                _ => null,
            };

            if (sql is not null)
            {
                foreach (var item in InLockOrder(order.Items))
                {
                    await db.ExecuteAsync(new CommandDefinition(
                        sql, new { item.WidgetId, item.Quantity, Now = now }, tx, cancellationToken: ct));
                }
            }

            tx.Commit();
            return true;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public async Task<IReadOnlyList<Order>> GetStaleAwaitingPaymentAsync(DateTimeOffset cutoff, int limit, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var orders = (await db.QueryAsync<Order>(new CommandDefinition(
            $@"select {StaleColumns} from orders
               where status = any(@Statuses) and updated_at < @Cutoff and payment_unconfirmed_at is null
               order by updated_at
               limit @Limit",
            new { Statuses = AwaitingSettlement, Cutoff = cutoff, Limit = limit },
            cancellationToken: ct))).ToList();

        await LoadItemsAsync(db, orders, ct, StaleItemColumns);
        return orders;
    }

    /// <summary>
    /// Fills in the line items for a batch of orders, in one query however many there are. An order
    /// with no items gets an empty list.
    /// </summary>
    private static async Task LoadItemsAsync(IDbConnection db, List<Order> orders, CancellationToken ct, string columns = ItemColumns)
    {
        if (orders.Count == 0)
        {
            return;
        }

        var items = await db.QueryAsync<OrderItem>(new CommandDefinition(
            $"select {columns} from order_items where order_id = any(@ids) order by name",
            new { ids = orders.Select(o => o.Id).ToArray() }, cancellationToken: ct));

        // Grouping keeps the rows in the order they arrived, so each list is still sorted by name.
        var byOrder = items.ToLookup(i => i.OrderId);
        foreach (var order in orders)
        {
            order.Items = byOrder[order.Id].ToList();
        }
    }

    public async Task<bool> RecordRefundAsync(Guid orderId, string from, decimal previousTotal, decimal refundedTotal, bool fullyRefunded, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();
        try
        {
            // Guarded on the status and on the running total, so two staff refunding at once cannot both
            // apply their amount: the second sees a refunded_total that no longer matches what it read
            // and is declined. Equality, not "lower than": refunds of 5 and 10 both raise a total of
            // zero, and the second would erase the first.
            var status = fullyRefunded ? OrderStatus.Refunded : from;
            var applied = await db.ExecuteAsync(new CommandDefinition(
                @"update orders set refunded_total = @RefundedTotal, status = @Status, updated_at = @Now
                  where id = @Id and status = @From and refunded_total = @PreviousTotal",
                new { Id = orderId, PreviousTotal = previousTotal, RefundedTotal = refundedTotal, Status = status, Now = now, From = from },
                tx, cancellationToken: ct));

            if (applied != 1)
            {
                tx.Rollback();
                return false;
            }

            // Only a fully refunded order hands its stock back. A part refund leaves goods still owed,
            // so the units stay committed to it. A cancelled order gave its units up when it was
            // cancelled; releasing them again would eat stock held for somebody else.
            if (fullyRefunded && from != OrderStatus.Cancelled)
            {
                var items = (await db.QueryAsync<OrderItem>(new CommandDefinition(
                    $"select {ItemColumns} from order_items where order_id = @id",
                    new { id = orderId }, tx, cancellationToken: ct))).ToList();

                foreach (var item in InLockOrder(items))
                {
                    await db.ExecuteAsync(new CommandDefinition(
                        ReleaseSql, new { item.WidgetId, item.Quantity, Now = now }, tx, cancellationToken: ct));
                }
            }

            tx.Commit();
            return true;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public async Task<IReadOnlyList<Order>> GetPossibleDuplicatesAsync(TimeSpan window, int limit, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // Self-join rather than a window function on purpose: "another order exists that matches on
        // customer and total and sits within the window" is the definition, and EXISTS says exactly
        // that. Failed and cancelled orders are excluded on both sides — a retry after a decline is
        // the system working, not a duplicate.
        //
        // Deliberately a heuristic, and deliberately not acted on automatically. Two identical orders
        // minutes apart are usually a mistake and occasionally a customer who meant it, and no query
        // can tell those apart. It produces a list for a human, nothing more.
        var orders = (await db.QueryAsync<Order>(new CommandDefinition(
            $@"select {ListColumns} from orders o
               where o.status <> all(@Excluded)
                 and exists (
                   select 1 from orders d
                   where d.id <> o.id
                     and d.email = o.email
                     and d.total = o.total
                     and d.status <> all(@Excluded)
                     and d.created_at between o.created_at - @Window::interval and o.created_at + @Window::interval)
               order by o.email, o.created_at desc
               limit @Limit",
            new
            {
                Excluded = new[] { OrderStatus.PaymentFailed, OrderStatus.Cancelled },
                Window = $"{window.TotalSeconds} seconds",
                Limit = limit,
            },
            cancellationToken: ct))).ToList();

        await LoadItemsAsync(db, orders, ct);
        return orders;
    }

    public async Task<IReadOnlyList<Order>> SearchAsync(string term, int limit, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // Order number matches as a prefix so a partial one typed off a customer's email still finds
        // it; email matches whole, because a prefix search on email would let staff enumerate the
        // customer list by typing one letter.
        var orders = (await db.QueryAsync<Order>(new CommandDefinition(
            $@"select {ListColumns} from orders
               where order_number ilike @Prefix or lower(email) = @Email
               order by created_at desc
               limit @Limit",
            new { Prefix = term + "%", Email = term.ToLowerInvariant(), Limit = limit },
            cancellationToken: ct))).ToList();

        await LoadItemsAsync(db, orders, ct);
        return orders;
    }

    public async Task<Order?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var order = await db.QuerySingleOrDefaultAsync<Order>(new CommandDefinition(
            $"select {OrderColumns} from orders where id = @id", new { id }, cancellationToken: ct));
        if (order is null)
        {
            return null;
        }

        await LoadItemsAsync(db, [order], ct);
        return order;
    }

    public async Task<Order?> GetByPaymentReferenceAsync(string provider, string reference, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var order = await db.QuerySingleOrDefaultAsync<Order>(new CommandDefinition(
            $"select {OrderColumns} from orders where payment_provider = @provider and payment_reference = @reference",
            new { provider, reference }, cancellationToken: ct));
        if (order is null)
        {
            return null;
        }

        await LoadItemsAsync(db, [order], ct);
        return order;
    }

    public async Task<Order?> GetByNumberAndEmailAsync(string orderNumber, string email, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var order = await db.QuerySingleOrDefaultAsync<Order>(new CommandDefinition(
            $"select {OrderColumns} from orders where order_number = @orderNumber and lower(email) = lower(@email)",
            new { orderNumber, email }, cancellationToken: ct));
        if (order is null)
        {
            return null;
        }

        await LoadItemsAsync(db, [order], ct);
        return order;
    }

    public async Task<IReadOnlyList<Order>> GetRecentAsync(int limit, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var orders = (await db.QueryAsync<Order>(new CommandDefinition(
            $"select {ListColumns} from orders order by created_at desc limit @limit",
            new { limit }, cancellationToken: ct))).ToList();

        // The item rows are loaded, not skipped: OrderSummary derives its item count from them,
        // so leaving Items empty reported every order as containing nothing.
        await LoadItemsAsync(db, orders, ct);
        return orders;
    }

    public async Task<IReadOnlyList<Order>> GetForUserAsync(Guid userId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var orders = (await db.QueryAsync<Order>(new CommandDefinition(
            $"select {ListColumns} from orders where user_id = @userId order by created_at desc",
            new { userId }, cancellationToken: ct))).ToList();

        await LoadItemsAsync(db, orders, ct);
        return orders;
    }
}
