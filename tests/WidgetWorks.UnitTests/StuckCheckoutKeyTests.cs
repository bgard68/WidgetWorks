using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Checkout.PlaceOrder;
using WidgetWorks.Application.Idempotency;
using WidgetWorks.Application.Pricing;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Infrastructure.Pricing;
using WidgetWorks.UnitTests.Fakes;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>
/// A key whose first request never finished, because the server stopped part way.
///
/// The retry has to find out what became of the first attempt without ever placing a second order or
/// charging twice. The same cases run against PostgreSQL in the integration suite.
/// </summary>
public class StuckCheckoutKeyTests
{
    private const string Key = "11111111-2222-3333-4444-555555555555";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly InMemoryWidgetRepository _widgets = new();
    private readonly InMemoryCartRepository _carts = new();
    private readonly InMemoryIdempotencyStore _store = new();
    private readonly InMemoryOrderRepository _orders;
    private readonly CountingGateway _gateway = new();
    private readonly Widget _widget = new() { Id = Guid.NewGuid(), Sku = "WW-1", Name = "Gizmo", IsActive = true, Price = 10m, QuantityOnHand = 10 };
    private Guid _cartId;

    public StuckCheckoutKeyTests()
    {
        _widgets.Store[_widget.Id] = _widget;
        _orders = new InMemoryOrderRepository(_widgets, _carts);
    }

    private CheckoutHandler Inner() => new(
        _carts,
        _widgets,
        _orders,
        new OrderPricer(new FlatRateShippingCalculator(), new StateSalesTaxCalculator(new StaticStateTaxRateProvider())),
        _gateway,
        new FakeEmailSender(),
        new FakeReconciliationSignal(),
        _clock,
        NullLogger<CheckoutHandler>.Instance);

    private CheckoutCommand Command(string email = "jane@example.com") => new(
        _cartId,
        null,
        email,
        new ShippingAddressInput("Jane Doe", "1 Main St", null, "Springfield", "CA", "90001", "US"),
        "Standard",
        "tok_ok");

    private Task<IdempotentCheckoutResult> CheckoutAsync(string email = "jane@example.com")
        => new IdempotentCheckout(Inner(), _store, new IdempotencyOptions(), _clock, NullLogger<IdempotentCheckout>.Instance)
            .Handle(Key, Command(email), CancellationToken.None);

    private async Task GivenACartAsync()
    {
        _cartId = (await _carts.CreateAsync(null, CancellationToken.None)).Id;
        await _carts.UpsertItemAsync(_cartId, _widget.Id, 2, _clock.GetUtcNow(), CancellationToken.None);
    }

