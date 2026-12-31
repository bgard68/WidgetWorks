using System.Data;
using Dapper;
using WidgetWorks.Domain.Orders;

namespace WidgetWorks.Infrastructure.Persistence;

/// <summary>What more than one repository has to agree on about orders, so that neither can fall behind the other.</summary>
internal static class OrderRows
{
    /// <summary>
    /// The statuses in which an order has its cart: it may still be paid, or has been. The same as
    /// ux_orders_live_cart, which is why a cart never has more than one.
    /// </summary>
    internal static readonly string[] Live = [OrderStatus.Pending, OrderStatus.AwaitingPayment, OrderStatus.Paid];

    /// <summary>
    /// Makes an update of orders delete the carts of the orders it changed, in the same statement, so
    /// that goods which are paid for, or may be, are never left in a basket to be bought again. Returns
    /// the number of orders, not of carts: a cart may have gone already.
    /// </summary>
    internal static string TakingTheCart(string updateOrders)
        => $@"with changed as ({updateOrders} returning cart_id),
                   taken as (delete from carts where id in (select cart_id from changed))
              select count(*) from changed";

    /// <summary>
    /// What a list of orders needs. It leaves out the address, tax state and shipping method: no list
    /// shows them, and a shopper typed them, so their size is not ours. A hundred orders carrying
    /// megabytes each would otherwise be held in memory at once.
    /// </summary>
    internal const string ListColumns =
        "id, order_number, user_id, email, subtotal, shipping, tax_rate, tax, total, status, payment_provider, payment_reference, tracking_number, payment_unconfirmed_at, late_payment_at, refunded_total, is_protected, created_at, updated_at";

    internal const string ItemColumns =
        "id, order_id, widget_id, sku, name, unit_price, quantity, line_subtotal";

    /// <summary>
    /// Fills in the line items for a batch of orders, in one query however many there are. An order
    /// with no items gets an empty list.
    /// </summary>
    internal static async Task LoadItemsAsync(IDbConnection db, List<Order> orders, CancellationToken ct, string columns = ItemColumns)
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
}
