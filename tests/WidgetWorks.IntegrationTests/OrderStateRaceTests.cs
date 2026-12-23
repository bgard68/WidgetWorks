using System.Collections.Concurrent;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Orders;
using WidgetWorks.Application.Orders.Refund;
using WidgetWorks.Application.Orders.UpdateStatus;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// Two staff acting on one order at the same moment, through the real handlers and a real server.
///
/// Each handler reads the order, decides, then writes. Every test here forces the overlap rather than
/// hoping for it — by holding the order's row so both sides are caught between their read and their
/// write, or by holding the provider's answer — because a race test that merely starts two tasks
/// passes on a quiet machine whether or not the guard exists.
/// </summary>
[Collection(PostgresCollection.Name)]
public class OrderStateRaceTests(PostgresFixture db)
{
    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private OrderRepository Orders => new(db.Connections);

    private WidgetRepository Widgets => new(db.Connections);

    [Fact]
    public async Task Two_ship_requests_at_once_remove_the_stock_once()
    {
        // A second order holds five of the same widget: shipping the first twice would quietly eat
        // that reservation, which is how the double decrement hides.
        var (widget, order) = await GivenPaidOrder(onHand: 100, quantity: 5);
        Assert.True(await Orders.TryPlaceAsync(OrderFor(widget, 5), CancellationToken.None));

        var results = await RaceAsync(order.Id, () => Ship(order.Id), () => Ship(order.Id));

        Assert.Equal(1, results.Count(r => r.IsSuccess));
        var after = await Widgets.GetByIdAsync(widget.Id, CancellationToken.None);
        Assert.Equal(95, after!.QuantityOnHand);
        Assert.Equal(5, after.QuantityReserved);
    }

    [Fact]
    public async Task A_refund_and_a_ship_at_once_cannot_both_succeed()
    {
        var (widget, order) = await GivenPaidOrder(onHand: 10, quantity: 2);
        var gateway = new LedgerGateway();

        var results = await RaceAsync(order.Id, () => Refund(gateway, order.Id, null), () => Ship(order.Id));

        // Whichever wins, the customer has the money or the goods, never both, and the stock agrees.
        Assert.Equal(1, results.Count(r => r.IsSuccess));
        var stored = await Stored(order.Id);
        var after = await Widgets.GetByIdAsync(widget.Id, CancellationToken.None);
        Assert.Equal(stored.Status == OrderStatus.Refunded ? order.Total : 0m, gateway.PaidOut);
        Assert.Equal(gateway.PaidOut, stored.RefundedTotal);
        Assert.Equal(stored.Status == OrderStatus.Refunded ? 10 : 8, after!.QuantityOnHand);
        Assert.Equal(0, after.QuantityReserved);
    }

    [Fact]
    public async Task An_order_cannot_ship_while_the_provider_is_still_paying_its_refund()
    {
        var (_, order) = await GivenPaidOrder(onHand: 10, quantity: 2);
        var gateway = new LedgerGateway(slow: true);

        var refund = Task.Run(() => Refund(gateway, order.Id, null));
        await gateway.Asked.WaitAsync(Patience);

        var ship = await Ship(order.Id);
        gateway.Answer();

        // Shipping here would send the goods out behind a refund that is already on its way.
        Assert.True(ship.IsFailure);
        Assert.True((await refund).IsSuccess);
        var stored = await Stored(order.Id);
        Assert.Equal(OrderStatus.Refunded, stored.Status);
        Assert.Equal(order.Total, stored.RefundedTotal);
    }

    [Fact]
    public async Task Two_different_part_refunds_at_once_never_pay_more_than_is_recorded()
    {
        var (_, order) = await GivenPaidOrder(onHand: 10, quantity: 2);
        var gateway = new LedgerGateway(slow: true);

        var first = Task.Run(() => Refund(gateway, order.Id, 5m));
        await gateway.Asked.WaitAsync(Patience);

        // Either the second is turned away before the provider hears of it, or it is asked for as
        // well; wait for whichever happens, then let the provider answer.
        var second = Task.Run(() => Refund(gateway, order.Id, 10m));
        await Task.WhenAny(second, gateway.AskedTwice).WaitAsync(Patience);
        gateway.Answer();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, results.Count(r => r.IsSuccess));
        Assert.Equal(gateway.PaidOut, (await Stored(order.Id)).RefundedTotal);

