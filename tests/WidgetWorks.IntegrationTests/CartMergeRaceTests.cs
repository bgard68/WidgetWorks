using Dapper;
using Npgsql;
using WidgetWorks.Application.Carts;
using WidgetWorks.Application.Carts.AddItem;
using WidgetWorks.Application.Carts.Merge;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Domain.Users;
using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// Merging a guest cart while something else happens to either cart. Whatever the order, every item
/// ends up counted once, or whoever added it is told that it was not.
///
/// The overlap is forced, not hoped for: a test holds a lock that stops the merge at a chosen point,
/// and lets go once the other request is waiting too, or has finished.
/// </summary>
[Collection(PostgresCollection.Name)]
public class CartMergeRaceTests(PostgresFixture db)
{
    // Which row a test holds is what decides where the merge stops.
    private const string BeforeLockingTheGuestCart = "select 1 from carts where id = @id for key share";
    private const string BeforeReadingTheLines = "select 1 from cart_items where cart_id = @id for update";
    private const string WhileInsertingTheLine = "select 1 from widgets where id = @id for update";

    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private WidgetRepository Widgets => new(db.Connections);

    private CartRepository Carts => new(db.Connections, TimeProvider.System);

    private OrderRepository Orders => new(db.Connections);

    [Fact]
    public async Task Merging_your_own_cart_leaves_it_as_it_was()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var mine = await GivenCart(userId, (widget, 2));
        var before = await Carts.GetAsync(mine, CancellationToken.None);

