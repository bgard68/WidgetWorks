using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Checkout.PlaceOrder;
using WidgetWorks.Application.Idempotency;
using WidgetWorks.Application.Pricing;
using WidgetWorks.Domain.Carts;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Infrastructure.Persistence;
using WidgetWorks.Infrastructure.Pricing;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// Retrying a checkout whose first attempt never finished, against real PostgreSQL.
///
/// Whether two attempts can both place an order is decided by the primary key on orders and by a
/// compare-and-set on the claim, so only a real server with concurrent connections can show it.
/// </summary>
[Collection(PostgresCollection.Name)]
public class StuckCheckoutKeyTests(PostgresFixture db)
{
    private static readonly TimeSpan LongEnough = TimeSpan.FromMinutes(6);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly string _email = $"stuck-{Guid.NewGuid():N}@example.com";
    private readonly string _key = Guid.NewGuid().ToString();
    private int _charges;
    private Guid _widgetId;
    private Guid _cartId;

    private OrderRepository Orders => new(db.Connections);

    private CartRepository Carts => new(db.Connections, _clock);

    /// <summary>One server handling the request, with places a test can stop or hold it.</summary>
    private Task<IdempotentCheckoutResult> CheckoutAsync(
        Func<Task>? beforeReadingTheCart = null, Func<Task>? duringTheCharge = null, Func<Task>? duringTheReceipt = null)
    {
        var inner = new CheckoutHandler(
            new HookedCarts(Carts, beforeReadingTheCart),
            new WidgetRepository(db.Connections),
            Orders,
            new OrderPricer(new FlatRateShippingCalculator(), new StateSalesTaxCalculator(new StaticStateTaxRateProvider())),
            new HookedGateway(async () =>
            {
                Interlocked.Increment(ref _charges);
                await (duringTheCharge?.Invoke() ?? Task.CompletedTask);
            }),
            new HookedEmail(duringTheReceipt),
            new NoSignal(),
            _clock,
            NullLogger<CheckoutHandler>.Instance);
        var command = new CheckoutCommand(
            _cartId,
            null,
            _email,
            new ShippingAddressInput("Jane Doe", "1 Main St", null, "Springfield", "CA", "90001", "US"),
            "Standard",
            "tok_ok");

        return Task.Run(() => new IdempotentCheckout(
            inner, new IdempotencyStore(db.Connections), new IdempotencyOptions(), _clock, NullLogger<IdempotentCheckout>.Instance)
            .Handle(_key, command, CancellationToken.None));
    }

    private async Task GivenACartAsync()
    {
        _widgetId = Guid.NewGuid();
        await new WidgetRepository(db.Connections).AddAsync(
            new Widget
            {
                Id = _widgetId,
                Sku = "IT-" + _widgetId.ToString("N")[..8].ToUpperInvariant(),
                Name = "Widget " + _widgetId.ToString("N")[..6],
                Description = "Integration fixture.",
                Price = 10m,
                QuantityOnHand = 100,
                IsActive = true,
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            },
            CancellationToken.None);
        _cartId = (await Carts.CreateAsync(null, CancellationToken.None)).Id;
        await Carts.UpsertItemAsync(_cartId, _widgetId, 2, _clock.GetUtcNow(), CancellationToken.None);
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        using var connection = await db.Connections.OpenAsync(CancellationToken.None);
        return (await connection.ExecuteScalarAsync<T>(sql, new { Email = _email, Widget = _widgetId, Cart = _cartId }))!;
    }

    private Task<int> OrderCountAsync() => ScalarAsync<int>("select count(*) from orders where email = @Email");

    private Task<int> ReservedAsync() => ScalarAsync<int>("select quantity_reserved from widgets where id = @Widget");

    private Task<int> CartCountAsync() => ScalarAsync<int>("select count(*) from carts where id = @Cart");

    private static Task Crash() => throw new InvalidOperationException("the process stopped here");

    [Fact]
    public async Task A_crash_after_the_order_was_placed_is_answered_from_that_order()
    {
        await GivenACartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CheckoutAsync(duringTheCharge: Crash));
        _clock.Advance(LongEnough);

        // Nobody knows yet whether the card was charged.
        Assert.Equal(CheckoutConflictCodes.InFlight, (await CheckoutAsync()).ConflictCode);

        // The sweep finds out that it was.
        var orderId = await ScalarAsync<Guid>("select id from orders where email = @Email");
        await Orders.MarkPaidAsync(orderId, "Stripe", "pi_1", _clock.GetUtcNow(), CancellationToken.None);
        var retry = await CheckoutAsync();

