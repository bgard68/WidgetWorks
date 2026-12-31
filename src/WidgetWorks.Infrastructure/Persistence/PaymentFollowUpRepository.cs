using Dapper;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Orders;

namespace WidgetWorks.Infrastructure.Persistence;

public sealed class PaymentFollowUpRepository(IDbConnectionFactory factory) : IPaymentFollowUpRepository
{
    public async Task<InterruptedCharges> MarkInterruptedUnconfirmedAsync(DateTimeOffset startedBefore, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var marked = await db.ExecuteScalarAsync<int>(new CommandDefinition(
            OrderRows.TakingTheCart(
                @"update orders set status = @Status, payment_unconfirmed_at = @Now, updated_at = @Now
                  where status = @Pending and payment_provider is not null and updated_at < @StartedBefore"),
            new { Status = OrderStatus.AwaitingPayment, OrderStatus.Pending, StartedBefore = startedBefore, Now = now },
            cancellationToken: ct));

        var recent = await db.ExecuteScalarAsync<int>(new CommandDefinition(
            "select count(*) from orders where status = @Pending and payment_provider is not null",
            new { OrderStatus.Pending },
            cancellationToken: ct));
        return new InterruptedCharges(marked, recent);
    }

    public async Task<bool> RecordLatePaymentAsync(Guid orderId, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.ExecuteAsync(new CommandDefinition(
            @"update orders set late_payment_at = @Now, updated_at = @Now
              where id = @Id and status = @Failed and late_payment_at is null",
            new { Id = orderId, Failed = OrderStatus.PaymentFailed, Now = now },
            cancellationToken: ct)) == 1;
    }

    public async Task<IReadOnlyList<Order>> GetLatePaymentsAsync(int limit, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var orders = (await db.QueryAsync<Order>(new CommandDefinition(
            $@"select {OrderRows.ListColumns} from orders
               where late_payment_at is not null and status = @Failed
               order by late_payment_at
               limit @Limit",
            new { Failed = OrderStatus.PaymentFailed, Limit = limit },
            cancellationToken: ct))).ToList();

        await OrderRows.LoadItemsAsync(db, orders, ct);
        return orders;
    }
}
