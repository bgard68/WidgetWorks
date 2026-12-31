using Microsoft.Extensions.Logging;
using WidgetWorks.Application.Abstractions;

namespace WidgetWorks.Application.Checkout.PlaceOrder;

/// <summary>
/// Writes down what the provider said about a charge, trying again if the database does not take it.
/// Repeating is safe: each of these writes only applies to an order that is still unsettled.
///
/// When it cannot be written at all the order stays Pending and names its provider. The error still
/// reaches the caller, but the reconciler is told first, so the provider's own record settles the order
/// in minutes.
/// </summary>
internal sealed class PaymentOutcomeRecorder(IReconciliationSignal reconciliation, ILogger logger)
{
    /// <summary>
    /// Short, because the shopper is waiting: this rides out a dropped connection, and reconciliation
    /// covers anything longer.
    /// </summary>
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1)];

    /// <summary>
    /// The answer of <paramref name="write"/>. False can also mean that an earlier try was applied and
    /// only its reply was lost. Takes no cancellation token, for the reason given in
    /// <see cref="CheckoutHandler"/>: the money has moved, whoever is still listening.
    /// </summary>
    public async Task<bool> RecordAsync(string orderNumber, Func<Task<bool>> write)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await write();
            }
            catch (Exception ex) when (attempt < RetryDelays.Length)
            {
                logger.LogWarning(ex, "The payment outcome for order {OrderNumber} was not recorded; trying again.", orderNumber);
                await Task.Delay(RetryDelays[attempt]);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex, "The payment outcome for order {OrderNumber} could not be recorded; leaving it to reconciliation.", orderNumber);
                reconciliation.Notify();
                throw;
            }
        }
    }
}
