using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Checkout.ReleaseStale;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Domain.Users;
using WidgetWorks.Infrastructure.Hosting;
using WidgetWorks.Infrastructure.Payments;
using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// The query the reservation sweep runs, against real PostgreSQL.
///
/// The sweep's policy is proven against a fake in the unit suite; what a fake cannot prove is that
/// the SQL underneath it selects the same rows. This is the only thing standing between an abandoned
/// checkout and stock held forever, and every part of it is a place to be wrong: the status filter,
/// the strict &lt; on the cutoff, the oldest-first ordering that decides who gets released when a
/// backlog exceeds one batch, and the per-order item load the release itself depends on.
///
/// Every order here is stamped in a 2019 window no other suite uses, so the assertions hold whatever
/// else has been written to the shared database and in whatever order the suites run.
/// </summary>
[Collection(PostgresCollection.Name)]
public class StaleReservationQueryTests(PostgresFixture db)
{
    private static readonly DateTimeOffset Cutoff = new(2019, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private OrderRepository Orders => new(db.Connections);

    private WidgetRepository Widgets => new(db.Connections);

    private async Task<Widget> GivenWidget(int onHand)
    {
        var widget = new Widget
        {
            Id = Guid.NewGuid(),
            Sku = "SW-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            Name = "Widget " + Guid.NewGuid().ToString("N")[..6],
            Description = "Stale-sweep fixture.",
            Price = 10m,
            QuantityOnHand = onHand,
            QuantityReserved = 0,
            IsActive = true,
            CreatedAt = Cutoff,
            UpdatedAt = Cutoff,
        };
        await Widgets.AddAsync(widget, CancellationToken.None);
        return widget;
    }

    private static Order OrderFor(Widget widget, int quantity) => new()
    {
        Id = Guid.NewGuid(),
        OrderNumber = "WW-SW-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
        Email = "jane@example.com",
        ShipName = "Jane Doe",
        ShipLine1 = "1 Main St",
        ShipCity = "Springfield",
        ShipState = "CA",
        ShipPostalCode = "90210",
        ShipCountry = "US",
        Subtotal = widget.Price * quantity,
        ShippingMethod = "Standard",
        Shipping = 6.99m,
        TaxState = "CA",
        TaxRate = 0.0725m,
        Tax = 1.45m,
        Total = (widget.Price * quantity) + 6.99m + 1.45m,
        Status = OrderStatus.Pending,
        CreatedAt = Cutoff,
        UpdatedAt = Cutoff,
        Items =
        [
            new OrderItem
            {
                Id = Guid.NewGuid(),
                WidgetId = widget.Id,
                Sku = widget.Sku,
                Name = widget.Name,
                UnitPrice = widget.Price,
                Quantity = quantity,
                LineSubtotal = widget.Price * quantity,
            },
        ],
    };

    /// <summary>Places an order holding stock and parks it in AwaitingPayment as of <paramref name="updatedAt"/>.</summary>
    private async Task<Order> GivenOrderAwaitingPaymentSince(Widget widget, int quantity, DateTimeOffset updatedAt)
    {
        var order = OrderFor(widget, quantity);
        await Orders.TryPlaceAsync(order, CancellationToken.None);
        await Orders.MarkAwaitingPaymentAsync(
            order.Id, "Mock", "pi_" + order.OrderNumber, updatedAt, CancellationToken.None);
        return order;
    }

    [Fact]
    public async Task GetStaleAwaitingPayment_SeveralOrdersPastTheCutoff_ReturnsOldestFirstWithItemsLoaded()
    {
        // Arrange — two abandoned checkouts, the second parked a day after the first.
        var widget = await GivenWidget(onHand: 20);
        var oldest = await GivenOrderAwaitingPaymentSince(widget, 2, new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var newer = await GivenOrderAwaitingPaymentSince(widget, 3, new DateTimeOffset(2019, 1, 2, 0, 0, 0, TimeSpan.Zero));

        // Act
        var stale = await Orders.GetStaleAwaitingPaymentAsync(Cutoff, limit: 50, CancellationToken.None);

        // Assert — oldest first, because a backlog longer than one batch must drain in the order it
        // formed rather than starving the orders that have waited longest.
        //
        // Narrowed to this test's own two orders because the cutoff is open-ended backwards: every
        // order any other test in this collection parked earlier also qualifies. Filtering preserves
        // the query's sequence, so this still proves the ordering the sweep depends on.
        var ours = new[] { oldest.OrderNumber, newer.OrderNumber };
        var mine = stale.Where(o => ours.Contains(o.OrderNumber)).ToList();
        Assert.Equal([oldest.OrderNumber, newer.OrderNumber], mine.Select(o => o.OrderNumber));

        // The release hands stock back line by line, so an order arriving without its items would
        // silently release nothing while still being counted as swept.
        var loaded = mine[0];
        Assert.Equal(widget.Id, Assert.Single(loaded.Items).WidgetId);
        Assert.Equal(2, loaded.Items[0].Quantity);
        Assert.Equal(widget.Sku, loaded.Items[0].Sku);
        Assert.Equal(OrderStatus.AwaitingPayment, loaded.Status);
    }

    /// <summary>An order whose every shopper-typed field is far larger than anything genuine.</summary>
    private async Task<Order> GivenOversizedOrder(Widget widget, DateTimeOffset updatedAt)
    {
        var huge = new string('x', 2_000_000);
        var order = OrderFor(widget, 1);
        order.ShipName = huge;
        order.ShipLine1 = huge;
        order.ShipLine2 = huge;
        order.ShipCity = huge;
        order.ShipState = huge;
        order.ShipPostalCode = huge;
        order.ShipCountry = huge;
        order.ShippingMethod = huge;
        order.TaxState = huge;
        await Orders.TryPlaceAsync(order, CancellationToken.None);
        await Orders.MarkAwaitingPaymentAsync(order.Id, "Mock", "pi_" + order.OrderNumber, updatedAt, CancellationToken.None);
        return order;
    }

    private static void AssertNoShopperText(IEnumerable<Order> orders, Guid id)
    {
        var loaded = Assert.Single(orders, o => o.Id == id);
        Assert.All(
            new[]
            {
                loaded.ShipName, loaded.ShipLine1, loaded.ShipLine2, loaded.ShipCity, loaded.ShipState,
                loaded.ShipPostalCode, loaded.ShipCountry, loaded.ShippingMethod, loaded.TaxState,
            },
            text => Assert.True((text ?? string.Empty).Length < 100, "A list query loaded text it does not use."));
        Assert.NotEmpty(loaded.Items);
    }

    [Fact]
    public async Task A_stale_order_with_oversized_text_is_released_along_with_everyone_elses()
    {
        var widget = await GivenWidget(onHand: 20);
        var oversized = await GivenOversizedOrder(widget, new DateTimeOffset(2019, 2, 1, 0, 0, 0, TimeSpan.Zero));
        var honest = await GivenOrderAwaitingPaymentSince(widget, 4, new DateTimeOffset(2019, 2, 2, 0, 0, 0, TimeSpan.Zero));

        // A hundred of these at once is what ran the process out of memory, so what matters is that
        // the text never leaves the database, not that one copy of it happens to fit.
        var stale = await Orders.GetStaleAwaitingPaymentAsync(Cutoff, limit: 1000, CancellationToken.None);
        AssertNoShopperText(stale, oversized.Id);
        Assert.Empty(stale.Single(o => o.Id == oversized.Id).Email);

        using var signal = new ReconciliationSignal(NullLogger<ReconciliationSignal>.Instance);
        var sweep = new ReleaseStaleReservationsHandler(
            Orders,
            new MockPaymentGateway(),
            signal,
            new FakeTimeProvider(Cutoff),
            new ReservationOptions { BatchSize = 1000 },
            NullLogger<ReleaseStaleReservationsHandler>.Instance);
        await sweep.Handle(CancellationToken.None);

        Assert.Equal(0, (await Widgets.GetByIdAsync(widget.Id, CancellationToken.None))!.QuantityReserved);
        Assert.Equal(OrderStatus.PaymentFailed, (await Orders.GetByIdAsync(honest.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task No_order_list_loads_the_address_text_it_never_shows()
    {
        var widget = await GivenWidget(onHand: 20);
        var recently = DateTimeOffset.UtcNow.AddYears(1);   // newest of all, so the recent list is sure to hold it
        var email = $"lists-{Guid.NewGuid():N}@example.com";
        var userId = Guid.NewGuid();
        await new UserRepository(db.Connections).AddAsync(
            new User
            {
                Id = userId,
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                PasswordHash = "hash",
                Role = UserRoles.Customer,
                SecurityStamp = Guid.NewGuid(),
                CreatedAt = Cutoff,
            },
            CancellationToken.None);

        async Task<Order> PlaceAsync()
        {
            var order = OrderFor(widget, 1);
            order.UserId = userId;
            order.Email = email;
            order.CreatedAt = recently;
            order.ShipLine1 = order.ShipState = order.TaxState = order.ShippingMethod = new string('x', 500_000);
            await Orders.TryPlaceAsync(order, CancellationToken.None);
            return order;
        }

        var first = await PlaceAsync();
        await PlaceAsync();
        await Orders.MarkPaymentUnconfirmedAsync(first.Id, "Mock", Cutoff, CancellationToken.None);

        AssertNoShopperText(await Orders.GetRecentAsync(50, CancellationToken.None), first.Id);
        AssertNoShopperText(await Orders.GetForUserAsync(userId, CancellationToken.None), first.Id);
        AssertNoShopperText(await Orders.SearchAsync(email, 50, CancellationToken.None), first.Id);
        AssertNoShopperText(await Orders.GetUnconfirmedPaymentsAsync(1000, CancellationToken.None), first.Id);
        AssertNoShopperText(await Orders.GetPossibleDuplicatesAsync(TimeSpan.FromMinutes(1), 1000, CancellationToken.None), first.Id);
    }

    [Fact]
    public async Task GetStaleAwaitingPayment_OrdersInsideTheWindowOrAlreadySettled_AreLeftAlone()
    {
        // Arrange — one genuinely abandoned order, against the two kinds of order that must never be
        // swept: one still inside its payment window, and one whose webhook already landed.
        var widget = await GivenWidget(onHand: 20);
        var abandoned = await GivenOrderAwaitingPaymentSince(widget, 2, new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var stillWaiting = await GivenOrderAwaitingPaymentSince(widget, 2, new DateTimeOffset(2019, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var settled = await GivenOrderAwaitingPaymentSince(widget, 2, new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await Orders.MarkPaidAsync(
            settled.Id, "Mock", "pi_" + settled.OrderNumber, new DateTimeOffset(2019, 1, 1, 0, 0, 0, TimeSpan.Zero), CancellationToken.None);

        // Act
        var stale = await Orders.GetStaleAwaitingPaymentAsync(Cutoff, limit: 50, CancellationToken.None);

        // Assert — sweeping either of the others would release stock a customer has paid for, or is
        // still in the middle of paying for.
        var numbers = stale.Select(o => o.OrderNumber).ToList();
        Assert.Contains(abandoned.OrderNumber, numbers);
        Assert.DoesNotContain(stillWaiting.OrderNumber, numbers);
        Assert.DoesNotContain(settled.OrderNumber, numbers);
    }

    [Fact]
    public async Task GetStaleAwaitingPayment_MoreStaleOrdersThanTheLimit_ReturnsOnlyTheOldestBatch()
    {
        // Arrange — three abandoned orders and a batch size of two, the case the BatchSize option
        // exists for: a bad day must not turn one sweep into a long transaction storm.
        //
        // Stamped in 2001, older than anything any other suite writes, so "the oldest two" is these
        // and the limit can be asserted on the query's own result rather than a filtered copy.
        var widget = await GivenWidget(onHand: 20);
        var first = await GivenOrderAwaitingPaymentSince(widget, 1, new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var second = await GivenOrderAwaitingPaymentSince(widget, 1, new DateTimeOffset(2001, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var third = await GivenOrderAwaitingPaymentSince(widget, 1, new DateTimeOffset(2001, 1, 3, 0, 0, 0, TimeSpan.Zero));

        // Act
        var stale = await Orders.GetStaleAwaitingPaymentAsync(
            new DateTimeOffset(2001, 6, 1, 0, 0, 0, TimeSpan.Zero), limit: 2, CancellationToken.None);

        // Assert — the limit takes the oldest two and leaves the third for the next pass.
        Assert.Equal([first.OrderNumber, second.OrderNumber], stale.Select(o => o.OrderNumber));
        Assert.DoesNotContain(third.OrderNumber, stale.Select(o => o.OrderNumber));
    }
}
