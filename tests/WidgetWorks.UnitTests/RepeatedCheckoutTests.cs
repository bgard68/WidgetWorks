using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Carts.Merge;
using WidgetWorks.Application.Checkout.PlaceOrder;
using WidgetWorks.Application.Checkout.Reconcile;
using WidgetWorks.Application.Pricing;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Infrastructure.Pricing;
using WidgetWorks.UnitTests.Fakes;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>
/// The card is charged, and then the database will not take the news. The shopper sees an error, reloads
/// the page and pays again, with a new idempotency key because the page is new. They must not be charged
/// twice, and the first order must still end up paid.
/// </summary>
public class RepeatedCheckoutTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly InMemoryWidgetRepository _widgets = new();
    private readonly InMemoryCartRepository _carts = new();
    private readonly InMemoryOrderRepository _orders;
    private readonly ForgetfulOrders _database;
    private readonly CountingGateway _stripe = new();
    private readonly FakeReconciliationSignal _signal = new();
    private readonly RecordingLogger<CheckoutHandler> _log = new();
    private readonly Widget _widget = new() { Id = Guid.NewGuid(), Sku = "WW-1", Name = "Gizmo", IsActive = true, Price = 10m, QuantityOnHand = 10 };

    public RepeatedCheckoutTests()
    {
        _widgets.Store[_widget.Id] = _widget;
        _orders = new InMemoryOrderRepository(_widgets, _carts);
        _database = new ForgetfulOrders(_orders);
    }

    private async Task<Guid> GivenACartAsync()
    {
        var cart = await _carts.CreateAsync(null, CancellationToken.None);
        await _carts.UpsertItemAsync(cart.Id, _widget.Id, 2, Now, CancellationToken.None);
        return cart.Id;
    }

    /// <summary>One attempt from one page load. A new page has no key to repeat, so none is given here.</summary>
    private Task<Domain.Common.Result<CheckoutResult>> CheckoutAsync(Guid cartId)
        => new CheckoutHandler(
            _carts,
            _widgets,
            _database.Repository,
            new OrderPricer(new FlatRateShippingCalculator(), new StateSalesTaxCalculator(new StaticStateTaxRateProvider())),
            _stripe,
            new FakeEmailSender(),
            _signal,
            _clock,
            _log).Handle(
                new CheckoutCommand(
                    cartId,
                    null,
                    "jane@example.com",
                    new ShippingAddressInput("Jane Doe", "1 Main St", null, "Springfield", "CA", "90001", "US"),
                    "Standard",
                    "tok_ok"),
                CancellationToken.None);

    private Task<ReconcileUnconfirmedPaymentsHandler.Summary> ReconcileAsync()
        => new ReconcileUnconfirmedPaymentsHandler(
            _orders,
            _orders,
            _stripe,
            new FakeEmailSender(),
            new RecordingAuditLog(),
            _clock,
            new ReconciliationOptions(),
            NullLogger<ReconcileUnconfirmedPaymentsHandler>.Instance).Handle(CancellationToken.None);

    [Fact]
    public async Task Paying_again_after_the_outcome_was_lost_does_not_charge_twice()
    {
        var cart = await GivenACartAsync();
        _database.FailuresLeft = int.MaxValue;
        await Assert.ThrowsAsync<TimeoutException>(() => CheckoutAsync(cart));
        _database.FailuresLeft = 0;

        var again = await CheckoutAsync(cart);

        Assert.True(again.IsFailure);
        Assert.Equal(CheckoutHandler.CartAlreadyOrdered(_orders.Orders.Single().OrderNumber), again.Error);
        Assert.Equal(1, _stripe.Charges);
        Assert.Equal(2, _widget.QuantityReserved);   // for one order, not two
    }

    [Fact]
    public async Task Signing_in_after_the_outcome_was_lost_does_not_offer_the_same_items_again()
    {
        // In a new cart they could be bought again: the limit of one order is per cart.
        var cart = await GivenACartAsync();
        _database.FailuresLeft = int.MaxValue;
        await Assert.ThrowsAsync<TimeoutException>(() => CheckoutAsync(cart));
        var userId = Guid.NewGuid();

        var merged = await new MergeCartHandler(_carts, _widgets, _clock)
            .Handle(new MergeCartCommand(userId, cart), CancellationToken.None);

        Assert.True(merged.IsFailure);
        Assert.Null(await _carts.GetByUserAsync(userId, CancellationToken.None));
        Assert.NotNull(await _carts.GetAsync(cart, CancellationToken.None));   // still there if the payment failed
    }

    [Fact]
    public async Task An_order_whose_outcome_was_lost_is_settled_from_the_providers_record()
    {
        var cart = await GivenACartAsync();
        _database.FailuresLeft = int.MaxValue;
        await Assert.ThrowsAsync<TimeoutException>(() => CheckoutAsync(cart));

        // Woken at once rather than left to the hourly pass, and told that the order is there.
        Assert.Equal(1, _signal.Notifications);
        Assert.Equal(new ReconcileUnconfirmedPaymentsHandler.Summary(0, 0, 0, 0, StillCharging: 1), await ReconcileAsync());

        _clock.Advance(TimeSpan.FromMinutes(new ReconciliationOptions().InterruptedAfterMinutes) + TimeSpan.FromSeconds(1));
        Assert.Equal(new ReconcileUnconfirmedPaymentsHandler.Summary(1, 1, 0, 0), await ReconcileAsync());

        var order = Assert.Single(_orders.Orders);
        Assert.Equal(OrderStatus.Paid, order.Status);
        Assert.Equal(CountingGateway.Reference, order.PaymentReference);
        Assert.Empty(_carts.Store);   // or the goods would still be there to buy a second time
    }

    [Fact]
    public async Task A_shopper_who_tries_again_after_the_order_was_settled_is_still_told_its_number()
    {
        var cart = await GivenACartAsync();
        _database.FailuresLeft = int.MaxValue;
        await Assert.ThrowsAsync<TimeoutException>(() => CheckoutAsync(cart));
        _database.FailuresLeft = 0;
        _clock.Advance(TimeSpan.FromMinutes(10));

        // Taken over by reconciliation, which does not know the outcome yet, and then found to be paid.
        _stripe.Probe = PaymentResult.Indeterminate("Stripe", "no answer");
        await ReconcileAsync();
        var number = _orders.Orders.Single().OrderNumber;
        Assert.Empty(_carts.Store);
        Assert.Equal(CheckoutHandler.CartAlreadyOrdered(number), (await CheckoutAsync(cart)).Error);

        _stripe.Probe = null;
        await ReconcileAsync();
        Assert.Equal(OrderStatus.Paid, _orders.Orders.Single().Status);
        Assert.Equal(CheckoutHandler.CartAlreadyOrdered(number), (await CheckoutAsync(cart)).Error);
        Assert.Equal(1, _stripe.Charges);
    }

    [Theory]
    [InlineData(PaymentStatus.Succeeded, false, OrderStatus.Paid)]
    [InlineData(PaymentStatus.Succeeded, true, OrderStatus.Paid)]
    [InlineData(PaymentStatus.Pending, false, OrderStatus.AwaitingPayment)]
    [InlineData(PaymentStatus.Pending, true, OrderStatus.AwaitingPayment)]
    [InlineData(PaymentStatus.Declined, false, OrderStatus.PaymentFailed)]
    [InlineData(PaymentStatus.Declined, true, OrderStatus.PaymentFailed)]
    [InlineData(PaymentStatus.Indeterminate, false, OrderStatus.AwaitingPayment)]
    [InlineData(PaymentStatus.Indeterminate, true, OrderStatus.AwaitingPayment)]
    public async Task Every_outcome_is_written_again_when_the_database_fails_once(PaymentStatus outcome, bool onlyTheReplyWasLost, string expected)
    {
        var cart = await GivenACartAsync();
        _stripe.Answer = outcome switch
        {
            PaymentStatus.Succeeded => PaymentResult.Ok("Stripe", CountingGateway.Reference),
            PaymentStatus.Pending => PaymentResult.Pending("Stripe", CountingGateway.Reference),
            PaymentStatus.Declined => PaymentResult.Declined("Stripe", "Your card was declined."),
            _ => PaymentResult.Indeterminate("Stripe", "no answer"),
        };
        _database.FailuresLeft = 1;
        _database.AppliesBeforeFailing = onlyTheReplyWasLost;

        await CheckoutAsync(cart);

        Assert.Equal(expected, _orders.Orders.Single().Status);
        Assert.Equal(1, _stripe.Charges);
        Assert.Equal(outcome == PaymentStatus.Declined ? 0 : 2, _widget.QuantityReserved);
        Assert.Equal(outcome == PaymentStatus.Declined, _carts.Store.ContainsKey(cart));
        Assert.Equal(outcome == PaymentStatus.Indeterminate ? 1 : 0, _signal.Notifications);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_brief_database_failure_after_the_charge_goes_unnoticed_by_the_shopper(int failures)
    {
        var cart = await GivenACartAsync();
        _database.FailuresLeft = failures;

        var result = await CheckoutAsync(cart);

        Assert.True(result.IsSuccess);
        Assert.Equal(OrderStatus.Paid, _orders.Orders.Single().Status);
        Assert.Equal(1, _stripe.Charges);
        Assert.Equal(0, _signal.Notifications);
        Assert.Equal(failures, _log.Entries.Count(e => e.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task A_declined_payment_leaves_the_cart_free_to_try_again()
    {
        var cart = await GivenACartAsync();
        _stripe.Answer = PaymentResult.Declined("Stripe", "Your card was declined.");
        Assert.True((await CheckoutAsync(cart)).IsFailure);

        _stripe.Answer = PaymentResult.Ok("Stripe", CountingGateway.Reference);
        var again = await CheckoutAsync(cart);

        Assert.True(again.IsSuccess);
        Assert.Equal([OrderStatus.PaymentFailed, OrderStatus.Paid], _orders.Orders.Select(o => o.Status));
        Assert.Equal(2, _widget.QuantityReserved);
    }

    [Fact]
    public async Task Too_little_stock_is_still_reported_as_that()
    {
        var cart = await GivenACartAsync();
        _widget.QuantityReserved = 9;

        var result = await CheckoutAsync(cart);

        Assert.True(result.IsFailure);
        Assert.Contains("no longer available", result.Error);
        Assert.Equal(0, _stripe.Charges);
    }

    /// <summary>A provider that charges, remembers it, and can be asked.</summary>
    private sealed class CountingGateway : IPaymentGateway
    {
        public const string Reference = "pi_charged";

        public PaymentResult Answer { get; set; } = PaymentResult.Ok("Stripe", Reference);

        /// <summary>What it says when asked later, if not the same.</summary>
        public PaymentResult? Probe { get; set; }

        public int Charges { get; private set; }

        public string Name => "Stripe";

        public Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken ct)
        {
            Charges++;
            return Task.FromResult(Answer);
        }

        public Task<PaymentResult> ProbeAsync(string orderNumber, CancellationToken ct) => Task.FromResult(Probe ?? Answer);

        public Task<PaymentResult> RefundAsync(string reference, decimal amount, string idempotencyKey, CancellationToken ct)
            => throw new NotSupportedException();
    }

    /// <summary>The database, except that it does not take what became of an order so many times.</summary>
    private sealed class ForgetfulOrders
    {
        public ForgetfulOrders(IOrderRepository inner)
        {
            Repository = System.Reflection.DispatchProxy.Create<IOrderRepository, Proxy>();
            ((Proxy)(object)Repository).Setup(inner, this);
        }

        public IOrderRepository Repository { get; }

        public int FailuresLeft { get; set; }

        /// <summary>The write is applied, and only its reply is lost.</summary>
        public bool AppliesBeforeFailing { get; set; }

        public class Proxy : System.Reflection.DispatchProxy
        {
            private IOrderRepository _inner = null!;
            private ForgetfulOrders _owner = null!;

            internal void Setup(IOrderRepository inner, object owner)
            {
                _inner = inner;
                _owner = (ForgetfulOrders)owner;
            }

            protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod!.Name.StartsWith("Mark", StringComparison.Ordinal) && _owner.FailuresLeft > 0)
                {
                    _owner.FailuresLeft--;
                    if (_owner.AppliesBeforeFailing)
                    {
                        targetMethod.Invoke(_inner, args);
                    }

                    return Task.FromException<bool>(new TimeoutException("the database is away"));
                }

                return targetMethod.Invoke(_inner, args);
            }
        }
    }
}
