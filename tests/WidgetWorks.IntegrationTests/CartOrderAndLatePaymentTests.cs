using Dapper;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// The rules the database keeps for a cart's one live order, an interrupted charge and a late payment.
/// </summary>
[Collection(PostgresCollection.Name)]
public class CartOrderAndLatePaymentTests(PostgresFixture db)
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private OrderRepository Orders => new(db.Connections);

    private PaymentFollowUpRepository FollowUps => new(db.Connections);

    private CartRepository Carts => new(db.Connections, TimeProvider.System);

    private WidgetRepository Widgets => new(db.Connections);

    private async Task<Widget> GivenWidgetAsync()
    {
        var id = Guid.NewGuid();
        var widget = new Widget
        {
            Id = id,
            Sku = "IT-" + id.ToString("N")[..8].ToUpperInvariant(),
            Name = "Widget " + id.ToString("N")[..6],
            Description = "Integration fixture.",
            Price = 10m,
            QuantityOnHand = 100,
            IsActive = true,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        await Widgets.AddAsync(widget, CancellationToken.None);
        return widget;
    }

    private static Order OrderFor(Widget widget, Guid? cartId, string? provider = null, DateTimeOffset? at = null)
    {
        var id = Guid.NewGuid();
        return new Order
        {
            Id = id,
            OrderNumber = "WW-IT-" + id.ToString("N")[..12].ToUpperInvariant(),
            CartId = cartId,
            Email = $"cart-{id:N}@example.com",
            ShipName = "Jane Doe",
            ShipLine1 = "1 Main St",
            ShipCity = "Springfield",
            ShipState = "CA",
            ShipPostalCode = "90001",
            ShipCountry = "US",
            Subtotal = 20m,
            ShippingMethod = "Standard",
            TaxState = "CA",
            Total = 20m,
            Status = OrderStatus.Pending,
            PaymentProvider = provider,
            CreatedAt = at ?? Now,
            UpdatedAt = at ?? Now,
            Items = [new OrderItem { Id = Guid.NewGuid(), OrderId = id, WidgetId = widget.Id, Sku = widget.Sku, Name = widget.Name, UnitPrice = 10m, Quantity = 2, LineSubtotal = 20m }],
        };
    }

    private async Task<Guid> GivenCartAsync()
        => (await Carts.CreateAsync(null, CancellationToken.None)).Id;

    private async Task<int> ReservedAsync(Widget widget)
        => (await Widgets.GetByIdAsync(widget.Id, CancellationToken.None))!.QuantityReserved;

    private async Task<Order> StoredAsync(Order order)
        => (await Orders.GetByIdAsync(order.Id, CancellationToken.None))!;

    [Fact]
    public async Task Of_many_checkouts_of_one_cart_at_once_only_one_places_an_order()
    {
        var widget = await GivenWidgetAsync();
        var cartId = await GivenCartAsync();

        var placed = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(
            () => Orders.TryPlaceAsync(OrderFor(widget, cartId), CancellationToken.None))));

        Assert.Single(placed, p => p);
        Assert.Equal(2, await ReservedAsync(widget));
        Assert.StartsWith("WW-IT-", await Orders.GetLiveOrderNumberAsync(cartId, CancellationToken.None));
    }

    [Fact]
    public async Task A_cart_stays_taken_while_its_order_may_be_paid_and_is_freed_when_the_payment_fails()
    {
        var widget = await GivenWidgetAsync();
        var cartId = await GivenCartAsync();
        var first = OrderFor(widget, cartId);
        Assert.True(await Orders.TryPlaceAsync(first, CancellationToken.None));

        await Orders.MarkAwaitingPaymentAsync(first.Id, "Stripe", $"pi_{first.Id:N}", Now, CancellationToken.None);
        Assert.False(await Orders.TryPlaceAsync(OrderFor(widget, cartId), CancellationToken.None));
        Assert.Equal(first.OrderNumber, await Orders.GetLiveOrderNumberAsync(cartId, CancellationToken.None));

        await Orders.MarkPaymentFailedAsync(first, "declined", Now, CancellationToken.None);
        Assert.Null(await Orders.GetLiveOrderNumberAsync(cartId, CancellationToken.None));

        var second = OrderFor(widget, cartId);
        Assert.True(await Orders.TryPlaceAsync(second, CancellationToken.None));
        Assert.True(await Orders.MarkPaidAsync(second.Id, "Stripe", $"pi_{second.Id:N}", Now, CancellationToken.None));
        Assert.False(await Orders.TryPlaceAsync(OrderFor(widget, cartId), CancellationToken.None));
        Assert.Equal(second.OrderNumber, await Orders.GetLiveOrderNumberAsync(cartId, CancellationToken.None));
        Assert.Equal(2, await ReservedAsync(widget));

        // The first order's payment turns up after all. Giving it back must not trip over the second.
        Assert.True(await FollowUps.RecordLatePaymentAsync(first.Id, Now, CancellationToken.None));
        Assert.True(await Orders.RecordRefundAsync(
            first.Id, OrderStatus.PaymentFailed, 0m, first.Total, fullyRefunded: true, Now, CancellationToken.None));
        Assert.Equal(OrderStatus.Refunded, (await StoredAsync(first)).Status);
        Assert.Equal(2, await ReservedAsync(widget));   // the second order's, untouched
    }

    [Fact]
    public async Task Orders_that_name_no_cart_do_not_get_in_each_others_way()
    {
        var widget = await GivenWidgetAsync();

        Assert.True(await Orders.TryPlaceAsync(OrderFor(widget, cartId: null), CancellationToken.None));
        Assert.True(await Orders.TryPlaceAsync(OrderFor(widget, cartId: null), CancellationToken.None));
    }

    [Fact]
    public async Task Paying_an_order_deletes_its_cart_and_a_declined_repeat_deletes_nothing()
    {
        var widget = await GivenWidgetAsync();
        var cart = await Carts.CreateAsync(null, CancellationToken.None);
        await Carts.UpsertItemAsync(cart.Id, widget.Id, 2, Now, CancellationToken.None);
        var other = await Carts.CreateAsync(null, CancellationToken.None);
        var order = OrderFor(widget, cart.Id);
        await Orders.TryPlaceAsync(order, CancellationToken.None);

        Assert.True(await Orders.MarkPaidAsync(order.Id, "Stripe", $"pi_{order.Id:N}", Now, CancellationToken.None));

        Assert.Null(await Carts.GetAsync(cart.Id, CancellationToken.None));
        Assert.NotNull(await Carts.GetAsync(other.Id, CancellationToken.None));
        Assert.False(await Orders.MarkPaidAsync(order.Id, "Stripe", "pi_again", Now, CancellationToken.None));
    }

    [Fact]
    public async Task Only_a_charge_that_began_long_enough_ago_is_taken_to_be_interrupted()
    {
        var widget = await GivenWidgetAsync();
        var old = OrderFor(widget, await GivenCartAsync(), "Stripe", Now.AddMinutes(-10));
        var recent = OrderFor(widget, await GivenCartAsync(), "Stripe", Now.AddMinutes(-1));
        var neverCharged = OrderFor(widget, null, provider: null, Now.AddMinutes(-10));
        foreach (var order in new[] { old, recent, neverCharged })
        {
            await Orders.TryPlaceAsync(order, CancellationToken.None);
        }

        var found = await FollowUps.MarkInterruptedUnconfirmedAsync(Now.AddMinutes(-6), Now, CancellationToken.None);

        // At least, because the database is shared with the other tests.
        Assert.True(found.Marked >= 1);
        Assert.True(found.StillRecent >= 1);
        Assert.Equal((OrderStatus.AwaitingPayment, (DateTimeOffset?)Now), await StateAsync(old));
        Assert.Equal((OrderStatus.Pending, null), await StateAsync(recent));
        Assert.Equal((OrderStatus.Pending, null), await StateAsync(neverCharged));
        Assert.Equal("Stripe", (await StoredAsync(old)).PaymentProvider);

        // The provider may never have heard of the old order, so its cart must not wait for an answer.
        Assert.Null(await Carts.GetAsync(old.CartId!.Value, CancellationToken.None));
        Assert.NotNull(await Carts.GetAsync(recent.CartId!.Value, CancellationToken.None));
        Assert.Equal(old.OrderNumber, await Orders.GetLiveOrderNumberAsync(old.CartId.Value, CancellationToken.None));
    }

    [Fact]
    public async Task An_unconfirmed_charge_takes_the_cart_with_it()
    {
        var widget = await GivenWidgetAsync();
        var order = OrderFor(widget, await GivenCartAsync());
        await Orders.TryPlaceAsync(order, CancellationToken.None);

        Assert.True(await Orders.MarkPaymentUnconfirmedAsync(order.Id, "Stripe", Now, CancellationToken.None));

        Assert.Null(await Carts.GetAsync(order.CartId!.Value, CancellationToken.None));
    }

    [Fact]
    public async Task An_order_is_not_placed_for_a_cart_that_has_gone()
    {
        var widget = await GivenWidgetAsync();
        var order = OrderFor(widget, Guid.NewGuid());

        Assert.False(await Orders.TryPlaceAsync(order, CancellationToken.None));

        Assert.Null(await Orders.GetByIdAsync(order.Id, CancellationToken.None));
        Assert.Equal(0, await ReservedAsync(widget));
    }

    private async Task<(string, DateTimeOffset?)> StateAsync(Order order)
    {
        var stored = await StoredAsync(order);
        return (stored.Status, stored.PaymentUnconfirmedAt);
    }

    [Fact]
    public async Task An_order_already_waiting_for_its_payment_can_become_unconfirmed_and_keeps_its_reference()
    {
        var widget = await GivenWidgetAsync();
        var order = OrderFor(widget, null);
        await Orders.TryPlaceAsync(order, CancellationToken.None);
        await Orders.MarkAwaitingPaymentAsync(order.Id, "Stripe", $"pi_{order.Id:N}", Now, CancellationToken.None);

        Assert.True(await Orders.MarkPaymentUnconfirmedAsync(order.Id, "Stripe", Now, CancellationToken.None));

        var stored = await StoredAsync(order);
        Assert.Equal($"pi_{order.Id:N}", stored.PaymentReference);
        Assert.Equal(Now, stored.PaymentUnconfirmedAt);
    }

    [Fact]
    public async Task The_sweep_is_given_the_reference_it_needs_to_call_the_payment_off()
    {
        var widget = await GivenWidgetAsync();
        var order = OrderFor(widget, null, at: Now.AddYears(-8));
        await Orders.TryPlaceAsync(order, CancellationToken.None);
        await Orders.MarkAwaitingPaymentAsync(order.Id, "Stripe", $"pi_{order.Id:N}", Now.AddYears(-8), CancellationToken.None);

        var stale = await Orders.GetStaleAwaitingPaymentAsync(Now.AddYears(-7), 1000, CancellationToken.None);

        Assert.Equal($"pi_{order.Id:N}", stale.Single(o => o.Id == order.Id).PaymentReference);
        await Orders.MarkPaymentFailedAsync(order, "tidied", Now, CancellationToken.None);
    }

    [Fact]
    public async Task A_late_payment_is_recorded_once_and_only_for_a_failed_order()
    {
        var widget = await GivenWidgetAsync();
        var order = OrderFor(widget, null);
        await Orders.TryPlaceAsync(order, CancellationToken.None);
        Assert.False(await FollowUps.RecordLatePaymentAsync(order.Id, Now, CancellationToken.None));

        await Orders.MarkPaymentFailedAsync(order, "expired", Now, CancellationToken.None);
        var recorded = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
            () => FollowUps.RecordLatePaymentAsync(order.Id, Now, CancellationToken.None))));

        Assert.Single(recorded, r => r);
        var listed = (await FollowUps.GetLatePaymentsAsync(1000, CancellationToken.None)).Single(o => o.Id == order.Id);
        Assert.Equal(Now, listed.LatePaymentAt);
        Assert.Equal(2, listed.UnitCount);

        // A refund reads the order through a longer column list, and is refused if that leaves this out.
        var stored = await StoredAsync(order);
        Assert.Equal(Now, stored.LatePaymentAt);
        Assert.True(stored.CanBeRefunded);

        await Orders.RecordRefundAsync(order.Id, OrderStatus.PaymentFailed, 0m, order.Total, true, Now, CancellationToken.None);
        Assert.DoesNotContain(await FollowUps.GetLatePaymentsAsync(1000, CancellationToken.None), o => o.Id == order.Id);
    }
}
