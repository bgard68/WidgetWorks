using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Checkout.ConfirmPayment;
using WidgetWorks.Application.Checkout.ReleaseStale;
using WidgetWorks.Application.Orders;
using WidgetWorks.Application.Orders.Admin;
using WidgetWorks.Application.Orders.Refund;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.UnitTests.Fakes;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>
/// A payment that arrives after its order was given up on.
///
/// First the sweep tries to make that impossible, by calling the payment off before it releases the
/// stock. Where it still happens, the money must not vanish: it is recorded, shown to staff, and can be
/// refunded without touching stock that now belongs to somebody else.
/// </summary>
public class LatePaymentTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryWidgetRepository _widgets = new();
    private readonly InMemoryOrderRepository _orders;
    private readonly FakeReconciliationSignal _signal = new();
    private readonly RecordingAuditLog _audit = new();
    private readonly RecordingLogger<ConfirmPaymentHandler> _log = new();
    private readonly FakeEmailSender _email = new();
    private readonly Stripe _stripe = new();
    private readonly Widget _widget = new() { Id = Guid.NewGuid(), Sku = "WW-1", Name = "Gizmo", IsActive = true, Price = 10m, QuantityOnHand = 10 };

    public LatePaymentTests()
    {
        _widgets.Store[_widget.Id] = _widget;
        _orders = new InMemoryOrderRepository(_widgets);
    }

    /// <summary>An order whose shopper went off to approve the payment two hours ago.</summary>
    private async Task<Order> GivenAnExpiredOrderAsync(string provider = "Stripe")
    {
        var since = Now.AddHours(-2);
        var order = new Order
        {
            Id = Guid.NewGuid(),
            OrderNumber = "WW-20260101-LATE01",
            Email = "jane@example.com",
            Total = 29.19m,
            Status = OrderStatus.Pending,
            CreatedAt = since,
            UpdatedAt = since,
            Items = [new OrderItem { Id = Guid.NewGuid(), WidgetId = _widget.Id, Sku = "WW-1", Name = "Gizmo", UnitPrice = 10m, Quantity = 2, LineSubtotal = 20m }],
        };
        await _orders.TryPlaceAsync(order, CancellationToken.None);
        await _orders.MarkAwaitingPaymentAsync(order.Id, provider, "pi_late", since, CancellationToken.None);
        return order;
    }

    private async Task<Order> GivenAFailedOrderAsync()
    {
        var order = await GivenAnExpiredOrderAsync();
        await _orders.MarkPaymentFailedAsync(order, "expired", Now, CancellationToken.None);
        return order;
    }

    private Task<int> SweepAsync()
        => new ReleaseStaleReservationsHandler(
            _orders,
            _stripe,
            _signal,
            new FakeTimeProvider(Now),
            new ReservationOptions { ExpireAfterMinutes = 90 },
            NullLogger<ReleaseStaleReservationsHandler>.Instance).Handle(CancellationToken.None);

    private Task<Domain.Common.Result<string>> WebhookAsync(PaymentEventType type)
        => new ConfirmPaymentHandler(_orders, _orders, _email, _audit, new FakeTimeProvider(Now), _log)
            .Handle(new ConfirmPaymentCommand("Stripe", type, "pi_late"), CancellationToken.None);

    private Task<Domain.Common.Result<OrderView>> RefundAsync(Guid orderId, decimal? amount = null)
        => new RefundOrderHandler(
            _orders, _stripe, _email, _audit, new FakeTimeProvider(Now), NullLogger<RefundOrderHandler>.Instance)
            .Handle(new RefundOrderCommand(orderId, Amount: amount), CancellationToken.None);

    [Fact]
    public async Task An_expired_order_is_released_once_its_payment_has_been_called_off()
    {
        var order = await GivenAnExpiredOrderAsync();
        _stripe.CanCancel = true;

        Assert.Equal(1, await SweepAsync());

        Assert.Equal(["pi_late"], _stripe.CancelAttempts);
        Assert.Equal(OrderStatus.PaymentFailed, order.Status);
        Assert.Equal(0, _widget.QuantityReserved);
    }

    [Fact]
    public async Task An_expired_order_whose_payment_cannot_be_called_off_keeps_its_stock_until_the_provider_is_asked()
    {
        var order = await GivenAnExpiredOrderAsync();
        _stripe.CanCancel = false;

        Assert.Equal(0, await SweepAsync());

        Assert.Equal(OrderStatus.AwaitingPayment, order.Status);
        Assert.Equal(Now, order.PaymentUnconfirmedAt);
        Assert.Equal("pi_late", order.PaymentReference);   // so its webhook can still settle it
        Assert.Equal(2, _widget.QuantityReserved);
        Assert.Equal(1, _signal.Notifications);

        // It could not be called off because the shopper was paying, and here is the news.
        Assert.True((await WebhookAsync(PaymentEventType.Succeeded)).IsSuccess);
        Assert.Equal(OrderStatus.Paid, order.Status);
        Assert.Null(order.PaymentUnconfirmedAt);
        Assert.Null(order.LatePaymentAt);
        Assert.Equal(2, _widget.QuantityReserved);
    }

    [Fact]
    public async Task An_order_from_a_provider_no_longer_in_use_is_released_without_asking_another_one()
    {
        var order = await GivenAnExpiredOrderAsync(provider: "Retired");
        _stripe.CanCancel = false;

        Assert.Equal(1, await SweepAsync());

        Assert.Empty(_stripe.CancelAttempts);
        Assert.Equal(OrderStatus.PaymentFailed, order.Status);
    }

    [Fact]
    public async Task A_payment_for_a_failed_order_is_recorded_once_and_reported()
    {
        var order = await GivenAFailedOrderAsync();

        await WebhookAsync(PaymentEventType.Succeeded);
        await WebhookAsync(PaymentEventType.Succeeded);   // providers repeat themselves

        Assert.Equal(OrderStatus.PaymentFailed, order.Status);   // the goods may be gone, so not Paid
        Assert.Equal(Now, order.LatePaymentAt);
        Assert.Equal(0, _widget.QuantityReserved);
        Assert.Empty(_email.Sent);
        Assert.Single(_audit.Entries, e => e.Action == "order.paid_late" && e.Detail!.Contains("29.19"));
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(order.OrderNumber));
    }

    [Fact]
    public async Task A_second_refusal_of_a_failed_order_is_nothing_to_report()
    {
        var order = await GivenAFailedOrderAsync();

        await WebhookAsync(PaymentEventType.Failed);

        Assert.Null(order.LatePaymentAt);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task A_repeated_success_for_a_paid_order_is_not_a_late_payment()
    {
        var order = await GivenAnExpiredOrderAsync();
        await WebhookAsync(PaymentEventType.Succeeded);

        await WebhookAsync(PaymentEventType.Succeeded);

        Assert.Equal(OrderStatus.Paid, order.Status);
        Assert.Null(order.LatePaymentAt);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public async Task Refunding_a_late_payment_returns_the_money_and_leaves_the_stock_alone()
    {
        var order = await GivenAFailedOrderAsync();
        await WebhookAsync(PaymentEventType.Succeeded);
        _widget.QuantityReserved = 3;   // sold to other people since

        var result = await RefundAsync(order.Id);

        Assert.True(result.IsSuccess);
        Assert.Equal(OrderStatus.Refunded, order.Status);
        Assert.Equal(29.19m, _stripe.Refunded);
        Assert.Equal(3, _widget.QuantityReserved);

        // They were never told the order was paid, so the message cannot call it cancelled.
        var notice = Assert.Single(_email.Sent);
        Assert.DoesNotContain("cancelled", notice.Subject + notice.HtmlBody);
        Assert.Contains("29.19", notice.HtmlBody);
    }

    [Fact]
    public async Task A_failed_order_that_was_never_paid_cannot_be_refunded()
    {
        var order = await GivenAFailedOrderAsync();

        Assert.True((await RefundAsync(order.Id)).IsFailure);
        Assert.Equal(0m, _stripe.Refunded);
    }

    [Fact]
    public async Task Staff_see_a_late_payment_until_all_of_it_has_been_refunded()
    {
        var order = await GivenAFailedOrderAsync();
        var list = new ListPaymentExceptionsHandler(_orders, _orders, new OrderReviewOptions());
        Assert.Empty((await list.Handle(CancellationToken.None)).PaidLate);

        await WebhookAsync(PaymentEventType.Succeeded);
        var listed = Assert.Single((await list.Handle(CancellationToken.None)).PaidLate);
        Assert.Equal(order.OrderNumber, listed.OrderNumber);
        Assert.Equal(Now, listed.LatePaymentAt);

        await RefundAsync(order.Id, 10m);
        Assert.Single((await list.Handle(CancellationToken.None)).PaidLate);

        await RefundAsync(order.Id);
        Assert.Empty((await list.Handle(CancellationToken.None)).PaidLate);
    }

    [Fact]
    public async Task A_gateway_that_says_nothing_about_cancelling_is_taken_not_to_have_done_it()
    {
        IPaymentGateway silent = new SaysNothing();

        Assert.False(await silent.TryCancelAsync("pi_late", CancellationToken.None));
    }

    private sealed class Stripe : IPaymentGateway
    {
        public bool CanCancel { get; set; }

        public List<string> CancelAttempts { get; } = [];

        public decimal Refunded { get; private set; }

        public string Name => "Stripe";

        public Task<bool> TryCancelAsync(string reference, CancellationToken ct)
        {
            CancelAttempts.Add(reference);
            return Task.FromResult(CanCancel);
        }

        public Task<PaymentResult> RefundAsync(string reference, decimal amount, string idempotencyKey, CancellationToken ct)
        {
            Refunded += amount;
            return Task.FromResult(PaymentResult.Ok(Name, reference));
        }

        public Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<PaymentResult> ProbeAsync(string orderNumber, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class SaysNothing : IPaymentGateway
    {
        public string Name => "Silent";

        public Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<PaymentResult> ProbeAsync(string orderNumber, CancellationToken ct) => throw new NotSupportedException();

        public Task<PaymentResult> RefundAsync(string reference, decimal amount, string idempotencyKey, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