        // Nothing is stuck afterwards: the one that was turned away works when asked again.
        Assert.True((await Refund(gateway, order.Id, 10m)).IsSuccess);
        Assert.Equal(15m, gateway.PaidOut);
        Assert.Equal(15m, (await Stored(order.Id)).RefundedTotal);
    }

    [Fact]
    public async Task Refunding_a_cancelled_order_twice_at_once_pays_once_and_never_touches_other_holds()
    {
        var (widget, order) = await GivenPaidOrder(onHand: 100, quantity: 5);
        Assert.True(await Orders.TryPlaceAsync(OrderFor(widget, 5), CancellationToken.None));
        Assert.True((await ChangeStatus(order.Id, OrderStatus.Cancelled)).IsSuccess);
        var gateway = new LedgerGateway(slow: true);

        var first = Task.Run(() => Refund(gateway, order.Id, null));
        await gateway.Asked.WaitAsync(Patience);
        var second = await Refund(gateway, order.Id, 5m);
        gateway.Answer();

        Assert.True(second.IsFailure);
        Assert.True((await first).IsSuccess);
        var stored = await Stored(order.Id);
        Assert.Equal(OrderStatus.Refunded, stored.Status);
        Assert.Equal(order.Total, stored.RefundedTotal);
        Assert.Equal(order.Total, gateway.PaidOut);

        // The five still reserved are the other order's. Cancelling gave this one's back already.
        var after = await Widgets.GetByIdAsync(widget.Id, CancellationToken.None);
        Assert.Equal(100, after!.QuantityOnHand);
        Assert.Equal(5, after.QuantityReserved);
    }

    [Fact]
    public async Task A_refund_is_recorded_even_when_the_caller_hangs_up_after_the_provider_paid()
    {
        var (_, order) = await GivenPaidOrder(onHand: 10, quantity: 2);
        using var request = new CancellationTokenSource();
        var gateway = new LedgerGateway(onPaid: request.Cancel);

        await RefundHandler(gateway).Handle(new RefundOrderCommand(order.Id, Amount: 5m), request.Token);

        Assert.Equal(5m, gateway.PaidOut);
        Assert.Equal(5m, (await Stored(order.Id)).RefundedTotal);
    }

    [Fact]
    public async Task A_refund_that_loses_its_hold_still_cannot_erase_another_refund()
    {
        var (_, order) = await GivenPaidOrder(onHand: 10, quantity: 2);
        var gateway = new LedgerGateway(slow: true);

        var first = Task.Run(() => Refund(gateway, order.Id, 5m));
        await gateway.Asked.WaitAsync(Patience);

        // The database drops the connection that holds the order, as a serverless one can, and another
        // refund is recorded before the provider answers the first.
        await using var admin = new NpgsqlConnection(db.ConnectionString);
        await admin.OpenAsync();
        Assert.Equal(1, await admin.ExecuteScalarAsync<int>(
            @"select count(pg_terminate_backend(l.pid)) from pg_locks l
              join pg_database d on d.oid = l.database
              where l.locktype = 'advisory' and d.datname = current_database()"));
        Assert.True(await Orders.RecordRefundAsync(order.Id, OrderStatus.Paid, 0m, 10m, false, Now, CancellationToken.None));
        gateway.Answer();
        var result = await first;

        // Too late to stop the payout, so it is reported for a person to reconcile rather than written
        // over the ten that is already there.
        Assert.True(result.IsFailure);
        Assert.Contains("already changed", result.Error);
        Assert.Equal(10m, (await Stored(order.Id)).RefundedTotal);
        Assert.Equal(1, await admin.ExecuteScalarAsync<int>(
            "select count(*) from audit_events where action = 'order.refund_unrecorded' and detail like @Pattern",
            new { Pattern = order.OrderNumber + "%" }));
    }

    /// <summary>
    /// Runs both actions while the order's row is locked, so each has read the order before either can
    /// write it, and lets go once both are waiting or one has already been turned away.
    /// </summary>
    private async Task<Result<OrderView>[]> RaceAsync(
        Guid orderId,
        Func<Task<Result<OrderView>>> first,
        Func<Task<Result<OrderView>>> second)
    {
        await using var blocker = new NpgsqlConnection(db.ConnectionString);
        await blocker.OpenAsync();
        await using var held = await blocker.BeginTransactionAsync();
        await blocker.ExecuteAsync("select 1 from orders where id = @orderId for update", new { orderId }, held);

        var racers = new[] { Task.Run(first), Task.Run(second) };

        await using var observer = new NpgsqlConnection(db.ConnectionString);
        await observer.OpenAsync();
        var deadline = DateTime.UtcNow + Patience;
        while (!racers.Any(r => r.IsCompleted) && await BlockedAsync(observer) < 2)
        {
            Assert.True(DateTime.UtcNow < deadline, "Neither request finished and they never both reached the row.");
            await Task.Delay(20);
        }

        await held.CommitAsync();
        return await Task.WhenAll(racers);
    }

    private static Task<int> BlockedAsync(NpgsqlConnection observer)
        => observer.ExecuteScalarAsync<int>(
            "select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'");

    private Task<Result<OrderView>> Ship(Guid orderId) => ChangeStatus(orderId, OrderStatus.Shipped);

    private Task<Result<OrderView>> ChangeStatus(Guid orderId, string status)
        => new UpdateOrderStatusHandler(
                Orders,
                new SilentEmailSender(),
                new AuditLog(db.Connections, new FakeTimeProvider(Now)),
                new FakeTimeProvider(Now),
                NullLogger<UpdateOrderStatusHandler>.Instance)
            .Handle(new UpdateOrderStatusCommand(orderId, status, "1Z-RACE"), CancellationToken.None);

    private Task<Result<OrderView>> Refund(LedgerGateway gateway, Guid orderId, decimal? amount)
        => RefundHandler(gateway).Handle(new RefundOrderCommand(orderId, Amount: amount), CancellationToken.None);

    private RefundOrderHandler RefundHandler(LedgerGateway gateway)
        => new(
            Orders,
            gateway,
            new SilentEmailSender(),
            new AuditLog(db.Connections, new FakeTimeProvider(Now)),
            new FakeTimeProvider(Now),
            NullLogger<RefundOrderHandler>.Instance);

    private async Task<Order> Stored(Guid id) => (await Orders.GetByIdAsync(id, CancellationToken.None))!;

    private async Task<(Widget Widget, Order Order)> GivenPaidOrder(int onHand, int quantity)
    {
        var widget = new Widget
        {
            Id = Guid.NewGuid(),
            Sku = "RACE-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            Name = "Widget " + Guid.NewGuid().ToString("N")[..6],
            Description = "Race fixture.",
            Price = 10m,
            QuantityOnHand = onHand,
            IsActive = true,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        await Widgets.AddAsync(widget, CancellationToken.None);

        var order = OrderFor(widget, quantity);
        Assert.True(await Orders.TryPlaceAsync(order, CancellationToken.None));
        Assert.True(await Orders.MarkPaidAsync(order.Id, "Mock", "mock_race", Now, CancellationToken.None));
        return (widget, order);
    }

    private static Order OrderFor(Widget widget, int quantity) => new()
    {
        Id = Guid.NewGuid(),
        OrderNumber = "WW-RACE-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
        Email = "jane@example.com",
        ShipName = "Jane Doe",
        ShipLine1 = "1 Main St",
        ShipCity = "Springfield",
        ShipState = "CA",
        ShipPostalCode = "90210",
        Subtotal = widget.Price * quantity,
        ShippingMethod = "Standard",
        Total = widget.Price * quantity,
        CreatedAt = Now,
        UpdatedAt = Now,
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

    /// <summary>
    /// A provider that keeps its own books, so a test can compare what was paid out with what the
    /// order says. Like the real one, it honours the idempotency key: the same key pays once.
    /// </summary>
    private sealed class LedgerGateway(bool slow = false, Action? onPaid = null) : IPaymentGateway
    {
        private readonly ConcurrentDictionary<string, decimal> _paid = new();
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _askedTwice = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public string Name => "Mock";

        public Task Asked => _asked.Task;

        public Task AskedTwice => _askedTwice.Task;

        public decimal PaidOut => _paid.Values.Sum();

        public void Answer() => _answer.TrySetResult();

        public async Task<PaymentResult> RefundAsync(string reference, decimal amount, string idempotencyKey, CancellationToken ct)
        {
            _asked.TrySetResult();
            if (Interlocked.Increment(ref _calls) == 2)
            {
                _askedTwice.TrySetResult();
            }

            if (slow)
            {
                await _answer.Task.WaitAsync(Patience, ct);
            }

            _paid.TryAdd(idempotencyKey, amount);
            onPaid?.Invoke();
            return PaymentResult.Ok(Name, "re_" + idempotencyKey);
        }

        public Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken ct)
            => throw new NotSupportedException("These tests never charge.");

        public Task<PaymentResult> ProbeAsync(string orderNumber, CancellationToken ct)
            => throw new NotSupportedException("These tests never probe.");
    }

    private sealed class SilentEmailSender : IEmailSender
    {
        public Task SendAsync(EmailMessage message, CancellationToken ct) => Task.CompletedTask;
    }
}