        var result = await Merge(userId, mine);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(mine, result.Value!.Id);
        await AssertCartHolds(userId, (widget, 2));
        Assert.Equal(before!.UpdatedAt, (await Carts.GetAsync(mine, CancellationToken.None))!.UpdatedAt);
    }

    [Fact]
    public async Task Two_merges_of_one_guest_cart_count_it_once()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        await GivenCart(userId, (widget, 1));
        var guest = await GivenCart(null, (widget, 2));

        await using var held = await HoldAsync(BeforeLockingTheGuestCart, guest);
        var first = await StartAsync(() => Merge(userId, guest));
        var second = await StartAsync(() => Merge(userId, guest));
        Assert.False(first.IsCompleted || second.IsCompleted, "The merges did not overlap.");
        await held.DisposeAsync();

        // The one that finds the guest cart gone answers with the cart the other has just filled.
        foreach (var result in await Task.WhenAll(first, second).WaitAsync(Patience))
        {
            Assert.True(result.IsSuccess, result.Error);
            Assert.Equal(3, Assert.Single(result.Value!.Items).Quantity);
        }

        await AssertCartHolds(userId, (widget, 3));
        Assert.Null(await Carts.GetAsync(guest, CancellationToken.None));
    }

    [Fact]
    public async Task Two_guest_carts_merged_into_one_at_once_both_count()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var mine = await GivenCart(userId, (widget, 1));
        var phone = await GivenCart(null, (widget, 2));
        var laptop = await GivenCart(null, (widget, 3));

        await using var held = await HoldAsync(BeforeReadingTheLines, mine);
        var first = await StartAsync(() => Merge(userId, phone));
        var second = await StartAsync(() => Merge(userId, laptop));
        Assert.False(first.IsCompleted || second.IsCompleted, "The merges did not overlap.");
        await held.DisposeAsync();

        Assert.All(await Task.WhenAll(first, second).WaitAsync(Patience), r => Assert.True(r.IsSuccess, r.Error));
        await AssertCartHolds(userId, (widget, 6));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_merge_and_an_add_to_the_same_line_both_count(bool addFirst)
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var mine = await GivenCart(userId, (widget, 1));
        var guest = await GivenCart(null, (widget, 2));
        Func<Task<Result<CartView>>> add = () => Add(mine, userId, widget, 3);
        Func<Task<Result<CartView>>> merge = () => Merge(userId, guest);

        // Both wait for the line, and get it in the order they asked.
        await using var held = await HoldAsync(BeforeReadingTheLines, mine);
        var first = await StartAsync(addFirst ? add : merge);
        var second = await StartAsync(addFirst ? merge : add);
        Assert.False(first.IsCompleted || second.IsCompleted, "The merge and the add did not overlap.");
        await held.DisposeAsync();

        Assert.All(await Task.WhenAll(first, second).WaitAsync(Patience), r => Assert.True(r.IsSuccess, r.Error));
        await AssertCartHolds(userId, (widget, 6));
    }

    [Fact]
    public async Task A_line_that_reaches_the_shoppers_cart_during_the_merge_is_added_to_not_replaced()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var mine = await GivenCart(userId);
        var guest = await GivenCart(null, (widget, 2));

        // The add has written its line but not committed it, so the merge cannot have seen it.
        await using var held = await HoldAsync(WhileInsertingTheLine, widget);
        var add = await StartAsync(() => Add(mine, userId, widget, 3));
        var merge = await StartAsync(() => Merge(userId, guest));
        Assert.False(add.IsCompleted || merge.IsCompleted, "The merge and the add did not overlap.");
        await held.DisposeAsync();

        Assert.All(await Task.WhenAll(add, merge).WaitAsync(Patience), r => Assert.True(r.IsSuccess, r.Error));
        await AssertCartHolds(userId, (widget, 5));
        Assert.Null(await Carts.GetAsync(guest, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_item_added_to_the_guest_cart_before_the_merge_locks_it_is_merged_too(bool sameWidget)
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var added = sameWidget ? widget : await GivenWidget();
        var guest = await GivenCart(null, (widget, 2));

        // The merge has read the guest cart and is waiting to lock it.
        await using var held = await HoldAsync(BeforeLockingTheGuestCart, guest);
        var merge = await StartAsync(() => Merge(userId, guest));
        Assert.False(merge.IsCompleted, "The merge did not wait.");
        var add = await Add(guest, null, added, 3).WaitAsync(Patience);
        await held.DisposeAsync();

        Assert.True(add.IsSuccess, add.Error);
        var result = await merge.WaitAsync(Patience);
        Assert.True(result.IsSuccess, result.Error);
        await AssertCartHolds(userId, sameWidget ? [(widget, 5)] : [(widget, 2), (added, 3)]);
        Assert.Null(await Carts.GetAsync(guest, CancellationToken.None));
    }

    [Fact]
    public async Task A_merge_waits_for_an_item_that_is_still_being_added_to_the_guest_cart()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var added = await GivenWidget();
        var guest = await GivenCart(null, (widget, 2));

        // The add has written its line but not committed it.
        await using var held = await HoldAsync(WhileInsertingTheLine, added);
        var add = await StartAsync(() => Add(guest, userId, added, 3));
        var merge = await StartAsync(() => Merge(userId, guest));
        Assert.False(add.IsCompleted || merge.IsCompleted, "The merge and the add did not overlap.");
        await held.DisposeAsync();

        Assert.All(await Task.WhenAll(add, merge).WaitAsync(Patience), r => Assert.True(r.IsSuccess, r.Error));
        await AssertCartHolds(userId, (widget, 2), (added, 3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_item_added_to_the_guest_cart_after_the_merge_has_read_it_is_refused(bool sameWidget)
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var last = await GivenWidget();
        var added = sameWidget ? widget : await GivenWidget();
        var guest = await GivenCart(null, (widget, 2), (last, 1));

        // The merge has read both of the guest's lines and is writing the second.
        await using var held = await HoldAsync(WhileInsertingTheLine, last);
        var merge = await StartAsync(() => Merge(userId, guest));
        Assert.False(merge.IsCompleted, "The merge did not wait.");
        var add = await StartAsync(() => Add(guest, null, added, 3));
        await held.DisposeAsync();

        var result = await merge.WaitAsync(Patience);
        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal("Cart not found.", (await add.WaitAsync(Patience)).Error);
        await AssertCartHolds(userId, (widget, 2), (last, 1));
    }

    [Fact]
    public async Task A_merge_that_dies_half_way_leaves_both_carts_alone_and_can_be_repeated()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var last = await GivenWidget();
        await GivenCart(userId, (widget, 1));
        var guest = await GivenCart(null, (widget, 2), (last, 1));

        // Killed with the first line written and the second waiting.
        await using (await HoldAsync(WhileInsertingTheLine, last))
        {
            var merge = await StartAsync(() => Merge(userId, guest));
            await using var admin = new NpgsqlConnection(db.ConnectionString);
            Assert.True(await admin.QuerySingleAsync<bool>(
                "select pg_terminate_backend(pid) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'"));
            await Assert.ThrowsAnyAsync<NpgsqlException>(() => merge.WaitAsync(Patience));
        }

        await AssertCartHolds(userId, (widget, 1));
        Assert.Equal(2, (await Carts.GetAsync(guest, CancellationToken.None))!.Items.Count);

        var again = await Merge(userId, guest);

        Assert.True(again.IsSuccess, again.Error);
        await AssertCartHolds(userId, (widget, 3), (last, 1));
    }

    [Fact]
    public async Task A_merge_waits_for_a_checkout_of_the_guest_cart_and_then_leaves_it_alone()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var guest = await GivenCart(null, (widget, 2));
        var order = OrderFor(guest, widget);

        // The order is written but not committed, so the merge cannot see it.
        await using var held = await HoldAsync(WhileInsertingTheLine, widget);
        var placing = await StartAsync(() => Orders.TryPlaceAsync(order, CancellationToken.None));
        var merge = await StartAsync(() => Merge(userId, guest));
        Assert.False(placing.IsCompleted || merge.IsCompleted, "The checkout and the merge did not overlap.");
        await held.DisposeAsync();

        Assert.True(await placing.WaitAsync(Patience));
        Assert.True((await merge.WaitAsync(Patience)).IsFailure);
        Assert.NotNull(await Carts.GetAsync(guest, CancellationToken.None));
        Assert.Null(await Carts.GetByUserAsync(userId, CancellationToken.None));   // nor was one made for nothing
    }

    [Fact]
    public async Task A_cart_that_is_merged_while_it_is_being_checked_out_is_not_bought()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var guest = await GivenCart(null, (widget, 2));

        // The merge has locked the guest cart and is writing the shopper's line.
        await using var held = await HoldAsync(WhileInsertingTheLine, widget);
        var merge = await StartAsync(() => Merge(userId, guest));
        var placing = await StartAsync(() => Orders.TryPlaceAsync(OrderFor(guest, widget), CancellationToken.None));
        Assert.False(placing.IsCompleted || merge.IsCompleted, "The checkout and the merge did not overlap.");
        await held.DisposeAsync();

        var merged = await merge.WaitAsync(Patience);
        Assert.True(merged.IsSuccess, merged.Error);
        Assert.False(await placing.WaitAsync(Patience));
        Assert.Null(await Orders.GetLiveOrderNumberAsync(guest, CancellationToken.None));
        await AssertCartHolds(userId, (widget, 2));
    }

    [Fact]
    public async Task Nothing_is_merged_into_a_cart_whose_order_may_still_be_paid()
    {
        // Paying it deletes the cart, and would take the guest's items along.
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var mine = await GivenCart(userId, (widget, 1));
        var guest = await GivenCart(null, (widget, 2));
        Assert.True(await Orders.TryPlaceAsync(OrderFor(mine, widget), CancellationToken.None));

        Assert.True((await Merge(userId, guest)).IsFailure);

        await AssertCartHolds(userId, (widget, 1));
        Assert.Equal(2, Assert.Single((await Carts.GetAsync(guest, CancellationToken.None))!.Items).Quantity);
    }

    [Fact]
    public async Task A_second_checkout_of_a_cart_waits_for_the_first_to_be_paid_without_a_deadlock()
    {
        // Recording the payment locks the order and then the cart. A checkout that held the cart while
        // it waited for that order would never finish, and neither would the payment.
        var widget = await GivenWidget();
        var guest = await GivenCart(null, (widget, 1));
        var first = OrderFor(guest, widget);
        Assert.True(await Orders.TryPlaceAsync(first, CancellationToken.None));

        await using var held = await HoldAsync(BeforeLockingTheGuestCart, guest);
        var paying = await StartAsync(() => Orders.MarkPaidAsync(first.Id, "Stripe", $"pi_{first.Id:N}", Now, CancellationToken.None));
        var again = await StartAsync(() => Orders.TryPlaceAsync(OrderFor(guest, widget), CancellationToken.None));
        Assert.False(paying.IsCompleted || again.IsCompleted, "The payment and the second checkout did not overlap.");
        await held.DisposeAsync();

        Assert.True(await paying.WaitAsync(Patience));
        Assert.False(await again.WaitAsync(Patience));
    }

    private static Order OrderFor(Guid cartId, Guid widgetId)
    {
        var id = Guid.NewGuid();
        return new Order
        {
            Id = id,
            OrderNumber = $"WW-CM-{id:N}"[..20].ToUpperInvariant(),
            CartId = cartId,
            Email = "jane@example.com",
            ShipName = "Jane Doe",
            ShipLine1 = "1 Main St",
            ShipCity = "Springfield",
            ShipState = "CA",
            ShipPostalCode = "90001",
            ShipCountry = "US",
            ShippingMethod = "Standard",
            TaxState = "CA",
            Total = 10m,
            Status = OrderStatus.Pending,
            CreatedAt = Now,
            UpdatedAt = Now,
            Items = [new OrderItem { Id = Guid.NewGuid(), OrderId = id, WidgetId = widgetId, Sku = "WW-1", Name = "Gizmo", UnitPrice = 10m, Quantity = 1, LineSubtotal = 10m }],
        };
    }

    /// <summary>Runs <paramref name="lockSql"/> and keeps what it locks until the result is disposed.</summary>
    private async Task<NpgsqlConnection> HoldAsync(string lockSql, Guid id)
    {
        var blocker = new NpgsqlConnection(db.ConnectionString);
        await blocker.OpenAsync();
        var transaction = await blocker.BeginTransactionAsync();
        Assert.NotNull(await blocker.ExecuteScalarAsync(lockSql, new { id }, transaction));
        return blocker;
    }

    /// <summary>Starts a request and returns once it is waiting for a lock, or has finished without.</summary>
    private async Task<Task<T>> StartAsync<T>(Func<Task<T>> request)
    {
        await using var observer = new NpgsqlConnection(db.ConnectionString);
        await observer.OpenAsync();
        Task<int> Waiting() => observer.ExecuteScalarAsync<int>(
            "select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'");

        var alreadyWaiting = await Waiting();
        var running = Task.Run(request);
        var deadline = DateTime.UtcNow + Patience;
        while (!running.IsCompleted && await Waiting() <= alreadyWaiting)
        {
            Assert.True(DateTime.UtcNow < deadline, "The request neither waited for a lock nor finished.");
            await Task.Delay(20);
        }

        return running;
    }

    private Task<Result<CartView>> Merge(Guid userId, Guid guestCartId)
        => new MergeCartHandler(Carts, Widgets, TimeProvider.System)
            .Handle(new MergeCartCommand(userId, guestCartId), CancellationToken.None);

    private Task<Result<CartView>> Add(Guid cartId, Guid? userId, Guid widgetId, int quantity)
        => new AddCartItemHandler(Carts, Widgets, TimeProvider.System)
            .Handle(new AddCartItemCommand(cartId, userId, widgetId, quantity), CancellationToken.None);

    private async Task AssertCartHolds(Guid userId, params (Guid WidgetId, int Quantity)[] expected)
    {
        var cart = await Carts.GetByUserAsync(userId, CancellationToken.None);
        Assert.Equal(
            expected.OrderBy(e => e.WidgetId),
            cart!.Items.Select(i => (i.WidgetId, i.Quantity)).OrderBy(i => i.WidgetId));
    }

    /// <summary>A cart whose lines were added in this order, which is the order a merge takes them in.</summary>
    private async Task<Guid> GivenCart(Guid? userId, params (Guid WidgetId, int Quantity)[] lines)
    {
        var cart = await Carts.CreateAsync(userId, CancellationToken.None);
        foreach (var (index, line) in lines.Index())
        {
            await Carts.UpsertItemAsync(cart.Id, line.WidgetId, line.Quantity, Now.AddMinutes(index), CancellationToken.None);
        }

        return cart.Id;
    }

    private async Task<Guid> GivenWidget()
    {
        var id = Guid.NewGuid();
        await Widgets.AddAsync(
            new Widget
            {
                Id = id,
                Sku = $"CM-{id:N}"[..14].ToUpperInvariant(),
                Name = $"Merge {id:N}"[..16],
                Description = "Cart-merge fixture.",
                Price = 10m,
                QuantityOnHand = 50,
                IsActive = true,
                CreatedAt = Now,
                UpdatedAt = Now,
            },
            CancellationToken.None);
        return id;
    }

    private async Task<Guid> GivenUser()
    {
        var id = Guid.NewGuid();
        await new UserRepository(db.Connections).AddAsync(
            new User
            {
                Id = id,
                Email = $"merge-{id:N}@example.com",
                NormalizedEmail = $"MERGE-{id:N}@EXAMPLE.COM",
                Role = UserRoles.Customer,
                SecurityStamp = Guid.NewGuid(),
                CreatedAt = Now,
            },
            CancellationToken.None);
        return id;
    }
}