    /// <summary>The server stops during the charge: the order is saved, the key is never completed.</summary>
    private async Task<Order> GivenACrashDuringTheChargeAsync()
    {
        await GivenACartAsync();
        _gateway.Crash = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => CheckoutAsync());
        _gateway.Crash = false;
        return _orders.Orders.Single();
    }

    private string KeyStatus => _store.Rows.Values.Single().Status;

    [Fact]
    public async Task A_recent_claim_is_still_answered_as_in_flight_whatever_the_order_says()
    {
        var order = await GivenACrashDuringTheChargeAsync();
        order.Status = OrderStatus.Paid;
        _clock.Advance(TimeSpan.FromMinutes(4));

        var retry = await CheckoutAsync();

        Assert.Equal(CheckoutConflictCodes.InFlight, retry.ConflictCode);
        Assert.Equal("in_progress", KeyStatus);
    }

    [Fact]
    public async Task A_pending_order_is_left_to_the_sweep()
    {
        var order = await GivenACrashDuringTheChargeAsync();
        _clock.Advance(TimeSpan.FromMinutes(10));

        var retry = await CheckoutAsync();

        Assert.Equal(CheckoutConflictCodes.InFlight, retry.ConflictCode);
        Assert.Equal("in_progress", KeyStatus);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(1, _gateway.Charges);
    }

    [Theory]
    [InlineData(OrderStatus.AwaitingPayment)]
    [InlineData(OrderStatus.Paid)]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Delivered)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Refunded)]
    public async Task A_settled_order_is_handed_back_and_the_key_completed(string status)
    {
        var order = await GivenACrashDuringTheChargeAsync();
        order.Status = status;
        order.PaymentProvider = "Stripe";
        order.PaymentReference = "pi_1";
        _clock.Advance(TimeSpan.FromMinutes(5));

        var retry = await CheckoutAsync();

        Assert.Equal(CheckoutOutcome.Placed, retry.Outcome);
        Assert.True(retry.Replayed);
        Assert.Equal(new CheckoutResult(order.OrderNumber, order.Id, status, order.Total, "Stripe", "pi_1"), retry.Value);

        // The basket was bought, so it must not still be there to buy again.
        Assert.Null(await _carts.GetAsync(_cartId, CancellationToken.None));

        Assert.Equal("completed", KeyStatus);
        Assert.Equal(retry.Value, (await CheckoutAsync()).Value);
        Assert.Single(_orders.Orders);
        Assert.Equal(1, _gateway.Charges);
    }

    [Fact]
    public async Task A_failed_payment_is_a_refusal_and_the_basket_stays()
    {
        var order = await GivenACrashDuringTheChargeAsync();
        order.Status = OrderStatus.PaymentFailed;
        _clock.Advance(TimeSpan.FromMinutes(5));

        var retry = await CheckoutAsync();

        Assert.Equal(CheckoutOutcome.Rejected, retry.Outcome);
        Assert.Contains("did not go through", retry.Error);
        Assert.NotNull(await _carts.GetAsync(_cartId, CancellationToken.None));

        Assert.Equal("completed", KeyStatus);
        Assert.Equal(retry.Error, (await CheckoutAsync()).Error);
        Assert.Equal(1, _gateway.Charges);
    }

    [Fact]
    public async Task A_claim_that_never_placed_an_order_is_taken_over()
    {
        await GivenACartAsync();
        _carts.Store.Remove(_cartId, out var cart);
        await ClaimWithoutFinishingAsync();
        _carts.Store[_cartId] = cart!;
        _clock.Advance(TimeSpan.FromMinutes(5));

        var retry = await CheckoutAsync();

        Assert.Equal(CheckoutOutcome.Placed, retry.Outcome);
        Assert.False(retry.Replayed);
        Assert.Single(_orders.Orders);
        Assert.Equal(1, _gateway.Charges);
        Assert.Equal("completed", KeyStatus);
    }

    [Fact]
    public async Task A_different_request_under_a_stuck_key_is_still_refused()
    {
        var order = await GivenACrashDuringTheChargeAsync();
        order.Status = OrderStatus.Paid;
        _clock.Advance(TimeSpan.FromHours(1));

        var other = await CheckoutAsync("someone.else@example.com");

        Assert.Equal(CheckoutConflictCodes.KeyReused, other.ConflictCode);
        Assert.Null(other.Value);
        Assert.NotNull(await _carts.GetAsync(_cartId, CancellationToken.None));
    }

    [Fact]
    public async Task A_key_reused_after_it_was_forgotten_returns_the_order_it_placed()
    {
        await GivenACartAsync();
        var first = await CheckoutAsync();
        _store.Rows.Clear();
        _clock.Advance(TimeSpan.FromHours(25));

        var again = await CheckoutAsync();

        Assert.True(again.Replayed);
        Assert.Equal(first.Value, again.Value);
        Assert.Single(_orders.Orders);
        Assert.Equal(1, _gateway.Charges);
    }

    [Fact]
    public async Task A_forgotten_key_never_shows_its_order_to_someone_else()
    {
        await GivenACartAsync();
        await CheckoutAsync();
        _store.Rows.Clear();   // and with it the fingerprint that normally catches this

        var other = await CheckoutAsync("someone.else@example.com");

        Assert.Equal(CheckoutConflictCodes.KeyReused, other.ConflictCode);
        Assert.Null(other.Value);
    }

    [Fact]
    public async Task Two_copies_of_one_attempt_place_one_order_and_only_one_charges()
    {
        await GivenACartAsync();
        var attempt = new CheckoutAttempt(Guid.NewGuid(), _clock.GetUtcNow().AddMinutes(1));
        _carts.Store.TryGetValue(_cartId, out var cart);
        var first = await Inner().Handle(Command(), CancellationToken.None, attempt);
        _carts.Store[_cartId] = cart!;   // the second copy had already read the cart

        var second = await Inner().Handle(Command(), CancellationToken.None, attempt);

        Assert.Equal(attempt.OrderId, first.Value!.OrderId);
        Assert.Equal(CheckoutHandler.StillRunning, second.Error);
        Assert.Single(_orders.Orders);
        Assert.Equal(1, _gateway.Charges);
        Assert.Equal(2, _widget.QuantityReserved);
    }

    [Fact]
    public async Task An_attempt_past_its_time_limit_places_nothing()
    {
        await GivenACartAsync();

        var late = await Inner().Handle(
            Command(), CancellationToken.None, new CheckoutAttempt(Guid.NewGuid(), _clock.GetUtcNow()));

        Assert.Equal(CheckoutHandler.StillRunning, late.Error);
        Assert.Empty(_orders.Orders);
        Assert.Equal(0, _gateway.Charges);
    }

    [Fact]
    public async Task A_keyed_order_still_gets_an_ordinary_looking_id_and_number()
    {
        await GivenACartAsync();

        var placed = (await CheckoutAsync()).Value!;

        Assert.Equal(4, placed.OrderId.Version);
        Assert.InRange(placed.OrderId.Variant, 8, 11);
        Assert.EndsWith(placed.OrderId.ToString("N")[..10].ToUpperInvariant(), placed.OrderNumber);
    }

    /// <summary>Claims the key as a request does, then stops before any order is placed.</summary>
    private async Task ClaimWithoutFinishingAsync()
    {
        await CheckoutAsync();
        var (id, row) = _store.Rows.Single();
        _store.Rows[id] = row with { Status = "in_progress", Response = null, Error = null };
    }

    private sealed class CountingGateway : IPaymentGateway
    {
        public int Charges { get; private set; }

        public bool Crash { get; set; }

        public string Name => "Stripe";

        public Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken ct)
        {
            Charges++;
            return Crash
                ? throw new InvalidOperationException("the process stopped here")
                : Task.FromResult(PaymentResult.Ok(Name, "pi_" + request.OrderNumber));
        }

        public Task<PaymentResult> ProbeAsync(string orderNumber, CancellationToken ct)
            => Task.FromResult(PaymentResult.Indeterminate(Name, "not probed"));

        public Task<PaymentResult> RefundAsync(string reference, decimal amount, string idempotencyKey, CancellationToken ct)
            => Task.FromResult(PaymentResult.Declined(Name, "not refundable"));
    }
}
