using Dapper;
using Npgsql;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// The parts of reserving and releasing stock that only a real database can get wrong: two
/// transactions locking the same rows, the sale of a widget withdrawn a moment earlier, and which
/// abandoned orders the sweep can see.
/// </summary>
[Collection(PostgresCollection.Name)]
public class ReservationSafetyTests(PostgresFixture db)
{
    /// <summary>A year no other suite in this collection writes in, so the sweep query stays ours to assert on.</summary>
    private static readonly DateTimeOffset Then = new(2017, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private OrderRepository Orders => new(db.Connections);

    private WidgetRepository Widgets => new(db.Connections);

    private async Task<Widget> GivenWidget(int onHand)
    {
        var widget = new Widget
        {
            Id = Guid.NewGuid(),
            Sku = "RS-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            Name = "Widget " + Guid.NewGuid().ToString("N")[..6],
            Description = "Reservation fixture.",
            Price = 10m,
            QuantityOnHand = onHand,
            IsActive = true,
            CreatedAt = Then,
            UpdatedAt = Then,
        };
        await Widgets.AddAsync(widget, CancellationToken.None);
        return widget;
    }

    private static Order OrderFor(IEnumerable<Widget> widgets, string? provider = null) => new()
    {
        Id = Guid.NewGuid(),
        OrderNumber = "WW-RS-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
        Email = "jane@example.com",
        ShipName = "Jane Doe",
        ShipLine1 = "1 Main St",
        ShipCity = "Springfield",
        ShipState = "CA",
        ShipPostalCode = "90210",
        ShippingMethod = "Standard",
        TaxState = "CA",
        Total = 10m,
        Status = OrderStatus.Pending,
        PaymentProvider = provider,
        CreatedAt = Then,
        UpdatedAt = Then,
        Items = widgets.Select(w => new OrderItem
        {
            Id = Guid.NewGuid(),
            WidgetId = w.Id,
            Sku = w.Sku,
            Name = w.Name,
            UnitPrice = w.Price,
            Quantity = 1,
            LineSubtotal = w.Price,
        }).ToList(),
    };

    [Theory]
    [InlineData("place")]
    [InlineData("fail")]
    [InlineData("ship")]
    [InlineData("refund")]
    public async Task Every_stock_movement_locks_widgets_in_one_agreed_order(string movement)
    {
        // Two orders holding the same widgets in opposite order deadlock if each locks them as listed.
        // Racing many orders shows that only sometimes, and slowly, so this looks at the order itself:
        // with the first widget held by someone else, an order that lists it last must be waiting for
        // it without having locked any of the others.
        var widgets = new List<Widget>();
        for (var i = 0; i < 4; i++)
        {
            widgets.Add(await GivenWidget(onHand: 10));
        }

        var ids = widgets.Select(w => w.Id).ToArray();
        await using var other = new NpgsqlConnection(db.ConnectionString);
        await other.OpenAsync();
        var first = await other.ExecuteScalarAsync<Guid>("select id from widgets where id = any(@ids) order by id limit 1", new { ids });
        var order = OrderFor(widgets.OrderBy(w => w.Id == first));

        if (movement != "place")
        {
            Assert.True(await Orders.TryPlaceAsync(order, CancellationToken.None));
        }

        if (movement is "ship" or "refund")
        {
            Assert.True(await Orders.MarkPaidAsync(order.Id, "Mock", "ref_" + order.OrderNumber, Then, CancellationToken.None));
        }

        order.Status = movement == "ship" ? OrderStatus.Shipped : order.Status;

        // Act - someone else has the first widget, and the movement starts.
        await using var hold = await other.BeginTransactionAsync();
        await other.ExecuteAsync("select id from widgets where id = @first for no key update", new { first }, hold);
        var moving = movement switch
        {
            "place" => Orders.TryPlaceAsync(order, CancellationToken.None),
            "fail" => Orders.MarkPaymentFailedAsync(order, "test", Then, CancellationToken.None),
            "ship" => Orders.UpdateStatusAsync(order, OrderStatus.Paid, Then, CancellationToken.None),
            _ => Orders.RecordRefundAsync(order.Id, OrderStatus.Paid, 0m, order.Total, true, Then, CancellationToken.None),
        };
        await WaitUntilBlockedAsync();

        // Assert - the other three are still free for anyone to take.
        await using (var probe = new NpgsqlConnection(db.ConnectionString))
        {
            var free = await probe.QueryAsync<Guid>(
                "select id from widgets where id = any(@ids) and id <> @first for no key update skip locked", new { ids, first });
            Assert.Equal(3, free.Count());
        }

        await hold.RollbackAsync();
        Assert.True(await moving);
    }

    /// <summary>Returns once a session in this database is waiting for a row someone else has locked.</summary>
    private async Task WaitUntilBlockedAsync()
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (await connection.ExecuteScalarAsync<bool>(
                "select exists (select 1 from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock')"))
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail("Nothing ever waited for the held widget.");
    }

    [Fact]
    public async Task An_order_that_is_short_of_one_widget_takes_none_of_the_others()
    {
        var plenty = await GivenWidget(onHand: 5);
        var none = await GivenWidget(onHand: 0);

        var order = OrderFor([plenty, none]);

        Assert.False(await Orders.TryPlaceAsync(order, CancellationToken.None));
        Assert.Equal(0, (await Widgets.GetByIdAsync(plenty.Id, CancellationToken.None))!.QuantityReserved);
        Assert.Null(await Orders.GetByIdAsync(order.Id, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_widget_withdrawn_from_sale_reserves_nothing(bool archived)
    {
        var widget = await GivenWidget(onHand: 5);
        if (archived)
        {
            await Widgets.ArchiveAsync(widget.Id, Then, CancellationToken.None);
        }
        else
        {
            widget.IsActive = false;
            await Widgets.UpdateDetailsAsync(widget, CancellationToken.None);
        }

        Assert.False(await Orders.TryPlaceAsync(OrderFor([widget]), CancellationToken.None));
        Assert.Equal(0, (await Widgets.GetByIdAsync(widget.Id, CancellationToken.None))!.QuantityReserved);
    }

    [Fact]
    public async Task An_order_left_Pending_by_a_crash_is_visible_to_the_sweep_with_what_it_needs()
    {
        var widget = await GivenWidget(onHand: 5);
        var abandoned = OrderFor([widget], provider: "Stripe");
        var recent = OrderFor([widget]);
        recent.UpdatedAt = Then.AddDays(2);
        Assert.True(await Orders.TryPlaceAsync(abandoned, CancellationToken.None));
        Assert.True(await Orders.TryPlaceAsync(recent, CancellationToken.None));

        var stale = await Orders.GetStaleAwaitingPaymentAsync(Then.AddDays(1), 500, CancellationToken.None);

        // Its items, because stock is released line by line; and the provider it was about to be
        // charged at, because that decides whether the sweep may fail it or has to ask first.
        var found = Assert.Single(stale, o => o.Id == abandoned.Id);
        Assert.Equal(widget.Id, Assert.Single(found.Items).WidgetId);
        Assert.Equal("Stripe", found.PaymentProvider);

        // A checkout still inside the window may simply be running.
        Assert.DoesNotContain(stale, o => o.Id == recent.Id);
    }
}
