using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Checkout.PlaceOrder;
using WidgetWorks.Application.Checkout.ReleaseStale;
using WidgetWorks.Application.Pricing;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Infrastructure.Payments;
using WidgetWorks.Infrastructure.Pricing;
using WidgetWorks.UnitTests.Fakes;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>
/// A checkout that stops between reserving stock and recording the payment.
///
/// When the shopper goes away the server carries on, so nothing is left behind. When the server goes
/// away the order stays Pending, and the hourly sweep decides: release it where no money can have
/// moved, ask the provider first where it can.
/// </summary>
public class InterruptedCheckoutTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryWidgetRepository _widgets = new();
    private readonly InMemoryCartRepository _carts = new();
    private readonly InMemoryOrderRepository _orders;
    private readonly FakeReconciliationSignal _signal = new();
    private readonly Widget _widget = new() { Id = Guid.NewGuid(), Sku = "WW-1", Name = "Gizmo", IsActive = true, Price = 10m, QuantityOnHand = 10 };

    public InterruptedCheckoutTests()
    {
        _widgets.Store[_widget.Id] = _widget;
        _orders = new InMemoryOrderRepository(_widgets, _carts);
    }

    private async Task CheckoutAsync(IPaymentGateway gateway, CancellationToken ct)
    {
        var cart = await _carts.CreateAsync(null, CancellationToken.None);
        await _carts.UpsertItemAsync(cart.Id, _widget.Id, 2, Now, CancellationToken.None);
        var handler = new CheckoutHandler(
            _carts,
            _widgets,
            _orders,
            new OrderPricer(new FlatRateShippingCalculator(), new StateSalesTaxCalculator(new StaticStateTaxRateProvider())),
            gateway,
            new FakeEmailSender(),
            new FakeReconciliationSignal(),
            new FakeTimeProvider(Now),
            NullLogger<CheckoutHandler>.Instance);

        await handler.Handle(
            new CheckoutCommand(
                cart.Id,
                null,
                "jane@example.com",
                new ShippingAddressInput("Jane Doe", "1 Main St", null, "Springfield", "CA", "90001", "US"),
                "Standard",
                "tok_ok"),
            ct);
    }

    private Task<int> SweepAsync()
        => new ReleaseStaleReservationsHandler(
            _orders,
            new MockPaymentGateway(),
            _signal,
            new FakeTimeProvider(Now.AddHours(3)),
            new ReservationOptions { ExpireAfterMinutes = 90 },
            NullLogger<ReleaseStaleReservationsHandler>.Instance).Handle(CancellationToken.None);

    [Fact]
    public async Task A_shopper_who_leaves_mid_charge_still_gets_a_settled_order()
    {
        using var connection = new CancellationTokenSource();

        await CheckoutAsync(new InterruptingGateway("Stripe", keepsHistory: true, connection.Cancel), connection.Token);

        Assert.Equal(OrderStatus.Paid, _orders.Orders.Single().Status);
    }

    [Fact]
    public async Task A_stopped_server_leaves_an_order_the_sweep_releases_when_no_money_can_have_moved()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CheckoutAsync(
            new InterruptingGateway("Mock", keepsHistory: false, Crash), CancellationToken.None));
        Assert.Equal(OrderStatus.Pending, _orders.Orders.Single().Status);
        Assert.Equal(2, _widget.QuantityReserved);

        Assert.Equal(1, await SweepAsync());

        Assert.Equal(OrderStatus.PaymentFailed, _orders.Orders.Single().Status);
        Assert.Equal(0, _widget.QuantityReserved);
        Assert.Equal(0, _signal.Notifications);   // nothing to ask, so nobody is woken
    }

    [Fact]
    public async Task A_stopped_server_leaves_an_order_the_sweep_asks_about_when_money_may_have_moved()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CheckoutAsync(
            new InterruptingGateway("Stripe", keepsHistory: true, Crash), CancellationToken.None));

        Assert.Equal(0, await SweepAsync());

        // Not failed: it joins the orders reconciliation looks up at the provider, stock still held.
        var order = Assert.Single(await _orders.GetUnconfirmedPaymentsAsync(10, CancellationToken.None));
        Assert.Equal(OrderStatus.AwaitingPayment, order.Status);
        Assert.Equal("Stripe", order.PaymentProvider);
        Assert.Equal(2, _widget.QuantityReserved);

        // Asked about now. The sweep's own pass has been and gone, and the next is an hour away.
        Assert.Equal(1, _signal.Notifications);
    }

    [Fact]
    public void Only_the_mock_gateway_declares_that_it_cannot_be_asked()
    {
        IPaymentGateway mock = new MockPaymentGateway();

        Assert.False(mock.KeepsChargeHistory);
    }

    private static void Crash() => throw new InvalidOperationException("the process stopped here");

    /// <summary>Runs something in the middle of the charge, then answers as a real client would.</summary>
    private sealed class InterruptingGateway(string name, bool keepsHistory, Action during) : IPaymentGateway
    {
        public string Name => name;

        public bool KeepsChargeHistory => keepsHistory;

        public Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken ct)
        {
            during();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(PaymentResult.Ok(Name, "ref_1"));
        }

        public Task<PaymentResult> ProbeAsync(string orderNumber, CancellationToken ct)
            => Task.FromResult(PaymentResult.Indeterminate(Name, "not asked here"));

        public Task<PaymentResult> RefundAsync(string reference, decimal amount, string idempotencyKey, CancellationToken ct)
            => Task.FromResult(PaymentResult.Declined(Name, "not refundable"));
    }
}
