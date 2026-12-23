using System.Collections.Concurrent;
using System.Diagnostics;
using WidgetWorks.Application.Carts.GetCart;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Domain.Users;
using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// Lists load their details in one query, however long they are, and load the same details as before.
/// One query per row is invisible in the results, so the statements are counted as well.
/// </summary>
[Collection(PostgresCollection.Name)]
public class BatchedLoadingTests(PostgresFixture db)
{
    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Earlier than any other suite's, so these are always the most stale.</summary>
    private static readonly DateTimeOffset LongAgo = new(2015, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private OrderRepository Orders => new(db.Connections);

    private WidgetRepository Widgets => new(db.Connections);

    private CartRepository Carts => new(db.Connections, TimeProvider.System);

    public static TheoryData<string> Lists() => ["recent", "mine", "search", "duplicates", "unconfirmed", "stale"];

    [Theory]
    [MemberData(nameof(Lists))]
    public async Task A_list_of_orders_loads_every_item_in_one_query(string list)
    {
        var userId = await GivenUser();
        var email = $"batch-{Guid.NewGuid():N}@example.com";
        var a = await GivenWidget("Aa");
        var m = await GivenWidget("Mm");
        var z = await GivenWidget("Zz");
        var stamp = list == "stale" ? LongAgo : Now;

        // Placed out of order, so the order they come back in is the query's doing.
        var several = await GivenOrder(userId, email, stamp, z, a, m);
        var one = await GivenOrder(userId, email, stamp.AddSeconds(1), m);
        var none = await GivenOrder(userId, email, stamp.AddSeconds(2));
        if (list == "unconfirmed")
        {
            foreach (var order in new[] { several, one, none })
            {
                Assert.True(await Orders.MarkPaymentUnconfirmedAsync(order.Id, "Mock", stamp, CancellationToken.None));
            }
        }

        var (orders, statements) = await Counting(() => list switch
        {
            "recent" => Orders.GetRecentAsync(1000, CancellationToken.None),
            "mine" => Orders.GetForUserAsync(userId, CancellationToken.None),
            "search" => Orders.SearchAsync(email, 50, CancellationToken.None),
            "duplicates" => Orders.GetPossibleDuplicatesAsync(TimeSpan.FromMinutes(5), 1000, CancellationToken.None),
            "unconfirmed" => Orders.GetUnconfirmedPaymentsAsync(1000, CancellationToken.None),
            _ => Orders.GetStaleAwaitingPaymentAsync(LongAgo.AddDays(1), 1000, CancellationToken.None),
        });

        var found = orders.ToDictionary(o => o.Id);
        Assert.Equal([a.Id, m.Id, z.Id], found[several.Id].Items.Select(i => i.WidgetId));
        Assert.All(found[several.Id].Items, i => Assert.Equal(several.Id, i.OrderId));
        Assert.Equal([m.Id], found[one.Id].Items.Select(i => i.WidgetId));
        Assert.Empty(found[none.Id].Items);
        Assert.Equal(1, statements.Count(s => s.Contains("from order_items", StringComparison.Ordinal)));

        await Forget(several, one, none);
    }

    [Fact]
    public async Task A_cart_loads_every_widget_in_one_query_including_those_off_sale()
    {
        var onSale = await GivenWidget("Aa");
        var hidden = await GivenWidget("Mm");
        var archived = await GivenWidget("Zz");
        var cart = await Carts.CreateAsync(null, CancellationToken.None);
        foreach (var (widget, minute) in new[] { (archived, 1), (onSale, 2), (hidden, 3) })
        {
            await Carts.UpsertItemAsync(cart.Id, widget.Id, 2, Now.AddMinutes(minute), CancellationToken.None);
        }

        hidden.IsActive = false;
        await Widgets.UpdateDetailsAsync(hidden, CancellationToken.None);
        await Widgets.ArchiveAsync(archived.Id, Now, CancellationToken.None);

        var (result, statements) = await Counting(() =>
            new GetCartHandler(Carts, Widgets).Handle(new GetCartQuery(cart.Id, null), CancellationToken.None));

        // All three still show, in the order they were added; the two off sale show none available.
        var view = result.Value!;
        Assert.Equal([(archived.Id, 0), (onSale.Id, 50), (hidden.Id, 0)], view.Items.Select(l => (l.WidgetId, l.QuantityAvailable)));
        Assert.Equal(60m, view.Subtotal);
        Assert.Equal(1, statements.Count(s => s.Contains("from widgets", StringComparison.Ordinal)));
    }

    /// <summary>The statements Npgsql ran for <paramref name="action"/>, and nobody else's.</summary>
    private static async Task<(T Result, IReadOnlyCollection<string> Statements)> Counting<T>(Func<Task<T>> action)
    {
        var statements = new ConcurrentQueue<string>();
        using var mine = new Activity("batched-loading").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = ran =>
            {
                if (ran.TraceId == mine.TraceId
                    && (ran.GetTagItem("db.query.text") ?? ran.GetTagItem("db.statement")) is string sql)
                {
                    statements.Enqueue(sql);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var result = await action();
        Assert.NotEmpty(statements);   // or the counts would prove nothing
        return (result, statements);
    }

    /// <summary>Takes these out of the sweeps' reach, because other suites share the database.</summary>
    private async Task Forget(params Order[] orders)
    {
        foreach (var order in orders)
        {
            Assert.True(await Orders.MarkPaidAsync(order.Id, "Mock", "done_" + order.OrderNumber, Now, CancellationToken.None));
        }
    }

    private async Task<Order> GivenOrder(Guid userId, string email, DateTimeOffset at, params Widget[] widgets)
    {
        var order = new Order
        {
            Id = Guid.NewGuid(),
            OrderNumber = "WW-BL-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            UserId = userId,
            Email = email,
            ShipName = "Jane Doe",
            ShipLine1 = "1 Main St",
            ShipCity = "Springfield",
            ShipState = "CA",
            ShipPostalCode = "90210",
            ShippingMethod = "Standard",
            Subtotal = 10m,
            Total = 10m,
            CreatedAt = at,
            UpdatedAt = at,
            Items = widgets.Select(w => new OrderItem
            {
                Id = Guid.NewGuid(),
                WidgetId = w.Id,
                Sku = w.Sku,
                Name = w.Name,
                UnitPrice = 10m,
                Quantity = 1,
                LineSubtotal = 10m,
            }).ToList(),
        };
        Assert.True(await Orders.TryPlaceAsync(order, CancellationToken.None));
        return order;
    }

    private async Task<Widget> GivenWidget(string name)
    {
        var id = Guid.NewGuid();
        var widget = new Widget
        {
            Id = id,
            Sku = $"BL-{id:N}"[..14].ToUpperInvariant(),
            Name = $"{name} {id:N}"[..14],
            Description = "Batched-loading fixture.",
            Price = 10m,
            QuantityOnHand = 50,
            IsActive = true,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        await Widgets.AddAsync(widget, CancellationToken.None);
        return widget;
    }

    private async Task<Guid> GivenUser()
    {
        var id = Guid.NewGuid();
        await new UserRepository(db.Connections).AddAsync(
            new User
            {
                Id = id,
                Email = $"batch-{id:N}@example.com",
                NormalizedEmail = $"BATCH-{id:N}@EXAMPLE.COM",
                Role = UserRoles.Customer,
                SecurityStamp = Guid.NewGuid(),
                CreatedAt = Now,
            },
            CancellationToken.None);
        return id;
    }
}