        Assert.Equal(CheckoutOutcome.Placed, retry.Outcome);
        Assert.True(retry.Replayed);
        Assert.Equal(orderId, retry.Value!.OrderId);
        Assert.Equal(OrderStatus.Paid, retry.Value.Status);
        Assert.Equal("pi_1", retry.Value.PaymentReference);
        Assert.Equal(0, await CartCountAsync());
        Assert.Equal(retry.Value, (await CheckoutAsync()).Value);
        Assert.Equal(1, await OrderCountAsync());
        Assert.Equal(1, _charges);
    }

    [Fact]
    public async Task A_crash_before_the_order_was_placed_lets_a_retry_place_it()
    {
        await GivenACartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CheckoutAsync(beforeReadingTheCart: Crash));
        Assert.Equal(CheckoutConflictCodes.InFlight, (await CheckoutAsync()).ConflictCode);
        _clock.Advance(LongEnough);

        var retry = await CheckoutAsync();

        Assert.Equal(CheckoutOutcome.Placed, retry.Outcome);
        Assert.Equal(1, await OrderCountAsync());
        Assert.Equal(1, _charges);
        Assert.Equal(retry.Value!.OrderNumber, (await CheckoutAsync()).Value!.OrderNumber);
    }

    /// <summary>
    /// The version before this one gave orders random ids, so its order cannot be found from the key.
    /// Taking such a key over would place and charge a second one.
    /// </summary>
    [Fact]
    public async Task A_key_left_by_the_version_before_is_never_taken_over()
    {
        await GivenACartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CheckoutAsync(duringTheCharge: Crash));
        using (var connection = await db.Connections.OpenAsync(CancellationToken.None))
        {
            await connection.ExecuteAsync("update idempotency_keys set status = 'in_progress' where key = @Key", new { Key = _key });
            await connection.ExecuteAsync(
                @"delete from order_items where order_id in (select id from orders where email = @Email);
                  update orders set id = gen_random_uuid() where email = @Email",
                new { Email = _email });
        }

        _clock.Advance(LongEnough);

        Assert.Equal(CheckoutConflictCodes.InFlight, (await CheckoutAsync()).ConflictCode);
        Assert.Equal(1, await OrderCountAsync());
        Assert.Equal(1, _charges);
    }

    [Fact]
    public async Task Parallel_takeovers_place_one_order_and_charge_once()
    {
        await GivenACartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CheckoutAsync(beforeReadingTheCart: Crash));
        _clock.Advance(LongEnough);

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => CheckoutAsync()));

        Assert.Equal(1, await OrderCountAsync());
        Assert.Equal(1, _charges);
        Assert.Equal(2, await ReservedAsync());
        Assert.Single(results, r => r is { Outcome: CheckoutOutcome.Placed, Replayed: false });
        Assert.All(results, r => Assert.True(r.Outcome == CheckoutOutcome.Placed || r.ConflictCode == CheckoutConflictCodes.InFlight));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_slow_original_that_wakes_during_a_takeover_changes_nothing(bool cartAlreadyGone)
    {
        await GivenACartAsync();
        var original = new Hold();
        var takeover = new Hold();

        // The original stops for minutes before it has placed anything, and a retry takes over.
        var slow = CheckoutAsync(beforeReadingTheCart: original.WaitAsync);
        await original.Reached.WaitAsync(TimeSpan.FromSeconds(20));
        _clock.Advance(LongEnough);
        var retry = cartAlreadyGone
            ? CheckoutAsync(duringTheReceipt: takeover.WaitAsync)
            : CheckoutAsync(duringTheCharge: takeover.WaitAsync);
        await Task.WhenAny(retry, takeover.Reached).WaitAsync(TimeSpan.FromSeconds(20));

        // Now the original carries on, while the retry has its order but has not recorded its answer.
        original.Release();
        var late = await slow;
        takeover.Release();
        var placed = await retry;

        // The original is told to wait while the order is unsettled, and given it once it is paid. It
        // is never told "cart not found", which is all it could see for itself.
        Assert.Equal(cartAlreadyGone ? null : CheckoutConflictCodes.InFlight, late.ConflictCode);
        Assert.Equal(cartAlreadyGone ? placed.Value : null, late.Value);
        Assert.Equal(CheckoutOutcome.Placed, placed.Outcome);
        Assert.Equal(1, await OrderCountAsync());
        Assert.Equal(1, _charges);
        Assert.Equal(2, await ReservedAsync());

        // The late answer was not the one kept.
        Assert.Equal(placed.Value, (await CheckoutAsync()).Value);
    }

    [Fact]
    public async Task A_slow_original_that_is_still_charging_keeps_its_order()
    {
        await GivenACartAsync();
        var charge = new Hold();
        var slow = CheckoutAsync(duringTheCharge: charge.WaitAsync);
        await charge.Reached.WaitAsync(TimeSpan.FromSeconds(20));
        _clock.Advance(LongEnough);

        var retry = await CheckoutAsync();
        charge.Release();
        var original = await slow;

        Assert.Equal(CheckoutConflictCodes.InFlight, retry.ConflictCode);
        Assert.Equal(CheckoutOutcome.Placed, original.Outcome);
        Assert.Equal(original.Value, (await CheckoutAsync()).Value);
        Assert.Equal(1, await OrderCountAsync());
        Assert.Equal(1, _charges);
    }

    [Fact]
    public async Task A_key_reused_after_it_was_purged_returns_the_order_it_placed()
    {
        await GivenACartAsync();
        var first = await CheckoutAsync();
        _clock.Advance(TimeSpan.FromHours(25));
        await new IdempotencyStore(db.Connections).PurgeExpiredAsync(_clock.GetUtcNow().AddHours(-24), CancellationToken.None);

        var again = await CheckoutAsync();

        Assert.True(again.Replayed);
        Assert.Equal(first.Value, again.Value);
        Assert.Equal(1, await OrderCountAsync());
        Assert.Equal(1, _charges);
    }

    [Fact]
    public async Task Placing_the_same_order_id_many_times_at_once_places_it_once_and_never_throws()
    {
        await GivenACartAsync();
        var now = _clock.GetUtcNow();

        // Repeated because the losing insert can meet either unique index first: the id, or the
        // order number made from it.
        for (var round = 0; round < 20; round++)
        {
            var id = Guid.NewGuid();
            var placed = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Orders.TryPlaceAsync(
                new Order
                {
                    Id = id,
                    OrderNumber = OrderDraft.NumberFor(now, id),
                    Email = _email,
                    ShippingMethod = "Standard",
                    TaxState = "CA",
                    Status = OrderStatus.Pending,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Items = [new OrderItem { Id = Guid.NewGuid(), WidgetId = _widgetId, Sku = "S", Name = "N", UnitPrice = 1m, Quantity = 1, LineSubtotal = 1m }],
                },
                CancellationToken.None))));

            Assert.Single(placed, p => p);
        }

        Assert.Equal(20, await OrderCountAsync());
        Assert.Equal(20, await ReservedAsync());
    }

    /// <summary>A point where a test holds one request: it reports arriving, then waits to be let go.</summary>
    private sealed class Hold
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task;

        public void Release() => _released.TrySetResult();

        public Task WaitAsync()
        {
            _reached.TrySetResult();
            return _released.Task;
        }
    }

    private sealed class HookedCarts(ICartRepository inner, Func<Task>? beforeGet) : ICartRepository
    {
        public async Task<Cart?> GetAsync(Guid cartId, CancellationToken ct)
        {
            await (beforeGet?.Invoke() ?? Task.CompletedTask);
            return await inner.GetAsync(cartId, ct);
        }

        public Task<Cart?> GetByUserAsync(Guid userId, CancellationToken ct) => inner.GetByUserAsync(userId, ct);

        public Task<Cart> CreateAsync(Guid? userId, CancellationToken ct) => inner.CreateAsync(userId, ct);

        public Task UpsertItemAsync(Guid cartId, Guid widgetId, int quantity, DateTimeOffset now, CancellationToken ct)
            => inner.UpsertItemAsync(cartId, widgetId, quantity, now, ct);

        public Task<bool> TryAddToItemAsync(
            Guid cartId, Guid widgetId, int added, int available, int limit, DateTimeOffset now, CancellationToken ct)
            => inner.TryAddToItemAsync(cartId, widgetId, added, available, limit, now, ct);

        public Task<CartMerge> TryMergeAsync(
            Guid guestCartId,
            Guid userId,
            Func<IReadOnlyList<CartItem>, IReadOnlyList<CartItem>, IReadOnlyDictionary<Guid, int>?> decide,
            DateTimeOffset now,
            CancellationToken ct)
            => inner.TryMergeAsync(guestCartId, userId, decide, now, ct);

        public Task RemoveItemAsync(Guid cartId, Guid widgetId, CancellationToken ct) => inner.RemoveItemAsync(cartId, widgetId, ct);

        public Task DeleteAsync(Guid cartId, CancellationToken ct) => inner.DeleteAsync(cartId, ct);

        public Task TouchAsync(Guid cartId, DateTimeOffset now, CancellationToken ct) => inner.TouchAsync(cartId, now, ct);
    }

    private sealed class HookedGateway(Func<Task> during) : IPaymentGateway
    {
        public string Name => "Stripe";

        public async Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken ct)
        {
            await during();
            return PaymentResult.Ok(Name, "pi_" + request.OrderNumber);
        }

        public Task<PaymentResult> ProbeAsync(string orderNumber, CancellationToken ct)
            => Task.FromResult(PaymentResult.Indeterminate(Name, "not probed"));

        public Task<PaymentResult> RefundAsync(string reference, decimal amount, string idempotencyKey, CancellationToken ct)
            => Task.FromResult(PaymentResult.Declined(Name, "not refundable"));
    }

    private sealed class HookedEmail(Func<Task>? during) : IEmailSender
    {
        public Task SendAsync(EmailMessage message, CancellationToken ct) => during?.Invoke() ?? Task.CompletedTask;
    }

    private sealed class NoSignal : IReconciliationSignal
    {
        public void Notify()
        {
            // Nothing listens in these tests; reconciliation has its own suite.
        }

        public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => Task.CompletedTask;
    }
}
