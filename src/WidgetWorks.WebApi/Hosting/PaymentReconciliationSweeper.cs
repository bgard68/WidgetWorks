using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Checkout.Reconcile;

namespace WidgetWorks.WebApi.Hosting;

/// <summary>
/// Chases unconfirmed charges promptly, rather than whenever the hourly reservation sweep next comes
/// round.
///
/// Riding that sweep was correct but slow: an order whose charge outcome is unknown would sit holding
/// stock for up to an hour before anyone asked the provider what happened. For the one case where the
/// customer may already have been charged, an hour is the wrong answer.
///
/// A naive fix — a short timer — would be worse than the problem. Polling every minute pins the
/// serverless database awake around the clock, which is precisely the cost the hourly interval exists
/// to avoid, and it would do so to look at a table that is empty on every healthy day.
///
/// So this wakes on demand instead. Checkout signals it the moment it parks an unconfirmed order, and
/// the loop then stays on a short cycle only while asking again can still help. After that it waits for
/// the next signal with no timer, so on a good day it touches nothing; during an incident it is a
/// minute behind.
///
/// The hourly sweep keeps its own reconciliation pass. That is the backstop for anything parked before
/// a restart, since this signal lives in memory, and for orders so old that only a person can settle
/// them.
/// </summary>
public sealed class PaymentReconciliationSweeper(
    IServiceScopeFactory scopes,
    ReconciliationOptions options,
    IReconciliationSignal signal,
    ILogger<PaymentReconciliationSweeper> logger) : BackgroundService
{
    /// <summary>How long after a first failed pass to try again. Doubles with each one that follows.</summary>
    private static readonly TimeSpan ShortestBackOff = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("Payment reconciliation is disabled by configuration.");
            return;
        }

        var busy = TimeSpan.FromSeconds(Math.Max(5, options.BusyIntervalSeconds));
        var longestBackOff = TimeSpan.FromMinutes(Math.Max(1, options.IdleIntervalMinutes));
        var backOff = ShortestBackOff;

        // No timer while idle. Every pass wakes a database that is billed by the minute awake.
        var untilSignalled = Timeout.InfiniteTimeSpan;

        logger.LogInformation(
            "Payment reconciliation waiting on checkout, then every {Busy} while work remains, or up to {BackOff} after a failed pass.",
            busy,
            longestBackOff);

        // Starts by waiting rather than sweeping: a freshly started host has nothing to reconcile that
        // the reservation sweep's own pass will not pick up, and startup is the worst moment to add
        // database work.
        var wait = untilSignalled;

        while (!stoppingToken.IsCancellationRequested)
        {
            // Returns the instant checkout parks an order, whichever wait this is.
            await signal.WaitAsync(wait, stoppingToken);
            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                using var scope = scopes.CreateScope();
                var handler = scope.ServiceProvider.GetRequiredService<ReconcileUnconfirmedPaymentsHandler>();
                var summary = await handler.Handle(stoppingToken);

                wait = IsWorthAskingAgainSoon(summary) ? busy : untilSignalled;
                backOff = ShortestBackOff;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // One bad pass must not end the loop — that would leave orders holding stock with
                // nothing coming back for them, and nothing saying so. Backed off well past the short
                // cycle so a persistent fault cannot turn into a tight retry loop, and longer each time:
                // the database being down is what strands a paid order, so the first look back is early.
                wait = backOff < longestBackOff ? backOff : longestBackOff;
                logger.LogError(ex, "Payment reconciliation pass failed; trying again in {BackOff}.", wait);
                backOff = wait * 2;
            }
        }
    }

    private bool IsWorthAskingAgainSoon(ReconcileUnconfirmedPaymentsHandler.Summary summary)
    {
        // An order past the escalation window needs a person, and polling for it every minute would keep
        // the database awake until one came.
        var stillFresh = summary.StillUnknown > summary.PastEscalation;

        // A full batch that settled something may have left more behind it.
        var moreQueued = summary.Examined >= options.BatchSize && summary.Settled + summary.Failed > 0;

        // An order whose outcome checkout could not record is not old enough to ask about at first. Few
        // of these are really stranded, but the rest finish within a minute or two and stop counting.
        return stillFresh || moreQueued || summary.StillCharging > 0;
    }
}
