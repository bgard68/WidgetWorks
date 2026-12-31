using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Catalog.Inventory;
using WidgetWorks.Application.Checkout.ConfirmPayment;
using WidgetWorks.Application.Checkout.Reconcile;
using WidgetWorks.Application.Checkout.ReleaseStale;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Infrastructure.Payments;
using WidgetWorks.UnitTests.Fakes;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>
/// The callers that lose a compare-and-set.
///
/// Every write that settles an order or moves stock is a conditional UPDATE, and each caller is
/// expected to check whether it won. The winner's path is covered by the suites next to it; this one
/// covers the loser, which is where the money is: a second receipt, a reservation handed back under
/// an order that was actually paid, a write-off that overwrites a sale taken in the same instant.
///
/// The loss is produced rather than stubbed. A competing write goes through the same store in the gap
/// between the caller's read and its write, so the compare-and-set declines for the reason PostgreSQL
/// would decline it — a fake hard-coded to return false would also pass against a repository that had
/// no compare-and-set at all.
/// </summary>
public class ConcurrentSettlementTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed record Harness(InMemoryWidgetRepository Widgets, InMemoryOrderRepository Orders, Guid WidgetId);

    private static Harness NewHarness()
    {
        var widgets = new InMemoryWidgetRepository();
        var widgetId = Guid.NewGuid();
        widgets.Store[widgetId] = new Widget
        {
            Id = widgetId,
            Sku = "WW-001",
            Name = "Standard Widget Block Cobalt",
            Price = 9.99m,
            IsActive = true,
            QuantityOnHand = 20,
            QuantityReserved = 0,
        };

        return new Harness(widgets, new InMemoryOrderRepository(widgets), widgetId);
    }

    /// <summary>Places an order that holds stock and parks it in AwaitingPayment as of <paramref name="updatedAt"/>.</summary>
    private static async Task<Order> GivenOrderAwaitingPayment(Harness h, int quantity, string reference, DateTimeOffset updatedAt)
    {
        var order = new Order
        {
            Id = Guid.NewGuid(),
            OrderNumber = "WW-" + reference,
            Email = "shopper@widgetworks.test",
            Status = OrderStatus.Pending,
            Total = 9.99m * quantity,
        };
        order.Items.Add(new OrderItem
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            WidgetId = h.WidgetId,
            Sku = "WW-001",
            Name = "Standard Widget Block Cobalt",
            UnitPrice = 9.99m,
            Quantity = quantity,
            LineSubtotal = 9.99m * quantity,
        });

        await h.Orders.TryPlaceAsync(order, CancellationToken.None);
        await h.Orders.MarkAwaitingPaymentAsync(order.Id, "Mock", reference, updatedAt, CancellationToken.None);
        return order;
    }

    [Fact]
    public async Task ConfirmPayment_SucceededEventLosesTheSettlementRace_ReportsPaidAndSendsNoSecondReceipt()
    {
        // Arrange — two deliveries of the same webhook are in flight. Both read AwaitingPayment; the
        // other one wins the UPDATE while this one is still between its read and its write.
        var h = NewHarness();
        var order = await GivenOrderAwaitingPayment(h, quantity: 3, reference: "pi_race_ok", updatedAt: Now);
        var email = new FakeEmailSender();
        var raced = new RacedOrderRepository(
            h.Orders,
            (inner, o) => inner.MarkPaidAsync(o.Id, "Mock", "pi_race_ok", Now, CancellationToken.None));
        var handler = new ConfirmPaymentHandler(raced, h.Orders, email, new RecordingAuditLog(), new FakeTimeProvider(Now), NullLogger<ConfirmPaymentHandler>.Instance);

        // Act
        var result = await handler.Handle(
            new ConfirmPaymentCommand("Mock", PaymentEventType.Succeeded, "pi_race_ok"), CancellationToken.None);

        // Assert — the loser reports the winner's outcome and emails nothing, so the customer is
        // charged once and thanked once.
        Assert.True(result.IsSuccess);
        Assert.Equal(OrderStatus.Paid, result.Value);
        Assert.Equal(OrderStatus.Paid, h.Orders.Orders.Single(o => o.Id == order.Id).Status);
        Assert.Empty(email.Sent);
        Assert.Equal(3, h.Widgets.Store[h.WidgetId].QuantityReserved);
    }

    [Fact]
    public async Task ConfirmPayment_SucceededEventLosesToTheExpirySweep_RecordsTheLatePayment()
    {
        // Arrange — the event reads AwaitingPayment, and the sweep gives the order up before it writes.
        var h = NewHarness();
        var order = await GivenOrderAwaitingPayment(h, quantity: 3, reference: "pi_race_expired", updatedAt: Now);
        var email = new FakeEmailSender();
        var audit = new RecordingAuditLog();
        var raced = new RacedOrderRepository(
            h.Orders,
            (inner, o) => inner.MarkPaymentFailedAsync(o, "expired", Now, CancellationToken.None));
        var handler = new ConfirmPaymentHandler(raced, h.Orders, email, audit, new FakeTimeProvider(Now), NullLogger<ConfirmPaymentHandler>.Instance);

        // Act
        var result = await handler.Handle(
            new ConfirmPaymentCommand("Mock", PaymentEventType.Succeeded, "pi_race_expired"), CancellationToken.None);

        // Assert — the customer has been charged, so it must not pass for a duplicate.
        Assert.True(result.IsSuccess);
        var stored = h.Orders.Orders.Single(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.PaymentFailed, stored.Status);
        Assert.Equal(Now, stored.LatePaymentAt);
        Assert.Single(audit.Entries, e => e.Action == "order.paid_late");
        Assert.Empty(email.Sent);
    }

    [Fact]
    public async Task ConfirmPayment_FailedEventLosesToASuccessInFlight_LeavesTheOrderPaidAndTheStockCommitted()
    {
        // Arrange — a Failed and a Succeeded event race. Both read AwaitingPayment, so the status
        // check at the top of the handler lets both through; the success wins the UPDATE.
        var h = NewHarness();
        var order = await GivenOrderAwaitingPayment(h, quantity: 4, reference: "pi_race_fail", updatedAt: Now);
        var raced = new RacedOrderRepository(
            h.Orders,
            (inner, o) => inner.MarkPaidAsync(o.Id, "Mock", "pi_race_fail", Now, CancellationToken.None));
        var handler = new ConfirmPaymentHandler(
            raced, h.Orders, new FakeEmailSender(), new RecordingAuditLog(), new FakeTimeProvider(Now), NullLogger<ConfirmPaymentHandler>.Instance);

        // Act
        var result = await handler.Handle(
            new ConfirmPaymentCommand("Mock", PaymentEventType.Failed, "pi_race_fail"), CancellationToken.None);

        // Assert — the failure event must not overwrite a settled order, and must not hand back the
        // four units that a paying customer is now owed.
        Assert.True(result.IsSuccess);
        Assert.Equal(OrderStatus.Paid, result.Value);
        Assert.Equal(OrderStatus.Paid, h.Orders.Orders.Single(o => o.Id == order.Id).Status);
        Assert.Equal(4, h.Widgets.Store[h.WidgetId].QuantityReserved);
        Assert.Equal(20, h.Widgets.Store[h.WidgetId].QuantityOnHand);
    }

    [Fact]
    public async Task ReleaseStaleReservations_AWebhookSettlesAnOrderMidSweep_CountsOnlyWhatItActuallyReleased()
    {
        // Arrange — two orders old enough to sweep. A late webhook settles the first in the gap
        // between the sweep's query and its write; the same webhook then loses harmlessly on the second.
        var h = NewHarness();
        var settled = await GivenOrderAwaitingPayment(h, quantity: 2, reference: "pi_settled", updatedAt: Now.AddMinutes(-40));
        var abandoned = await GivenOrderAwaitingPayment(h, quantity: 3, reference: "pi_abandoned", updatedAt: Now.AddMinutes(-30));
        var raced = new RacedOrderRepository(
            h.Orders,
            (inner, _) => inner.MarkPaidAsync(settled.Id, "Mock", "pi_settled", Now, CancellationToken.None));
        var handler = new ReleaseStaleReservationsHandler(
            // Explicit 15-minute window so the ~30/40-min-old orders above stay sweepable
            // regardless of the production default (tuned longer for Neon cost).
            raced, new MockPaymentGateway(), new FakeReconciliationSignal(), new FakeTimeProvider(Now), new ReservationOptions { ExpireAfterMinutes = 15, SweepIntervalMinutes = 5 }, NullLogger<ReleaseStaleReservationsHandler>.Instance);

        Assert.Equal(5, h.Widgets.Store[h.WidgetId].QuantityReserved);

        // Act
        var released = await handler.Handle(CancellationToken.None);

        // Assert — the sweep carries on past the order it lost, counts only the one it released, and
        // leaves the paid order's two units committed.
        Assert.Equal(1, released);
        Assert.Equal(OrderStatus.Paid, h.Orders.Orders.Single(o => o.Id == settled.Id).Status);
        Assert.Equal(OrderStatus.PaymentFailed, h.Orders.Orders.Single(o => o.Id == abandoned.Id).Status);
        Assert.Equal(2, h.Widgets.Store[h.WidgetId].QuantityReserved);
        Assert.Equal(20, h.Widgets.Store[h.WidgetId].QuantityOnHand);
    }

    [Fact]
    public async Task ReleaseStaleReservations_OneOrderCannotBeWritten_StillReleasesTheOthers()
    {
        // Arrange — the oldest order, so the first the sweep meets on this pass and on every later one,
        // fails every time it is written.
        var h = NewHarness();
        var bad = await GivenOrderAwaitingPayment(h, quantity: 2, reference: "pi_bad", updatedAt: Now.AddMinutes(-40));
        var honest = await GivenOrderAwaitingPayment(h, quantity: 3, reference: "pi_honest", updatedAt: Now.AddMinutes(-30));
        var broken = new RacedOrderRepository(
            h.Orders,
            (_, o) => o.Id == bad.Id ? throw new InvalidOperationException("this row is broken") : Task.CompletedTask);
        var log = new RecordingLogger<ReleaseStaleReservationsHandler>();
        var handler = new ReleaseStaleReservationsHandler(
            broken, new MockPaymentGateway(), new FakeReconciliationSignal(), new FakeTimeProvider(Now), new ReservationOptions { ExpireAfterMinutes = 15, SweepIntervalMinutes = 5 }, log);

        // Act
        var released = await handler.Handle(CancellationToken.None);

        // Assert — the bad order keeps its own hold and nobody else's, and is named in the log.
        Assert.Equal(1, released);
        Assert.Equal(OrderStatus.PaymentFailed, h.Orders.Orders.Single(o => o.Id == honest.Id).Status);
        Assert.Equal(2, h.Widgets.Store[h.WidgetId].QuantityReserved);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(bad.OrderNumber));
    }

    [Fact]
    public async Task ReconcileUnconfirmedPayments_OneOrderCannotBeWritten_StillReleasesTheOthers()
    {
        // Arrange — two refused charges, the first of which fails every time it is written.
        var h = NewHarness();
        var bad = await GivenOrderAwaitingPayment(h, quantity: 2, reference: "pi_bad", updatedAt: Now.AddMinutes(-40));
        var honest = await GivenOrderAwaitingPayment(h, quantity: 3, reference: "pi_honest", updatedAt: Now.AddMinutes(-30));
        h.Orders.Orders.Single(o => o.Id == bad.Id).PaymentUnconfirmedAt = Now.AddMinutes(-40);
        h.Orders.Orders.Single(o => o.Id == honest.Id).PaymentUnconfirmedAt = Now.AddMinutes(-30);
        var broken = new RacedOrderRepository(
            h.Orders,
            (_, o) => o.Id == bad.Id ? throw new InvalidOperationException("this row is broken") : Task.CompletedTask);
        var log = new RecordingLogger<ReconcileUnconfirmedPaymentsHandler>();
        var handler = new ReconcileUnconfirmedPaymentsHandler(
            broken,
            h.Orders,
            new RefusingGateway(),
            new FakeEmailSender(),
            new RecordingAuditLog(),
            new FakeTimeProvider(Now),
            new ReconciliationOptions(),
            log);

        // Act
        var summary = await handler.Handle(CancellationToken.None);

        // Assert
        Assert.Equal(new ReconcileUnconfirmedPaymentsHandler.Summary(2, 0, 1, 0), summary);
        Assert.Equal(OrderStatus.PaymentFailed, h.Orders.Orders.Single(o => o.Id == honest.Id).Status);
        Assert.Equal(2, h.Widgets.Store[h.WidgetId].QuantityReserved);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(bad.OrderNumber));
    }

    [Fact]
    public async Task AdjustInventory_StockIsReservedBetweenTheReadAndTheWrite_RefusesAndChangesNothing()
    {
        // Arrange — ten on hand and none reserved, so the handler's advisory checks see plenty of
        // room for an eight-unit write-off. A checkout reserves five before the UPDATE lands.
        var widgets = new InMemoryWidgetRepository();
        var widgetId = Guid.NewGuid();
        widgets.Store[widgetId] = new Widget
        {
            Id = widgetId,
            Sku = "WW-002",
            Name = "Reinforced Widget Frame",
            Price = 24.50m,
            IsActive = true,
            QuantityOnHand = 10,
            QuantityReserved = 0,
        };
        var raced = new ReservedInTheGapWidgetRepository(widgets, reservedInTheGap: 5);
        var handler = new AdjustInventoryHandler(raced, new FakeTimeProvider(Now));

        // Act
        var result = await handler.Handle(new AdjustInventoryCommand(widgetId, -8), CancellationToken.None);

        // Assert — refused whole, and named for the reason the UPDATE refused it rather than the
        // reason the stale read would have given.
        Assert.True(result.IsFailure);
        Assert.Contains("reserved quantity", result.Error, StringComparison.Ordinal);
        Assert.Equal(10, widgets.Store[widgetId].QuantityOnHand);
        Assert.Equal(5, widgets.Store[widgetId].QuantityReserved);
    }

    /// <summary>
    /// <see cref="InMemoryOrderRepository"/> with a competing writer that lands in the gap between a
    /// caller's read and its write — the window each Mark* compare-and-set exists to close.
    ///
    /// The competitor writes through the same store, so the caller's own call is declined by the
    /// repository's real rule. Everything else is forwarded untouched.
    /// </summary>
    /// <summary>A provider that says, definitely, that no charge went through.</summary>
    private sealed class RefusingGateway : IPaymentGateway
    {
        public string Name => "Stripe";

        public Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken ct)
            => Task.FromResult(PaymentResult.Declined(Name, "card refused"));

        public Task<PaymentResult> ProbeAsync(string orderNumber, CancellationToken ct)
            => Task.FromResult(PaymentResult.Declined(Name, "card refused"));

        public Task<PaymentResult> RefundAsync(string reference, decimal amount, string idempotencyKey, CancellationToken ct)
            => Task.FromResult(PaymentResult.Declined(Name, "nothing to refund"));
    }

    private sealed class RacedOrderRepository(
        InMemoryOrderRepository inner,
        Func<InMemoryOrderRepository, Order, Task> competitor) : IOrderRepository
    {
        public async Task<bool> MarkPaidAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct)
        {
            await competitor(inner, inner.Orders.Single(o => o.Id == orderId));
            return await inner.MarkPaidAsync(orderId, provider, reference, now, ct);
        }

        public async Task<bool> MarkPaymentFailedAsync(Order order, string reason, DateTimeOffset now, CancellationToken ct)
        {
            await competitor(inner, order);
            return await inner.MarkPaymentFailedAsync(order, reason, now, ct);
        }

        public Task<bool> TryPlaceAsync(Order order, CancellationToken ct)
            => inner.TryPlaceAsync(order, ct);

        public Task<string?> GetLiveOrderNumberAsync(Guid cartId, CancellationToken ct)
            => inner.GetLiveOrderNumberAsync(cartId, ct);

        public Task<bool> MarkAwaitingPaymentAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct)
            => inner.MarkAwaitingPaymentAsync(orderId, provider, reference, now, ct);

        public Task<bool> MarkPaymentUnconfirmedAsync(Guid orderId, string provider, DateTimeOffset now, CancellationToken ct)
            => inner.MarkPaymentUnconfirmedAsync(orderId, provider, now, ct);

        public Task<IReadOnlyList<Order>> GetUnconfirmedPaymentsAsync(int limit, CancellationToken ct)
            => inner.GetUnconfirmedPaymentsAsync(limit, ct);

        public Task<IReadOnlyList<Order>> PickUnconfirmedToProbeAsync(DateTimeOffset escalateBefore, int limit, CancellationToken ct)
            => inner.PickUnconfirmedToProbeAsync(escalateBefore, limit, ct);

        public Task<bool> RecordPaymentReferenceAsync(Guid orderId, string provider, string reference, DateTimeOffset now, CancellationToken ct)
            => inner.RecordPaymentReferenceAsync(orderId, provider, reference, now, ct);

        public Task<IReadOnlyList<Order>> GetPossibleDuplicatesAsync(TimeSpan window, int limit, CancellationToken ct)
            => inner.GetPossibleDuplicatesAsync(window, limit, ct);

        public Task<IDisposable?> TryHoldForRefundAsync(Guid orderId, CancellationToken ct)
            => inner.TryHoldForRefundAsync(orderId, ct);

        public Task<bool> RecordRefundAsync(Guid orderId, string from, decimal previousTotal, decimal refundedTotal, bool fullyRefunded, DateTimeOffset now, CancellationToken ct)
            => inner.RecordRefundAsync(orderId, from, previousTotal, refundedTotal, fullyRefunded, now, ct);

        public Task<bool> UpdateStatusAsync(Order order, string from, DateTimeOffset now, CancellationToken ct)
            => inner.UpdateStatusAsync(order, from, now, ct);

        public Task<IReadOnlyList<Order>> GetStaleAwaitingPaymentAsync(DateTimeOffset cutoff, int limit, CancellationToken ct)
            => inner.GetStaleAwaitingPaymentAsync(cutoff, limit, ct);

        public Task<Order?> GetByIdAsync(Guid id, CancellationToken ct)
            => inner.GetByIdAsync(id, ct);

        public Task<Order?> GetByPaymentReferenceAsync(string provider, string reference, CancellationToken ct)
            => inner.GetByPaymentReferenceAsync(provider, reference, ct);

        public Task<Order?> GetByNumberAndEmailAsync(string orderNumber, string email, CancellationToken ct)
            => inner.GetByNumberAndEmailAsync(orderNumber, email, ct);

        public Task<IReadOnlyList<Order>> GetForUserAsync(Guid userId, CancellationToken ct)
            => inner.GetForUserAsync(userId, ct);

        public Task<IReadOnlyList<Order>> GetRecentAsync(int limit, CancellationToken ct)
            => inner.GetRecentAsync(limit, ct);

        public Task<IReadOnlyList<Order>> SearchAsync(string term, int limit, CancellationToken ct)
            => inner.SearchAsync(term, limit, ct);
    }

    /// <summary>
    /// <see cref="InMemoryWidgetRepository"/> where a checkout reserves stock in the gap between the
    /// inventory handler's read and its write. The reservation is real, so the refusal comes from the
    /// repository's own on-hand-versus-reserved rule rather than from a stubbed return.
    /// </summary>
    private sealed class ReservedInTheGapWidgetRepository(InMemoryWidgetRepository inner, int reservedInTheGap) : IWidgetRepository
    {
        public Task<int?> AdjustStockAsync(Guid id, int delta, DateTimeOffset now, CancellationToken ct)
        {
            inner.Store[id].QuantityReserved += reservedInTheGap;
            return inner.AdjustStockAsync(id, delta, now, ct);
        }

        public Task<Widget?> GetByIdAsync(Guid id, CancellationToken ct)
            => inner.GetByIdAsync(id, ct);

        public Task<IReadOnlyList<Widget>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
            => inner.GetByIdsAsync(ids, ct);

        public Task<Widget?> GetBySkuAsync(string normalizedSku, CancellationToken ct)
            => inner.GetBySkuAsync(normalizedSku, ct);

        public Task<IReadOnlyList<Widget>> SearchAsync(WidgetQuery query, CancellationToken ct)
            => inner.SearchAsync(query, ct);

        public Task<int> CountAsync(WidgetQuery query, CancellationToken ct)
            => inner.CountAsync(query, ct);

        public Task AddAsync(Widget widget, CancellationToken ct)
            => inner.AddAsync(widget, ct);

        public Task<bool> TryAddAsync(Widget widget, CancellationToken ct)
            => inner.TryAddAsync(widget, ct);

        public Task<bool> UpdateDetailsAsync(Widget widget, CancellationToken ct)
            => inner.UpdateDetailsAsync(widget, ct);

        public Task<bool> SetVisibilityAsync(Guid id, bool isActive, DateTimeOffset now, CancellationToken ct)
            => inner.SetVisibilityAsync(id, isActive, now, ct);

        public Task<KeyedStockAdjustment> AdjustStockOnceAsync(Guid id, int delta, StockAdjustmentKey key, DateTimeOffset now, CancellationToken ct)
            => inner.AdjustStockOnceAsync(id, delta, key, now, ct);

        public Task ArchiveAsync(Guid id, DateTimeOffset archivedAt, CancellationToken ct)
            => inner.ArchiveAsync(id, archivedAt, ct);

        public Task<int> CountOrderLinesAsync(Guid widgetId, CancellationToken ct)
            => inner.CountOrderLinesAsync(widgetId, ct);

        public Task DeleteAsync(Guid id, CancellationToken ct)
            => inner.DeleteAsync(id, ct);
    }
}
