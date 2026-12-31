using WidgetWorks.Domain.Orders;

namespace WidgetWorks.Application.Abstractions;

/// <summary>
/// What a look for interrupted charges found. <paramref name="StillRecent"/> ones may simply still be
/// running, so they were left alone and are worth another look soon.
/// </summary>
public sealed record InterruptedCharges(int Marked, int StillRecent);

/// <summary>
/// Payments whose news did not come the usual way: the charge whose outcome was never written down, and the
/// payment that arrived for an order already given up on. Apart from <see cref="IOrderRepository"/> because
/// only the code that chases payments needs it.
/// </summary>
public interface IPaymentFollowUpRepository
{
    /// <summary>
    /// Marks every order unconfirmed that was about to be charged before <paramref name="startedBefore"/>
    /// and never had the outcome recorded: the server stopped, or the database did. Only orders that name
    /// a provider, since only those can be asked about.
    ///
    /// Their carts are deleted, as for any unconfirmed charge. The provider may never have heard of the
    /// order, and then nothing settles it: a cart that waited for that could never be used again.
    /// </summary>
    Task<InterruptedCharges> MarkInterruptedUnconfirmedAsync(DateTimeOffset startedBefore, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Records that a payment arrived for an order that had already failed. Changes neither its status
    /// nor any stock. Returns false when the order had not failed, or this was already recorded.
    /// </summary>
    Task<bool> RecordLatePaymentAsync(Guid orderId, DateTimeOffset now, CancellationToken ct);

    /// <summary>Failed orders holding a customer's money because it arrived late, oldest first.</summary>
    Task<IReadOnlyList<Order>> GetLatePaymentsAsync(int limit, CancellationToken ct);
}
